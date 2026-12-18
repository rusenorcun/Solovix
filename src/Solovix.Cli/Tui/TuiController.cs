using System.CommandLine;
using Solovix.Core.Control;
using Solovix.Core.Takeover;

namespace Solovix.Cli.Tui;

/// <summary>
/// Everything the terminal UI does, without Terminal.Gui: refreshing from the daemon, the command line,
/// the u/g/r keys and the log pane. The view only draws <see cref="State"/> and <see cref="Log"/>.
/// </summary>
public sealed class TuiController : IDisposable
{
    public const int MaxLogLines = 500;

    private readonly CliContext _ctx;
    private readonly List<string> _log = [];
    private readonly object _logGate = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private ControlClient? _client;
    private DateTimeOffset? _requestsSince;
    private DateTimeOffset? _lifecycleSince;

    public TuiController(CliContext ctx)
    {
        _ctx = ctx;
        Root = CliApp.BuildTree(ctx);
    }

    public RootCommand Root { get; }
    public TuiState State { get; private set; } = new();
    public bool QuitRequested { get; private set; }

    /// <summary>The last refresh found no daemon: the view offers to start it.</summary>
    public bool NeedsDaemon { get; private set; }

    /// <summary>Raised (on any thread) after State or Log changed.</summary>
    public event Action? Changed;

    public IReadOnlyList<string> Log
    {
        get
        {
            lock (_logGate) return _log.ToList();
        }
    }

    public string L(string tr, string en) => _ctx.L(tr, en);

