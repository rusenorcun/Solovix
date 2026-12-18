using System.CommandLine;
using System.CommandLine.Parsing;
using Solovix.Cli.Commands;
using Solovix.Core.Control;
using Solovix.Core.Engines;
using Solovix.Core.Takeover;

namespace Solovix.Cli.Tui;

/// <summary>One line of a TUI list; ModelId is set on model lines (u = unload), ProviderKey on engine lines (t = takeover/release).</summary>
public sealed record TuiItem(string Text, string? ModelId = null, string? ProviderKey = null);

/// <summary>What the TUI shows, built from daemon data only (no Terminal.Gui types, so it is unit-testable).</summary>
public sealed class TuiState
{
    public bool Connected { get; init; }
    public string Header { get; init; } = "";
    public double VramFraction { get; init; }
    public double RamFraction { get; init; }
    public string VramText { get; init; } = "";
    public string RamText { get; init; } = "";
    public IReadOnlyList<TuiItem> Engines { get; init; } = [];
    public IReadOnlyList<TuiItem> Activity { get; init; } = [];
    public IReadOnlyList<string> ModelIds { get; init; } = [];
    public IReadOnlyList<string> EngineIds { get; init; } = [];
    public IReadOnlyList<int> Ports { get; init; } = [];
    public IReadOnlyList<string> Providers { get; init; } = [];
    public IReadOnlyList<TakeoverEngineStatus> TakeoverEngines { get; init; } = [];

    public static string GroupKey(string? engine) => ProviderGroups.Key(engine);

    public static string ProviderName(string key) => ProviderGroups.DisplayName(key);

