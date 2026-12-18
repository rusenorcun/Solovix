using System.Text.Json.Nodes;
using Solovix.Core.Config;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class ConfigOpsTests
{
    [Theory]
    [InlineData("fifo", QueuePolicy.StrictFifo)]
    [InlineData("strict_fifo", QueuePolicy.StrictFifo)]
    [InlineData("loaded", QueuePolicy.LoadedModelPriority)]
    [InlineData("loaded-priority", QueuePolicy.LoadedModelPriority)]
    [InlineData("affinity", QueuePolicy.EngineAffinity)]
    [InlineData("smallest", QueuePolicy.SmallestModelFirst)]
    [InlineData("SmallestModelFirst", QueuePolicy.SmallestModelFirst)]
    public void Set_QueuePolicy_AcceptsAliases(string value, QueuePolicy expected)
    {
        var s = new AppSettings();
        ConfigKeys.Set(s, "queue.policy", value);
        Assert.Equal(expected, s.QueuePolicy);
    }

    [Theory]
    [InlineData("unload", MemoryEvictionPolicy.FullUnload)]
    [InlineData("park", MemoryEvictionPolicy.ParkToRam)]
    [InlineData("park_to_ram", MemoryEvictionPolicy.ParkToRam)]
    public void Set_Eviction_AcceptsAliases(string value, MemoryEvictionPolicy expected)
    {
        var s = new AppSettings();
        ConfigKeys.Set(s, "memory.eviction", value);
        Assert.Equal(expected, s.EvictionPolicy);
    }

    [Fact]
    public void Set_UnknownKey_NotFound()
    {
        var ex = Assert.Throws<ConfigOpException>(() => ConfigKeys.Set(new AppSettings(), "gateway.prot", "1"));
        Assert.Equal(ConfigOpException.NotFound, ex.Code);
    }

    [Theory]
    [InlineData("gateway.port", "abc")]
    [InlineData("gateway.port", "70000")]
    [InlineData("queue.policy", "random")]
    [InlineData("memory.safe_parking", "maybe")]
    [InlineData("ui.language", "de")]
    [InlineData("gateway.ignore_ports", "1,x")]
    public void Set_BadValue_Invalid(string key, string value)
    {
        var ex = Assert.Throws<ConfigOpException>(() => ConfigKeys.Set(new AppSettings(), key, value));
        Assert.Equal(ConfigOpException.InvalidValue, ex.Code);
    }

    [Fact]
    public void Set_Bool_AcceptsOnOff()
    {
        var s = new AppSettings();
        ConfigKeys.Set(s, "memory.safe_parking", "off");
        Assert.False(s.SafeParkingEnabled);
        ConfigKeys.Set(s, "memory.safe_parking", "on");
        Assert.True(s.SafeParkingEnabled);
    }

    [Fact]
    public void Set_List_AcceptsCommaAndJson()
    {
        var s = new AppSettings();
        ConfigKeys.Set(s, "gateway.ignore_ports", "1234, 5678");
        Assert.Equal([1234, 5678], s.IgnorePorts);
        ConfigKeys.Set(s, "gateway.allowed_origins", "[\"https://a.example\",\"https://b.example\"]");
        Assert.Equal(["https://a.example", "https://b.example"], s.AllowedOrigins);
        ConfigKeys.Set(s, "gateway.ignore_ports", "");
        Assert.Empty(s.IgnorePorts);
    }

    [Fact]
    public void Get_EveryKey_RoundTrips()
    {
        var source = ConfigMapperTests.NonDefaultSettings();
        foreach (var key in ConfigKeys.All)
        {
            var value = ConfigKeys.Get(source, key.Name);
            var target = new AppSettings();
            ConfigKeys.Set(target, key.Name, value is JsonValue v && v.TryGetValue<string>(out var str) ? str : value!.ToJsonString());
            Assert.Equal(value!.ToJsonString(), ConfigKeys.Get(target, key.Name)!.ToJsonString());
        }
    }

    [Fact]
    public void Keys_CoverEveryConfigDocumentField()
    {
        var doc = JsonNode.Parse(ConfigFileStore.Serialize(new ConfigDocument()))!.AsObject();
        var fileKeys = doc.Where(kv => kv.Key != "$schema")
            .SelectMany(kv => kv.Value!.AsObject().Select(f => $"{kv.Key}.{f.Key}"))
            .OrderBy(k => k)
            .ToList();
        Assert.Equal(fileKeys, ConfigKeys.All.Select(k => k.Name).OrderBy(k => k).ToList());
    }

    [Fact]
    public void PinAdd_ParsesHostPort_AndUpserts()
    {
        var s = new AppSettings();
        ConfigOps.Apply(s, ConfigOp.PinAdd(8082, "127.0.0.1:18082", "Strata"));
        ConfigOps.Apply(s, ConfigOp.PinAdd(8082, "18083", null));
        var pin = Assert.Single(s.PinnedListeners);
        Assert.Equal(18083, pin.TargetPort);
        Assert.Equal("127.0.0.1", pin.TargetHost);
        Assert.Equal("Strata", pin.Name);
    }

    [Fact]
    public void PinAdd_BadTarget_Invalid()
    {
        var ex = Assert.Throws<ConfigOpException>(() => ConfigOps.Apply(new AppSettings(), ConfigOp.PinAdd(8082, "host:notaport", null)));
        Assert.Equal(ConfigOpException.InvalidValue, ex.Code);
    }

    [Fact]
    public void PinRemove_Unknown_NotFound()
    {
        var ex = Assert.Throws<ConfigOpException>(() => ConfigOps.Apply(new AppSettings(), new ConfigOp(ConfigOp.Ops.PinRemove, Port: 1)));
        Assert.Equal(ConfigOpException.NotFound, ex.Code);
    }

    [Fact]
    public void Engine_Upsert_Disable_Remove()
    {
        var s = new AppSettings();
        ConfigOps.Apply(s, new ConfigOp(ConfigOp.Ops.EngineUpsert, Id: "llama", Engine: new EngineDocument { Name = "Llama", Type = "llamacpp", Port = 8080 }));
        Assert.Equal("llamacpp", s.ManualEngines.Single().EngineType);

        ConfigOps.Apply(s, new ConfigOp(ConfigOp.Ops.EngineDisable, Id: "llama"));
        Assert.False(s.ManualEngines.Single().Enabled);

        ConfigOps.Apply(s, new ConfigOp(ConfigOp.Ops.EngineRemove, Id: "llama"));
        Assert.Empty(s.ManualEngines);
    }

    [Fact]
    public void EngineRemove_Unknown_NotFound()
    {
        var ex = Assert.Throws<ConfigOpException>(() => ConfigOps.Apply(new AppSettings(), new ConfigOp(ConfigOp.Ops.EngineRemove, Id: "nope")));
        Assert.Equal(ConfigOpException.NotFound, ex.Code);
    }

    [Fact]
    public void EngineUpsert_BadId_Invalid()
    {
        var ex = Assert.Throws<ConfigOpException>(() => ConfigOps.Apply(new AppSettings(), new ConfigOp(ConfigOp.Ops.EngineUpsert, Id: "../x", Engine: new EngineDocument())));
        Assert.Equal(ConfigOpException.InvalidValue, ex.Code);
    }

    [Fact]
    public void Origin_AddRemove_ValidatesAndNormalizes()
    {
        var s = new AppSettings();
        ConfigOps.Apply(s, new ConfigOp(ConfigOp.Ops.OriginAdd, Value: "https://chat.example/"));
        ConfigOps.Apply(s, new ConfigOp(ConfigOp.Ops.OriginAdd, Value: "https://chat.example"));
        Assert.Equal(["https://chat.example"], s.AllowedOrigins);
        Assert.Throws<ConfigOpException>(() => ConfigOps.Apply(s, new ConfigOp(ConfigOp.Ops.OriginAdd, Value: "not a url")));
        ConfigOps.Apply(s, new ConfigOp(ConfigOp.Ops.OriginRemove, Value: "https://chat.example"));
        Assert.Empty(s.AllowedOrigins);
    }

    [Fact]
    public void IgnorePort_AddRemove()
    {
        var s = new AppSettings();
        ConfigOps.Apply(s, new ConfigOp(ConfigOp.Ops.IgnorePortAdd, Port: 11434));
        ConfigOps.Apply(s, new ConfigOp(ConfigOp.Ops.IgnorePortAdd, Port: 11434));
        Assert.Equal([11434], s.IgnorePorts);
        ConfigOps.Apply(s, new ConfigOp(ConfigOp.Ops.IgnorePortRemove, Port: 11434));
        Assert.Empty(s.IgnorePorts);
    }

    [Fact]
    public void Reset_RestoresAllDefaults()
    {
        var s = ConfigMapperTests.NonDefaultSettings();
        ConfigOps.Apply(s, new ConfigOp(ConfigOp.Ops.Reset));
        Assert.Equal(ConfigFileStore.Serialize(ConfigMapper.ToDocuments(new AppSettings()).Config),
                     ConfigFileStore.Serialize(ConfigMapper.ToDocuments(s).Config));
        Assert.Empty(s.ManualEngines);
        Assert.Empty(s.PinnedListeners);
    }

    [Fact]
    public void Diff_ThenApply_EqualsTarget()
    {
        var before = new AppSettings
        {
            ManualEngines = [new ManualEngineConfig { Id = "gone", Name = "Gone" }, new ManualEngineConfig { Id = "llama", Name = "Old" }],
            PinnedListeners = [new PinnedListenerConfig { Port = 9001, TargetPort = 1 }]
        };
        var after = ConfigMapperTests.NonDefaultSettings();

        var ops = ConfigOps.Diff(before, after);
        var applied = before.Clone();
        foreach (var op in ops) ConfigOps.Apply(applied, op);
        AppSettingsNormalizer.Normalize(applied);
        AppSettingsNormalizer.Normalize(after);

        var a = ConfigMapper.ToDocuments(applied);
        var b = ConfigMapper.ToDocuments(after);
        Assert.Equal(ConfigFileStore.Serialize(b.Config), ConfigFileStore.Serialize(a.Config));
        Assert.Equal(ConfigFileStore.Serialize(b.Pins), ConfigFileStore.Serialize(a.Pins));
        Assert.Equal(b.Engines.Select(e => e.Id + ConfigFileStore.Serialize(e.Doc)), a.Engines.Select(e => e.Id + ConfigFileStore.Serialize(e.Doc)));
        Assert.Empty(ConfigOps.Diff(after, applied));
    }
}
