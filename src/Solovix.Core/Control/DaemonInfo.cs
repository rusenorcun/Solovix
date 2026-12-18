using System.Diagnostics;
using System.Text.Json;
using Solovix.Core.Config;

namespace Solovix.Core.Control;

/// <summary>%LOCALAPPDATA%\Solovix\run\daemon.json: who the running daemon is, for status/stop fallbacks.</summary>
public sealed record DaemonInfo(int Pid, DateTimeOffset StartedAt, string Version, string Pipe, string? Exe, string? GatewayUrl)
{
    public static DaemonInfo? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return CoreJson.Deserialize<DaemonInfo>(File.ReadAllText(path), ControlJson.Options);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Write(string path) => AtomicFile.Write(path, CoreJson.Serialize(this, ControlJson.Indented));

    /// <summary>True when the pid still belongs to a live process started at about the recorded time.</summary>
    public bool IsProcessAlive()
    {
        try
        {
            using var p = Process.GetProcessById(Pid);
            if (p.HasExited) return false;
            var started = new DateTimeOffset(p.StartTime);
            return (StartedAt - started).Duration() < TimeSpan.FromMinutes(5);
        }
        catch
        {
            return false;
        }
    }
}