    public static TuiState From(
        StatusDto? st,
        IReadOnlyList<ModelDto> models,
        IReadOnlyList<EngineDto> engines,
        Func<string, string, string> L,
        TakeoverOverviewDto? takeover = null)
    {
        if (st is null)
        {
            return new TuiState
            {
                Connected = false,
                Header = L("Solovix servisi çalışmıyor — başlatmak için /start", "Solovix daemon is not running — /start to start it")
            };
        }

        var gateway = st.Gateway.Running ? st.Gateway.Url : L($"gateway kapalı ({st.Gateway.Error})", $"gateway stopped ({st.Gateway.Error})");
        var header = $"Solovix {st.Daemon.Version} · {gateway} · {L("Oyun modu", "Gaming")}: {(st.GamingMode ? L("AÇIK", "ON") : L("kapalı", "off"))} · " +
                     $"{L("kuyruk", "queue")}: {st.QueuePolicy} · {L("boşaltma", "eviction")}: {st.EvictionPolicy}";
        var m = st.Memory;
        var takeoverList = takeover?.Engines ?? [];

        string TakeoverBadge(string groupKey)
        {
            var groupItems = takeoverList.Where(t => string.Equals(t.Group, groupKey, StringComparison.OrdinalIgnoreCase)).ToList();
            if (groupItems.Count == 0) return "";
            if (groupItems.All(t => t.State == TakeoverStatusKind.ThroughSolovix))
                return "  · " + L("Solovix üzerinden", "through Solovix");
            if (groupItems.Any(t => t.State == TakeoverStatusKind.PortInUse))
                return "  · " + L("port dolu", "port in use");
            if (groupItems.Any(t => t.State == TakeoverStatusKind.Direct))
                return "  · " + L("doğrudan", "direct");
            if (groupItems.Any(t => t.State == TakeoverStatusKind.Incompatible))
                return "  · " + L("uyumsuz", "incompatible");
            return "";
        }

        // Engines grouped by provider, then server (port), then models: the WPF Engines page layout.
        var items = new List<TuiItem>();
        var shownGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in st.Backends
                     .GroupBy(b => GroupKey(b.Engine))
                     .OrderBy(g => ProviderGroups.Order(g.Key))
                     .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            shownGroups.Add(group.Key);
            var servers = group.OrderBy(b => b.Port).ToList();
            items.Add(new TuiItem($"▾ {ProviderName(group.Key)}  ({servers.Count(b => b.Online)}/{servers.Count} online){TakeoverBadge(group.Key)}", ProviderKey: group.Key));
            foreach (var b in servers)
            {
                items.Add(new TuiItem($"  :{b.Port}  {(b.Online ? "● online" : "○ offline")}{(b.Manual ? "  [manual]" : "")}", ProviderKey: group.Key));
                foreach (var raw in b.Models)
                {
                    var dto = models.FirstOrDefault(x => x.Port == b.Port && string.Equals(x.RawId, raw, StringComparison.OrdinalIgnoreCase));
                    var id = dto?.Id ?? raw;
                    var loaded = st.Loaded.FirstOrDefault(l => l.Port == b.Port && (string.Equals(l.Model, raw, StringComparison.OrdinalIgnoreCase) || string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase)));
                    var mark = loaded is null ? " " : loaded.Residency == "ram_parked" ? "R" : "V";
                    items.Add(new TuiItem($"    [{mark}] {id}{(dto?.SizeMb is double mb ? $"  {Fmt.Mb(mb)}" : "")}", id, group.Key));
                }
            }
        }

        // Also show installed/blocked takeover groups not yet in st.Backends (e.g. PortInUse or offline installed Ollama)
        foreach (var tg in takeoverList
                     .Where(t => t.State != TakeoverStatusKind.NotInstalled && !shownGroups.Contains(t.Group))
                     .GroupBy(t => t.Group)
                     .OrderBy(g => ProviderGroups.Order(g.Key)))
        {
            items.Add(new TuiItem($"▾ {ProviderName(tg.Key)}  (0/0 online){TakeoverBadge(tg.Key)}", ProviderKey: tg.Key));
            foreach (var t in tg.Where(x => x.State == TakeoverStatusKind.PortInUse && x.Conflict is not null))
            {
                items.Add(new TuiItem($"  ! :{t.Conflict!.Port} {t.Conflict.Process} (PID {t.Conflict.Pid})", ProviderKey: tg.Key));
            }
        }

        if (items.Count == 0) items.Add(new TuiItem(L("(motor bulunamadı — r ile tara)", "(no engines found — r to scan)")));

        var activity = new List<TuiItem>();
        if (takeover?.HasUnfinishedRecovery == true)
        {
            activity.Add(new TuiItem(L("! Önceki oturumdan kalan yönlendirme kurtarıldı (/release --all --yes ile geri al)", "! Unfinished takeover recovered (/release --all --yes to undo)")));
            activity.Add(new TuiItem(""));
        }
        activity.Add(new TuiItem(L("Bellekteki modeller", "Loaded models")));
        activity.AddRange(st.Loaded.Count == 0
            ? [new TuiItem(L("  (yok)", "  (none)"))]
            : st.Loaded.Select(l => new TuiItem($"  {Fmt.Where(l.Residency),-4}  {l.Id}  {Fmt.Mb(l.VramMb ?? l.SizeMb)}", l.Id)));
        activity.Add(new TuiItem(""));
        activity.Add(new TuiItem(L("Aktif istek", "Active request")));
        activity.Add(new TuiItem(st.Active is { } a ? $"  #{a.ReqId} {a.Model} ({a.Engine}) · {a.Client}" : L("  (yok)", "  (none)")));
        activity.Add(new TuiItem(""));
        activity.Add(new TuiItem($"{L("Kuyruk", "Queue")} ({st.Queue.Count})"));
        activity.AddRange(st.Queue.Select(q => new TuiItem($"  #{q.ReqId} {q.Model} · {q.Client} · skip {q.SkipCount}")));
        if (st.Pins.Count > 0)
        {
            activity.Add(new TuiItem(""));
            activity.Add(new TuiItem(L("Sabit portlar", "Pinned ports")));
            activity.AddRange(st.Pins.Select(p => new TuiItem($"  {p.Port} → {p.Target}  {(p.Listening ? "listening" : p.Enabled ? p.Error ?? "not started" : "disabled")}")));
        }
        if (st.ConfigErrors.Count > 0)
        {
            activity.Add(new TuiItem(""));
            activity.Add(new TuiItem(L("Geçersiz ayar dosyaları", "Invalid config files")));
            activity.AddRange(st.ConfigErrors.Select(e => new TuiItem($"  {Path.GetFileName(e.File)}: {e.Message}")));
        }

        return new TuiState
        {
            Connected = true,
            Header = header,
            VramFraction = m.HasGpu && m.TotalVramMb > 0 ? Math.Clamp(m.UsedVramMb / m.TotalVramMb, 0, 1) : 0,
            RamFraction = m.TotalRamMb > 0 ? Math.Clamp((m.TotalRamMb - m.AvailableRamMb) / m.TotalRamMb, 0, 1) : 0,
            VramText = m.HasGpu ? $"VRAM {Fmt.Mb(m.UsedVramMb)} / {Fmt.Mb(m.TotalVramMb)}" : "VRAM -",
            RamText = $"RAM {Fmt.Mb(m.TotalRamMb - m.AvailableRamMb)} / {Fmt.Mb(m.TotalRamMb)}",
            Engines = items,
            Activity = activity,
            ModelIds = models.Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            EngineIds = engines.Select(e => e.Id).ToList(),
            Ports = st.Pins.Select(p => p.Port).ToList(),
            Providers = engines.Select(e => ProviderGroups.Key(e.Type))
                .Concat(st.Backends.Select(b => ProviderGroups.Key(b.Engine)))
                .Concat(takeoverList.Where(t => t.State != TakeoverStatusKind.NotInstalled).Select(t => t.Group))
                .Distinct().OrderBy(ProviderGroups.Order).ToList(),
            TakeoverEngines = takeoverList
        };
    }
}

