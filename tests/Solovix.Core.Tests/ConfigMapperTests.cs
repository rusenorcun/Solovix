using System.Text.Json;
using Solovix.Core.Config;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class ConfigMapperTests
{
    internal static AppSettings NonDefaultSettings() => new()
    {
        Host = "127.0.0.2",
        Port = 12345,
        AutoRefreshSec = 7,
        UnloadTimeoutSec = 42,
        UnloadSettleSec = 2.5,
        UpstreamTimeoutSec = 900,
        TagModels = false,
        IgnorePorts = [1234, 5678],
        AutoSyncStrataPresets = false,
        AllowedOrigins = ["https://chat.example"],
        QueuePolicy = QueuePolicy.SmallestModelFirst,
        MaxSkipCount = 5,
        EvictionPolicy = MemoryEvictionPolicy.ParkToRam,
        SafeParkingEnabled = false,
        MemorySafetyMarginMb = 1024,
        UnknownSizePolicy = UnknownModelSizePolicy.BlockConservatively,
        DefaultModelSizeEstimateMb = 4096,
        OllamaParkKeepAlive = "10m",
        GamingModeEnabled = true,
        Language = "en",
        Theme = AppThemeMode.Light,
        MinimizeToTrayOnClose = false,
        StartMinimized = true,
        LogPromptPreview = false,
        LogRetentionDays = 9,
        ManualEngines =
        [
            new ManualEngineConfig
            {
                Id = "llama",
                Name = "Llama box",
                EngineType = "llamacpp",
                Host = "127.0.0.1",
                Port = 8080,
                Enabled = false,
                ManualModels = ["qwen-14b"],
                EstimatedModelSizeMb = 9200,
                AutoStartEnabled = true,
                StartMode = EngineStartMode.WindowsService,
                StartCommand = "llama-server",
                StartArguments = "--port 8080",
                WorkingDirectory = @"C:\llama",
                WindowsServiceName = "llamasvc",
                StartupTimeoutSec = 33,
                RestoreAfterRequest = false,
                IdleStopDelaySec = 11
            },
            new ManualEngineConfig { Id = "alpha", Name = "Alpha", Port = 9000 }
        ],
        PinnedListeners =
        [
            new PinnedListenerConfig { Name = "Strata compat", Port = 8082, TargetHost = "127.0.0.1", TargetPort = 18082, Enabled = false }
        ]
    };

    [Fact]
    public void RoundTrip_PreservesEveryField()
    {
        var original = NonDefaultSettings();
        var docs = ConfigMapper.ToDocuments(original);
        var back = ConfigMapper.FromDocuments(docs.Config, docs.Engines, docs.Pins);

        var opts = new JsonSerializerOptions { WriteIndented = true };
        var expected = original.Clone();
        expected.ManualEngines = [.. expected.ManualEngines.OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase)];
        Assert.Equal(JsonSerializer.Serialize(expected, opts), JsonSerializer.Serialize(back, opts));
    }

    [Fact]
    public void Engines_AreSortedById()
    {
        var docs = ConfigMapper.ToDocuments(NonDefaultSettings());
        Assert.Equal(["alpha", "llama"], docs.Engines.Select(e => e.Id).ToArray());
    }

    [Fact]
    public void Documents_UseSnakeCase_AndSnakeCaseEnums()
    {
        var docs = ConfigMapper.ToDocuments(NonDefaultSettings());
        var json = JsonSerializer.Serialize(docs.Config, ConfigMapper.JsonOptions);
        Assert.Contains("\"safe_parking\": false", json);
        Assert.Contains("\"policy\": \"smallest_model_first\"", json);
        Assert.Contains("\"eviction\": \"park_to_ram\"", json);
        Assert.Contains("\"enabled\": true", json); // gaming.enabled
    }
}
