using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Solovix.Core.Models;

namespace Solovix.Core.Config;

// The file formats of %APPDATA%\Solovix. Property names are written in snake_case
// (ConfigMapper.JsonOptions); defaults match AppSettings so a file may list only what it changes.
// [Range]/[AllowedValues] feed both the exported JSON schema and ConfigValidator.

/// <summary>config.json</summary>
public sealed class ConfigDocument
{
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }

    public GatewaySection Gateway { get; set; } = new();
    public QueueSection Queue { get; set; } = new();
    public MemorySection Memory { get; set; } = new();
    public GamingSection Gaming { get; set; } = new();
    public LogsSection Logs { get; set; } = new();
    public UiSection Ui { get; set; } = new();
}

public sealed class GatewaySection
{
    [Description("Address the gateway listens on.")]
    public string Host { get; set; } = "127.0.0.1";

    [Range(1, 65535), Description("Gateway port (OpenAI-compatible API at http://host:port/v1).")]
    public int Port { get; set; } = 11111;

    [Range(1, 86400), Description("Seconds between background engine rescans.")]
    public double RefreshSec { get; set; } = 15.0;

    [Range(1, 86400)]
    public double UnloadTimeoutSec { get; set; } = 60.0;

    [Range(0, 600)]
    public double UnloadSettleSec { get; set; } = 1.0;

    [Range(1, 604800)]
    public double UpstreamTimeoutSec { get; set; } = 1800.0;

    [Description("Show models as 'name (engine)'.")]
    public bool TagModels { get; set; } = true;

    [Description("Ports engine discovery never probes.")]
    public List<int> IgnorePorts { get; set; } = [];

    [Description("Browser origins allowed to call the gateway besides localhost pages; \"*\" allows all.")]
    public List<string> AllowedOrigins { get; set; } = [];

    [Description("Keep Strata engines in step with %LOCALAPPDATA%\\Strata\\launch\\*.json.")]
    public bool AutoSyncStrataPresets { get; set; } = true;
}

public sealed class QueueSection
{
    public QueuePolicy Policy { get; set; } = QueuePolicy.LoadedModelPriority;

    [Range(0, 1000), Description("How many times a request may be skipped by a prioritized one.")]
    public int MaxSkip { get; set; } = 3;
}

public sealed class MemorySection
{
    public MemoryEvictionPolicy Eviction { get; set; } = MemoryEvictionPolicy.FullUnload;
    public bool SafeParking { get; set; } = true;

    [Range(0, 1048576)]
    public long SafetyMarginMb { get; set; } = 2048;

    public UnknownModelSizePolicy UnknownSizePolicy { get; set; } = UnknownModelSizePolicy.UseEstimate;

    [Range(128, 1048576)]
    public long DefaultModelSizeMb { get; set; } = 8192;

    [NotEmpty, Description("Ollama keep_alive used when parking a model in RAM, e.g. \"30m\".")]
    public string OllamaParkKeepAlive { get; set; } = "30m";
}

public sealed class GamingSection
{
    [Description("Reject all inference requests while true.")]
    public bool Enabled { get; set; }
}

public sealed class LogsSection
{
    [Range(0, 36500), Description("Days of daily log files to keep; 0 keeps them forever.")]
    public int RetentionDays { get; set; } = 30;

    public bool PromptPreview { get; set; } = true;
}

public sealed class UiSection
{
    [AllowedValues("tr", "en")]
    public string Language { get; set; } = "tr";

    public AppThemeMode Theme { get; set; } = AppThemeMode.System;
    public bool MinimizeToTray { get; set; } = true;
    public bool StartMinimized { get; set; }
}

/// <summary>engines\&lt;id&gt;.json (the id is the file name).</summary>
public sealed class EngineDocument
{
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }

    public string Name { get; set; } = "Local Engine";

    [Description("ollama, strata, lmstudio, llamacpp, vllm, openai ...")]
    public string Type { get; set; } = "ollama";

    public string Host { get; set; } = "127.0.0.1";

    [Range(1, 65535)]
    public int Port { get; set; } = 11434;

    public bool Enabled { get; set; } = true;
    public List<string> Models { get; set; } = [];

    [Range(0, 1048576)]
    public long? EstimatedSizeMb { get; set; }

    public bool AutoStart { get; set; }
    public EngineStartMode StartMode { get; set; } = EngineStartMode.Process;
    public string StartCommand { get; set; } = string.Empty;
    public string StartArguments { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;

    [Range(1, 86400)]
    public int StartupTimeoutSec { get; set; } = 60;

    public bool RestoreAfterRequest { get; set; } = true;

    [Range(0, 86400)]
    public int IdleStopDelaySec { get; set; } = 5;
}

/// <summary>pins.json</summary>
public sealed class PinsDocument
{
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }

    public List<PinDocument> Pins { get; set; } = [];
}

public sealed class PinDocument
{
    public string Name { get; set; } = string.Empty;

    [Range(1, 65535)]
    public int Port { get; set; }

    public string TargetHost { get; set; } = "127.0.0.1";

    [Range(1, 65535)]
    public int TargetPort { get; set; }

    public bool Enabled { get; set; } = true;
}

/// <summary>The string must hold more than white space (schema: minLength 1).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class NotEmptyAttribute : Attribute;
