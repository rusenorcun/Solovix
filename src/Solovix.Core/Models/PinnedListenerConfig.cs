namespace Solovix.Core.Models;

/// <summary>
/// An extra port Solovix listens on that always talks to one engine, e.g. 8082 -> Strata 18082
/// or 11434 -> Ollama 11433. Clients configured for that port keep working unchanged, while their
/// inference requests still go through Solovix's queue and VRAM management. Everything else
/// (/health, /load status, /api/ps, ...) is forwarded to the engine as is.
/// </summary>
public sealed class PinnedListenerConfig
{
    public string Name { get; set; } = string.Empty;
    public int Port { get; set; }
    public string TargetHost { get; set; } = "127.0.0.1";
    public int TargetPort { get; set; }
    public bool Enabled { get; set; } = true;

    public string TargetBaseUrl => $"http://{TargetHost}:{TargetPort}";

    public PinnedListenerConfig Clone() => new()
    {
        Name = Name,
        Port = Port,
        TargetHost = TargetHost,
        TargetPort = TargetPort,
        Enabled = Enabled
    };
}
