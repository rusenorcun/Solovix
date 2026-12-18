namespace Solovix.Core.Models;

public sealed class ManualEngineConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Local Engine";
    public string EngineType { get; set; } = "ollama";
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 11434;
    public bool Enabled { get; set; } = true;

    public List<string> ManualModels { get; set; } = [];
    public long? EstimatedModelSizeMb { get; set; }

    public bool AutoStartEnabled { get; set; }
    public EngineStartMode StartMode { get; set; } = EngineStartMode.Process;
    public string StartCommand { get; set; } = string.Empty;
    public string StartArguments { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public string WindowsServiceName { get; set; } = string.Empty;
    public int StartupTimeoutSec { get; set; } = 60;
    public bool RestoreAfterRequest { get; set; } = true;
    public int IdleStopDelaySec { get; set; } = 5;

    public ManualEngineConfig Clone()
    {
        return new ManualEngineConfig
        {
            Id = Id,
            Name = Name,
            EngineType = EngineType,
            Host = Host,
            Port = Port,
            Enabled = Enabled,
            ManualModels = [.. ManualModels],
            EstimatedModelSizeMb = EstimatedModelSizeMb,
            AutoStartEnabled = AutoStartEnabled,
            StartMode = StartMode,
            StartCommand = StartCommand,
            StartArguments = StartArguments,
            WorkingDirectory = WorkingDirectory,
            WindowsServiceName = WindowsServiceName,
            StartupTimeoutSec = StartupTimeoutSec,
            RestoreAfterRequest = RestoreAfterRequest,
            IdleStopDelaySec = IdleStopDelaySec
        };
    }
}
