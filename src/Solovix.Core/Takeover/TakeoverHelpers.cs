using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Solovix.Core.Engines;
using Solovix.Core.Models;

namespace Solovix.Core.Takeover;

public static class TakeoverHelpers
{
    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        var h = host.Trim();
        return h.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
               h.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               h.Equals("::1", StringComparison.OrdinalIgnoreCase) ||
               h.Equals("[::1]", StringComparison.OrdinalIgnoreCase) ||
               h.Equals("0.0.0.0", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryParseOllamaHost(string? raw, int defaultPort, out string host, out int port)
    {
        host = "127.0.0.1";
        port = defaultPort;
        if (string.IsNullOrWhiteSpace(raw)) return true;

        var s = raw.Trim();
        if (!s.Contains("://", StringComparison.Ordinal)) s = "http://" + (s.StartsWith(':') ? "127.0.0.1" + s : s);
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            host = uri.Host;
            port = uri.IsDefaultPort && !raw.Contains(":80", StringComparison.Ordinal) ? defaultPort : uri.Port;
            return port is >= 1 and <= 65535;
        }
        return false;
    }

    public static int ChooseHiddenPort(int publicPort, int offset, AppSettings settings, ITakeoverSystem sys, ISet<int>? reserved = null)
    {
        var start = publicPort + offset;
        if (start is < 1024 or > 65535) start = 20000;

        for (var i = 0; i < 20000; i++)
        {
            var candidate = start + i;
            if (candidate > 65535) candidate = 15000 + (candidate - 65536);
            if (candidate == publicPort || candidate == settings.Port) continue;
            if (reserved is not null && reserved.Contains(candidate)) continue;
            if (settings.PinnedListeners.Any(p => p.Port == candidate || p.TargetPort == candidate)) continue;
            if (sys.IsPortFree(candidate)) return candidate;
        }
        throw new InvalidOperationException($"No free hidden port available for {publicPort}.");
    }

    public static PortConflictInfo BuildConflict(PortOwner owner, ITakeoverSystem sys)
    {
        var proc = owner.ProcessName;
        if (proc != "?" && !proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) proc += ".exe";
        var (task, service) = sys.FindAutostartOrigin(owner);
        return new PortConflictInfo(owner.Port, owner.ProcessId, proc, task, service);
    }

    public static bool IsPinnedBySolovix(AppSettings settings, int publicPort)
        => settings.PinnedListeners.Any(p => p.Enabled && p.Port == publicPort);

    /// <summary>The port is held by this daemon itself for one of its pins (already routed through Solovix).</summary>
    public static bool IsOwnPin(TakeoverContext ctx, AppSettings settings, int port, PortOwner owner)
        => ctx.IsDaemonRunning && owner.ProcessId == Environment.ProcessId && IsPinnedBySolovix(settings, port);

    /// <summary>The user's pins on <paramref name="ports"/> (copies), recorded so release can put them back.</summary>
    public static List<PinnedListenerConfig> PinsOn(AppSettings settings, IEnumerable<int> ports)
    {
        var set = ports.ToHashSet();
        return settings.PinnedListeners.Where(p => set.Contains(p.Port)).Select(p => p.Clone()).ToList();
    }

    /// <summary>Replaces whatever pin is on <paramref name="port"/> with Solovix's own pin to the hidden port.</summary>
    public static void SetPin(AppSettings s, string name, int port, string host, int hiddenPort)
    {
        s.PinnedListeners.RemoveAll(p => p.Port == port);
        s.PinnedListeners.Add(new PinnedListenerConfig { Name = name, Port = port, TargetHost = host, TargetPort = hiddenPort, Enabled = true });
    }

    /// <summary>Removes the pins the takeover added (port → one of its hidden ports) and puts back the user's pins it replaced.</summary>
    public static void RestorePins(AppSettings s, TakeoverEntry entry, IReadOnlySet<int> hiddenPorts)
    {
        foreach (var port in entry.AddedPinPorts)
            s.PinnedListeners.RemoveAll(p => p.Port == port && hiddenPorts.Contains(p.TargetPort));
        foreach (var old in entry.RemovedPins)
            if (!s.PinnedListeners.Any(p => p.Port == old.Port)) s.PinnedListeners.Add(old.Clone());
    }