    public void Append(params IEnumerable<string> lines)
    {
        lock (_logGate)
        {
            foreach (var line in lines) _log.Add(line);
            if (_log.Count > MaxLogLines) _log.RemoveRange(0, _log.Count - MaxLogLines);
        }
        Changed?.Invoke();
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        if (!await _refreshGate.WaitAsync(0, ct)) return;
        try
        {
            _client ??= _ctx.CreateClient();
            if (!await _client.PingAsync(ct))
            {
                NeedsDaemon = true;
                State = TuiState.From(null, [], [], L);
                Changed?.Invoke();
                return;
            }
            NeedsDaemon = false;
            var status = await _client.GetStatusAsync(ct);
            var models = await _client.GetModelsAsync(false, ct);
            var engines = await _client.GetEnginesAsync(ct);
            var takeover = await _client.GetTakeoverAsync(ct);
            State = TuiState.From(status, models, engines, L, takeover);
            await TailLogsAsync(_client, ct);
            Changed?.Invoke();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A daemon that went away mid-refresh: show it as stopped, keep the UI alive.
            NeedsDaemon = true;
            State = TuiState.From(null, [], [], L);
            Append($"! {ex.Message}");
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task TailLogsAsync(ControlClient client, CancellationToken ct)
    {
        var first = _requestsSince is null;
        var requests = await client.GetRequestLogsAsync(new LogQuery(Tail: first ? 10 : 100, Since: _requestsSince), ct);
        var lifecycle = await client.GetLifecycleLogsAsync(new LogQuery(Tail: first ? 10 : 100, Since: _lifecycleSince), ct);
        var lines = new List<(DateTimeOffset At, string Text)>();
        foreach (var r in requests.Where(r => _requestsSince is null || r.TimestampUtc > _requestsSince))
        {
            lines.Add((r.TimestampUtc, $"{r.TimestampUtc.ToLocalTime():HH:mm:ss} {r.HttpStatus} {r.RequestedModel} · {r.ClientApp} · {r.DurationMs} ms{(r.ErrorMessage is { Length: > 0 } e ? " · " + e : "")}"));
        }
        foreach (var e in lifecycle.Where(e => _lifecycleSince is null || e.TimestampUtc > _lifecycleSince))
        {
            lines.Add((e.TimestampUtc, $"{e.TimestampUtc.ToLocalTime():HH:mm:ss} {e.EventType}{(e.Model is { Length: > 0 } m ? " " + m : "")} · {e.Details}"));
        }
        if (requests.Count > 0) _requestsSince = requests.Max(r => r.TimestampUtc);
        else _requestsSince ??= DateTimeOffset.UtcNow.AddSeconds(-1);
        if (lifecycle.Count > 0) _lifecycleSince = lifecycle.Max(e => e.TimestampUtc);
        else _lifecycleSince ??= DateTimeOffset.UtcNow.AddSeconds(-1);
        if (lines.Count > 0) Append(lines.OrderBy(l => l.At).Select(l => l.Text));
    }

    /// <summary>Runs a command-line entry; `/` is optional. q/quit/exit ends the TUI, ?/help lists the keys.</summary>
    public async Task SubmitAsync(string line, CancellationToken ct)
    {
        var text = line.Trim();
        if (text.Length == 0) return;
        var bare = text.TrimStart('/').Trim().ToLowerInvariant();
        if (bare is "q" or "quit" or "exit")
        {
            QuitRequested = true;
            Changed?.Invoke();
            return;
        }
        Append($"> {text}");
        if (bare is "?" or "help")
        {
            Append(HelpLines());
            return;
        }
        var (code, output) = await TuiCommands.RunAsync(_ctx, text, ct);
        if (output.Length > 0) Append(output.Replace("\r\n", "\n").Split('\n'));
        if (code != 0) Append($"(exit {code})");
        await RefreshAsync(ct);
    }

    public IEnumerable<string> HelpLines() =>
    [
        L("Tuşlar: l = seçili modeli VRAM'e yükle · p = RAM'e park et · u = boşalt · t = seçili motoru Solovix'e al/bırak · g = oyun modu aç/kapa · r = motorları tara · ? = yardım · q = çık",
          "Keys: l = load selected model to VRAM · p = park to RAM · u = unload · t = route/release selected engine · g = toggle gaming mode · r = scan engines · ? = help · q = quit"),
        L("Komut satırı: /status, /takeover <motor> --yes, /release <motor> --yes, /models unload <id> … (CLI ile aynı komutlar; Tab tamamlar)",
          "Command line: /status, /takeover <engine> --yes, /release <engine> --yes, /models unload <id> … (same commands as the CLI; Tab completes)")
    ];

    public Task<TakeoverPreviewResponse> PreviewTakeoverAsync(string providerKey, bool release, CancellationToken ct)
    {
        _client ??= _ctx.CreateClient();
        return _client.PreviewTakeoverAsync(new TakeoverRequest(Engine: providerKey, Release: release), ct);
    }

    public async Task<TakeoverApplyResponse> ApplyTakeoverAsync(string providerKey, bool release, CancellationToken ct)
    {
        _client ??= _ctx.CreateClient();
        var res = await _client.ApplyTakeoverAsync(new TakeoverRequest(Engine: providerKey, Release: release), ct);
        var tr = _ctx.Lang == "tr";
        foreach (var r in res.Results) Append((r.Ok ? "✓ " : "! ") + r.Name + ": " + r.Message(tr));
        await RefreshAsync(ct);
        return res;
    }

    public Task UnloadAsync(string modelId, CancellationToken ct) => SubmitAsync($"/models unload \"{modelId}\"", ct);

    /// <summary>Loads into VRAM; a model parked in RAM goes back to VRAM (queue and VRAM rules apply).</summary>
    public Task LoadAsync(string modelId, CancellationToken ct) => SubmitAsync($"/models load \"{modelId}\"", ct);

    public Task ParkAsync(string modelId, CancellationToken ct) => SubmitAsync($"/models park \"{modelId}\"", ct);

    public async Task ToggleGamingAsync(CancellationToken ct)
    {
        try
        {
            _client ??= _ctx.CreateClient();
            var status = await _client.GetStatusAsync(ct);
            await _client.SetGamingAsync(!status.GamingMode, ct);
            Append(!status.GamingMode ? L("Oyun modu AÇIK", "Gaming mode ON") : L("Oyun modu kapalı", "Gaming mode off"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Append($"! {ex.Message}");
        }
        await RefreshAsync(ct);
    }

    public async Task ScanAsync(CancellationToken ct)
    {
        try
        {
            _client ??= _ctx.CreateClient();
            var found = await _client.ScanAsync(ct);
            Append(L($"Tarama: {found.Count(b => b.Online)} motor çevrimiçi", $"Scan: {found.Count(b => b.Online)} engine(s) online"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Append($"! {ex.Message}");
        }
        await RefreshAsync(ct);
    }

    public async Task StartDaemonAsync(CancellationToken ct)
    {
        Append(L("Servis başlatılıyor…", "Starting the daemon…"));
        var result = await Daemon.StartAsync(_ctx, ct);
        Append(result.Ok
            ? L($"Servis çalışıyor (pid {result.Pid}).", $"Daemon running (pid {result.Pid}).")
            : "! " + (result.Error ?? L("Servis başlatılamadı.", "The daemon could not start.")));
        await RefreshAsync(ct);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _refreshGate.Dispose();
    }
}
