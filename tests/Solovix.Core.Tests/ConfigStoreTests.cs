using System.Text.Json;
using System.Text.Json.Nodes;
using Solovix.Core.Config;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class ConfigStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "solovix_cfg_" + Guid.NewGuid().ToString("N"));
    private readonly ConfigPaths _paths;

    public ConfigStoreTests()
    {
        Directory.CreateDirectory(_dir);
        _paths = new ConfigPaths(_dir, Path.Combine(_dir, "run"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>A settings.json exactly as the 1.0 app wrote it (camelCase, enum names).</summary>
    private const string LegacyJson = """
    {
      "host": "127.0.0.1",
      "port": 11112,
      "autoRefreshSec": 15,
      "unloadTimeoutSec": 60,
      "unloadSettleSec": 1,
      "upstreamTimeoutSec": 1800,
      "tagModels": true,
      "ignorePorts": [ 9999 ],
      "autoSyncStrataPresets": true,
      "allowedOrigins": [ "https://chat.example" ],
      "queuePolicy": "EngineAffinity",
      "maxSkipCount": 4,
      "evictionPolicy": "ParkToRam",
      "safeParkingEnabled": true,
      "memorySafetyMarginMb": 2048,
      "unknownSizePolicy": "UseEstimate",
      "defaultModelSizeEstimateMb": 8192,
      "ollamaParkKeepAlive": "30m",
      "gamingModeEnabled": false,
      "manualEngines": [
        { "id": "strata-preset-qwen4", "name": "Strata qwen4", "engineType": "strata", "host": "127.0.0.1", "port": 18082,
          "enabled": true, "manualModels": [ "qwen4" ], "estimatedModelSizeMb": null, "autoStartEnabled": true,
          "startMode": "Process", "startCommand": "strata.cmd", "startArguments": "serve qwen4", "workingDirectory": "",
          "windowsServiceName": "", "startupTimeoutSec": 60, "restoreAfterRequest": true, "idleStopDelaySec": 5 }
      ],
      "pinnedListeners": [
        { "name": "Strata", "port": 8082, "targetHost": "127.0.0.1", "targetPort": 18082, "enabled": true }
      ],
      "language": "tr",
      "theme": "Dark",
      "minimizeToTrayOnClose": true,
      "startMinimized": false,
      "startWithWindows": false,
      "logPromptPreview": true,
      "logRetentionDays": 30
    }
    """;

    [Fact]
    public void Migration_SplitsLegacyFile_AndRenamesIt()
    {
        File.WriteAllText(_paths.LegacySettingsFile, LegacyJson);
        var store = new ConfigFileStore(_paths);

        Assert.True(store.MigrateLegacyIfNeeded());

        Assert.True(File.Exists(_paths.ConfigFile));
        Assert.True(File.Exists(_paths.PinsFile));
        Assert.True(File.Exists(_paths.EngineFile("strata-preset-qwen4")));
        Assert.False(File.Exists(_paths.LegacySettingsFile));
        Assert.True(File.Exists(_paths.LegacySettingsFile + ".migrated"));

        var loaded = store.Load();
        Assert.Empty(loaded.Errors);
        var s = loaded.Settings;
        Assert.Equal(11112, s.Port);
        Assert.Equal(QueuePolicy.EngineAffinity, s.QueuePolicy);
        Assert.Equal(4, s.MaxSkipCount);
        Assert.Equal(MemoryEvictionPolicy.ParkToRam, s.EvictionPolicy);
        Assert.Equal(AppThemeMode.Dark, s.Theme);
        Assert.Equal([9999], s.IgnorePorts);
        Assert.Equal(["https://chat.example"], s.AllowedOrigins);
        var engine = Assert.Single(s.ManualEngines);
        Assert.Equal("strata-preset-qwen4", engine.Id);
        Assert.Equal("serve qwen4", engine.StartArguments);
        var pin = Assert.Single(s.PinnedListeners);
        Assert.Equal(18082, pin.TargetPort);
    }

    [Fact]
    public void Migration_IsIdempotent()
    {
        File.WriteAllText(_paths.LegacySettingsFile, LegacyJson);
        var store = new ConfigFileStore(_paths);
        Assert.True(store.MigrateLegacyIfNeeded());
        var before = File.ReadAllText(_paths.ConfigFile);

        Assert.False(store.MigrateLegacyIfNeeded());
        Assert.False(new ConfigFileStore(_paths).MigrateLegacyIfNeeded());
        Assert.Equal(before, File.ReadAllText(_paths.ConfigFile));
    }

    [Fact]
    public void Migration_SkippedWhenConfigExists()
    {
        var store = new ConfigFileStore(_paths);
        store.Save(new AppSettings { Port = 22222 });
        File.WriteAllText(_paths.LegacySettingsFile, LegacyJson);

        Assert.False(store.MigrateLegacyIfNeeded());
        Assert.True(File.Exists(_paths.LegacySettingsFile));
        Assert.Equal(22222, store.Load().Settings.Port);
    }

    [Fact]
    public void Migration_NothingToDo_WhenNoLegacyFile()
    {
        Assert.False(new ConfigFileStore(_paths).MigrateLegacyIfNeeded());
        Assert.False(File.Exists(_paths.ConfigFile));
    }

    [Fact]
    public void Load_WithoutFiles_GivesDefaults()
    {
        var result = new ConfigFileStore(_paths).Load();
        Assert.Empty(result.Errors);
        Assert.Equal(11111, result.Settings.Port);
    }

    [Fact]
    public void InvalidConfig_KeepsLastGood_AndReportsError()
    {
        var store = new ConfigFileStore(_paths);
        store.Save(new AppSettings { Port = 23456, MaxSkipCount = 7 });
        var good = store.Load().Settings;

        File.WriteAllText(_paths.ConfigFile, "{ this is not json");
        var result = store.Load(good);

        Assert.Equal(23456, result.Settings.Port);
        Assert.Equal(7, result.Settings.MaxSkipCount);
        var err = Assert.Single(result.Errors);
        Assert.Equal(_paths.ConfigFile, err.File);
        Assert.Equal("{ this is not json", File.ReadAllText(_paths.ConfigFile)); // never rewritten on load
    }

    [Fact]
    public void SchemaViolation_IsAnError()
    {
        var store = new ConfigFileStore(_paths);
        store.Save(new AppSettings());
        File.WriteAllText(_paths.ConfigFile, """{ "gateway": { "port": 70000 } }""");
        var result = store.Load(new AppSettings { Port = 11111 });
        Assert.Contains(result.Errors, e => e.Message.Contains("gateway.port"));
        Assert.Equal(11111, result.Settings.Port);
    }

    [Fact]
    public void InvalidEngineFile_OnlyThatEngineFallsBack()
    {
        var store = new ConfigFileStore(_paths);
        var s = new AppSettings
        {
            ManualEngines =
            [
                new ManualEngineConfig { Id = "a", Name = "A", Port = 9001 },
                new ManualEngineConfig { Id = "b", Name = "B", Port = 9002 }
            ]
        };
        store.Save(s);
        var good = store.Load().Settings;

        File.WriteAllText(_paths.EngineFile("b"), """{ "name": "B2", "port": "oops" }""");
        var edited = JsonNode.Parse(File.ReadAllText(_paths.EngineFile("a")))!;
        edited["name"] = "A2";
        File.WriteAllText(_paths.EngineFile("a"), edited.ToJsonString());

        var result = store.Load(good);
        Assert.Single(result.Errors);
        Assert.Equal("A2", result.Settings.ManualEngines.Single(e => e.Id == "a").Name);
        Assert.Equal("B", result.Settings.ManualEngines.Single(e => e.Id == "b").Name);
    }

    [Fact]
    public void Save_IsAtomic_NoTempLeft()
    {
        var store = new ConfigFileStore(_paths);
        store.Save(ConfigMapperTests.NonDefaultSettings());
        var leftovers = Directory.GetFiles(_dir, "*.tmp", SearchOption.AllDirectories);
        Assert.Empty(leftovers);
        Assert.Equal(12345, store.Load().Settings.Port);
    }

    [Fact]
    public void Save_RemovesDeletedEngineFile()
    {
        var store = new ConfigFileStore(_paths);
        var s = ConfigMapperTests.NonDefaultSettings();
        store.Save(s);
        Assert.True(File.Exists(_paths.EngineFile("alpha")));

        s.ManualEngines.RemoveAll(e => e.Id == "alpha");
        store.Save(s);
        Assert.False(File.Exists(_paths.EngineFile("alpha")));
        Assert.True(File.Exists(_paths.EngineFile("llama")));
    }

    [Fact]
    public void Save_OnlyRewritesChangedFiles()
    {
        var store = new ConfigFileStore(_paths);
        var s = ConfigMapperTests.NonDefaultSettings();
        store.Save(s);
        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(_paths.PinsFile, stamp);

        s.Port = 12346;
        store.Save(s);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(_paths.PinsFile));
        Assert.Equal(12346, store.Load().Settings.Port);
    }

    [Fact]
    public void Save_WritesSchemaFiles_AndSchemaRef()
    {
        var store = new ConfigFileStore(_paths);
        store.Save(ConfigMapperTests.NonDefaultSettings());

        Assert.True(File.Exists(Path.Combine(_paths.SchemaDirectory, "config.schema.json")));
        Assert.True(File.Exists(Path.Combine(_paths.SchemaDirectory, "engine.schema.json")));
        Assert.True(File.Exists(Path.Combine(_paths.SchemaDirectory, "pins.schema.json")));

        var cfg = JsonNode.Parse(File.ReadAllText(_paths.ConfigFile))!;
        Assert.Equal("./schema/config.schema.json", cfg["$schema"]!.GetValue<string>());
        var eng = JsonNode.Parse(File.ReadAllText(_paths.EngineFile("llama")))!;
        Assert.Equal("../schema/engine.schema.json", eng["$schema"]!.GetValue<string>());
    }

    [Fact]
    public void EngineIds_AreFileNameSafe()
    {
        Assert.Throws<ArgumentException>(() => _paths.EngineFile(@"..\evil"));
        Assert.Throws<ArgumentException>(() => _paths.EngineFile("a/b"));
        Assert.EndsWith(@"engines\ok-id_1.json", _paths.EngineFile("ok-id_1"));
    }

    [Fact]
    public void Normalization_AppliedOnLoad()
    {
        var store = new ConfigFileStore(_paths);
        store.Save(new AppSettings());
        var pins = """{ "pins": [ { "name": "x", "port": 11111, "target_host": "127.0.0.1", "target_port": 1 } ] }""";
        File.WriteAllText(_paths.PinsFile, pins);
        // A pin on the gateway's own port is dropped, as AppSettings normalization always did.
        Assert.Empty(store.Load().Settings.PinnedListeners);
    }
}