    /// <summary>
    /// The answer when an engine is not in a state to be taken: already through Solovix (manual setups untouched),
    /// not installed, port held by another program, or incompatible. Null when the takeover can go ahead.
    /// </summary>
    public static TakeoverStepOutcome? Precheck(TakeoverContext ctx, TakeoverEngineStatus st, string entryKey)
    {
        switch (st.State)
        {
            case TakeoverStatusKind.ThroughSolovix:
                if (!st.ManualSetup)
                    ctx.StateStore.Mutate(s => { if (s.Entries.TryGetValue(entryKey, out var e)) e.Enabled = true; });
                return new TakeoverStepOutcome(st.Id, st.Group, st.Name, Ok: true, Changed: false, Skipped: false, ChangesEnvironment: false,
                    MessageTr: $"{st.Name} zaten Solovix üzerinden geçiyor.",
                    MessageEn: $"{st.Name} already routes through Solovix.");
            case TakeoverStatusKind.NotInstalled:
                return new TakeoverStepOutcome(st.Id, st.Group, st.Name, Ok: false, Changed: false, Skipped: true, ChangesEnvironment: false,
                    MessageTr: $"{st.Name} bu bilgisayarda bulunamadı.",
                    MessageEn: $"{st.Name} was not found on this computer.",
                    ErrorCode: "not_installed");
            case TakeoverStatusKind.PortInUse when st.Conflict is { } conflict:
                ctx.LogLifecycle?.Invoke("takeover_port_in_use", conflict.FormatMessage(tr: false), st.Group);
                return new TakeoverStepOutcome(st.Id, st.Group, st.Name, Ok: false, Changed: false, Skipped: false, ChangesEnvironment: false,
                    MessageTr: conflict.FormatMessage(tr: true),
                    MessageEn: conflict.FormatMessage(tr: false),
                    ErrorCode: "port_in_use",
                    Conflict: conflict);
            case TakeoverStatusKind.Incompatible:
                return new TakeoverStepOutcome(st.Id, st.Group, st.Name, Ok: false, Changed: false, Skipped: true, ChangesEnvironment: false,
                    MessageTr: st.ReasonTr ?? "Uyumsuz",
                    MessageEn: st.ReasonEn ?? "Incompatible",
                    ErrorCode: "incompatible",
                    GuideTr: st.GuideTr,
                    GuideEn: st.GuideEn);
            default:
                return null;
        }
    }

    /// <summary>Release of an engine with no active record: drops a stale entry; a manual setup is reported as untouched.</summary>
    public static TakeoverStepOutcome NothingToRelease(TakeoverContext ctx, string entryKey, TakeoverEntry? entry, bool forShutdown, TakeoverEngineStatus? st, string id, string group, string name)
    {
        if (!forShutdown && entry is not null) ctx.StateStore.Mutate(s => s.Entries.Remove(entryKey));
        var manual = st?.ManualSetup == true;
        return new TakeoverStepOutcome(id, group, name, Ok: true, Changed: false, Skipped: false, ChangesEnvironment: false,
            MessageTr: manual ? $"Elle yapılmış {name} ayarına dokunulmadı." : "Geri alınacak bir değişiklik yok.",
            MessageEn: manual ? $"Manual {name} setup was left untouched." : "Nothing to release.");
    }