/// <summary>Tab completion for the TUI command line: command names from the CLI tree, then model ids, engine ids, ports.</summary>
public static class TuiCompletion
{
    public static IReadOnlyList<string> Candidates(RootCommand root, string line, TuiState state)
    {
        var text = line.TrimStart('/');
        var tokens = CommandLineParser.SplitCommandLine(text).ToList();
        var endsWithSpace = text.EndsWith(' ');
        var partial = endsWithSpace || tokens.Count == 0 ? "" : tokens[^1];
        var head = string.Join(' ', endsWithSpace ? tokens : tokens.Take(Math.Max(0, tokens.Count - 1))).ToLowerInvariant();

        IEnumerable<string> values = head switch
        {
            "models load" or "models unload" or "models park" or "load" or "unload" or "park" => state.ModelIds,
            "list -p" or "list --provider" or "ls -p" or "ls --provider" or "models list -p" or "models list --provider" => state.Providers,
            "engine show" or "engine edit" or "engine remove" or "engine enable" or "engine disable" or "engine test" or "engine start" or "engine stop" => state.EngineIds,
            "takeover" => state.Providers.Concat(state.TakeoverEngines.Select(t => t.Id)).Concat(["status", "--all"]),
            "release" => state.Providers.Concat(state.TakeoverEngines.Select(t => t.Id)).Concat(["--all"]),
            "pin remove" or "pin enable" or "pin disable" => state.Ports.Select(p => p.ToString()),
            _ => OtherCommands.Completions(root, "solovix " + text, null)
        };
        return values.Where(v => v.StartsWith(partial, StringComparison.OrdinalIgnoreCase)).Distinct().OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The line after Tab: the unique candidate (quoted if it has spaces), or the candidates' common prefix.</summary>
    public static string Complete(RootCommand root, string line, TuiState state, out IReadOnlyList<string> candidates)
    {
        candidates = Candidates(root, line, state);
        if (candidates.Count == 0) return line;
        var text = line;
        var endsWithSpace = text.EndsWith(' ');
        var lastSpace = text.LastIndexOf(' ');
        var prefixPart = endsWithSpace ? text : lastSpace < 0 ? (text.StartsWith('/') ? "/" : "") : text[..(lastSpace + 1)];
        if (!endsWithSpace && lastSpace >= 0 && text[(lastSpace + 1)..].StartsWith('"'))
        {
            // A quoted value being typed: replace from the quote.
            prefixPart = text[..text.LastIndexOf('"', lastSpace)];
        }
        string Quote(string v) => v.Contains(' ') ? $"\"{v}\"" : v;

        if (candidates.Count == 1) return prefixPart + Quote(candidates[0]) + " ";
        var common = candidates.Aggregate((a, b) =>
        {
            var n = 0;
            while (n < a.Length && n < b.Length && char.ToLowerInvariant(a[n]) == char.ToLowerInvariant(b[n])) n++;
            return a[..n];
        });
        var currentPartial = endsWithSpace ? "" : text[(lastSpace + 1)..].Trim('"');
        return common.Length > currentPartial.Length ? prefixPart + (common.Contains(' ') ? "\"" + common : common) : line;
    }
}

/// <summary>Runs a command-line entry (with or without the leading '/') through the CLI tree, capturing its output.</summary>
public static class TuiCommands
{
    public static async Task<(int ExitCode, string Output)> RunAsync(CliContext ctx, string line, CancellationToken ct)
    {
        var args = CommandLineParser.SplitCommandLine(line.Trim().TrimStart('/')).ToArray();
        if (args.Length == 0) return (0, "");
        var output = new StringWriter();
        var sub = ctx.ForCapture(output);
        var code = await CliApp.RunAsync(args, sub, ct);
        return (code, output.ToString().TrimEnd());
    }
}
