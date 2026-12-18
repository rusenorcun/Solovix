using Solovix.App.Localization;
using Solovix.App.Services;
using Solovix.Core.Models;

namespace Solovix.App.Helpers;

/// <summary>Pinned-port state as the UI shows it. The daemon restarts its listeners itself when pins change.</summary>
public static class PinnedPorts
{
    public enum State { Listening, Busy, Disabled, GatewayOff, NotStarted }

    public sealed record Status(State State, string Text, string FgKey, string BgKey, string? Tip);

    public static Status GetStatus(DaemonConnection daemon, PinnedListenerConfig cfg)
    {
        var loc = Loc.Instance;
        if (!cfg.Enabled)
            return new Status(State.Disabled, loc["PinnedDisabled"], "TextSecondaryBrush", "SubtleFillBrush", null);
        if (!daemon.GatewayRunning)
            return new Status(State.GatewayOff, loc["PinnedGatewayOff"], "TextSecondaryBrush", "SubtleFillBrush", null);

        var target = $"{cfg.TargetHost}:{cfg.TargetPort}";
        var st = daemon.Status?.Pins.FirstOrDefault(p => p.Port == cfg.Port && string.Equals(p.Target, target, StringComparison.OrdinalIgnoreCase));
        if (st is null || (!st.Listening && st.Error is null))
            return new Status(State.NotStarted, loc["PinnedNotStarted"], "WarningBrush", "WarningBgBrush", null);

        return st.Listening
            ? new Status(State.Listening, loc["PinnedListening"], "SuccessBrush", "SuccessBgBrush", null)
            : new Status(State.Busy, loc["PinnedBusy"], "DangerBrush", "DangerBgBrush", st.Error);
    }

    public static string Mapping(PinnedListenerConfig cfg) => $"{cfg.Port} → {cfg.TargetHost}:{cfg.TargetPort}";
}