    /// <summary>Last step of every release: the record goes (or stays as "switch on" for the next start), a rescan, a log line.</summary>
    public static async Task<TakeoverStepOutcome> FinishReleaseAsync(
        TakeoverContext ctx, string entryKey, TakeoverEntry entry, bool forShutdown, bool settingsOnly, bool timedOut,
        string id, string group, string name, bool changesEnvironment, string doneTr, string doneEn, CancellationToken ct)
    {
        ctx.StateStore.Mutate(s =>
        {
            if (forShutdown && entry.Enabled)
                s.Entries[entryKey] = new TakeoverEntry { Id = entry.Id.Length > 0 ? entry.Id : id, Group = group, Enabled = true, Active = false };
            else
                s.Entries.Remove(entryKey);
        });

        if (!forShutdown && ctx.RescanAsync is not null)
        {
            try { await ctx.RescanAsync(ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        }

        ctx.LogLifecycle?.Invoke("takeover_released", $"{name} restored{(settingsOnly ? " (settings only)" : "")}{(timedOut ? " (restart timed out)" : "")}.", group);
        return new TakeoverStepOutcome(id, group, name, Ok: true, Changed: true, Skipped: false, ChangesEnvironment: changesEnvironment,
            MessageTr: timedOut ? $"{name} ayarları eski haline döndü; yeniden başlatma zaman aşımına uğradı." : doneTr,
            MessageEn: timedOut ? $"{name} settings were restored; the restart timed out." : doneEn);
    }

    public static PinnedListenerConfig? FindPinToTarget(AppSettings settings, int targetPort)
        => settings.PinnedListeners.FirstOrDefault(p => p.Enabled && p.TargetPort == targetPort && IsLoopbackHost(p.TargetHost));

    public static PinnedListenerConfig? FindPinOnPort(AppSettings settings, int publicPort)
        => settings.PinnedListeners.FirstOrDefault(p => p.Enabled && p.Port == publicPort && p.TargetPort != publicPort && IsLoopbackHost(p.TargetHost));

    public static void WriteBytesAtomic(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".solovix-tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Replaces only the top-level numeric "port" token in a UTF-8 JSON file, keeping BOM, whitespace,
    /// line endings and every other key untouched so takeover -> release restores the exact bytes.
    /// </summary>
    public static byte[] ReplaceTopLevelJsonPort(byte[] rawBytes, int newPort)
    {
        var hasBom = rawBytes is [0xEF, 0xBB, 0xBF, ..];
        var span = hasBom ? rawBytes.AsSpan(3) : rawBytes.AsSpan();

        var reader = new Utf8JsonReader(span, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        int valueStart = -1, valueLength = -1;
        string? currentProp = null;

        while (reader.Read())
        {
            if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName)
            {
                currentProp = reader.GetString();
            }
            else if (reader.CurrentDepth == 1 && currentProp == "port")
            {
                if (reader.TokenType == JsonTokenType.Number)
                {
                    valueStart = (int)reader.TokenStartIndex;
                    valueLength = reader.ValueSpan.Length;
                    break;
                }
                currentProp = null;
            }
            else if (reader.CurrentDepth == 1)
            {
                currentProp = null;
            }
        }

        if (valueStart < 0)
            throw new InvalidOperationException("JSON object has no top-level numeric 'port' field.");

        var portBytes = Encoding.ASCII.GetBytes(newPort.ToString(CultureInfo.InvariantCulture));
        var bomLen = hasBom ? 3 : 0;
        var outBytes = new byte[bomLen + span.Length - valueLength + portBytes.Length];
        if (hasBom)
        {
            outBytes[0] = 0xEF;
            outBytes[1] = 0xBB;
            outBytes[2] = 0xBF;
        }
        span[..valueStart].CopyTo(outBytes.AsSpan(bomLen));
        portBytes.CopyTo(outBytes.AsSpan(bomLen + valueStart));
        span[(valueStart + valueLength)..].CopyTo(outBytes.AsSpan(bomLen + valueStart + portBytes.Length));

        // Sanity-parse the resulting JSON before writing anything.
        using var _ = JsonDocument.Parse(outBytes.AsMemory(bomLen));
        return outBytes;
    }

    private static readonly Regex PortArgRegex = new(
        @"(?<prefix>(?:^|\s)(?:--port|-p)(?:\s+|=))(?<quote>""?)(?<port>\d{1,5})(?<endquote>""?)(?=\s|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool HasPortArgument(string? args, int expectedPort)
    {
        if (string.IsNullOrWhiteSpace(args)) return false;
        foreach (Match m in PortArgRegex.Matches(args))
        {
            if (int.TryParse(m.Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p == expectedPort)
                return true;
        }
        return false;
    }

    public static bool TryReplacePortArgument(string? args, int oldPort, int newPort, out string updated)
    {
        updated = args ?? string.Empty;
        if (string.IsNullOrWhiteSpace(args)) return false;

        var replaced = false;
        updated = PortArgRegex.Replace(args, m =>
        {
            if (!replaced && int.TryParse(m.Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p == oldPort)
            {
                replaced = true;
                return $"{m.Groups["prefix"].Value}{m.Groups["quote"].Value}{newPort.ToString(CultureInfo.InvariantCulture)}{m.Groups["endquote"].Value}";
            }
            return m.Value;
        });
        return replaced;
    }
}
