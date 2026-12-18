using System.Text.Json.Nodes;
using Solovix.Core.Config;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class ConfigHotReloadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "solovix_hot_" + Guid.NewGuid().ToString("N"));

    public ConfigHotReloadTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static void EditConfig(SettingsStore store, Action<JsonNode> edit)
    {
        var node = JsonNode.Parse(File.ReadAllText(store.Paths.ConfigFile))!;
        edit(node);
        File.WriteAllText(store.Paths.ConfigFile, node.ToJsonString());
    }

    [Fact]
    public async Task ExternalEdit_IsPickedUp()
    {
        var store = new SettingsStore(new ConfigPaths(_dir));
        store.Update(new AppSettings());
        store.EnableHotReload(TimeSpan.FromMilliseconds(100));

        var changed = new TaskCompletionSource<AppSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.SettingsChanged += s => { if (s.Port == 15555) changed.TrySetResult(s); };

        EditConfig(store, n => n["gateway"]!["port"] = 15555);

        var got = await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(15555, got.Port);
        Assert.Equal(15555, store.Current.Port);
        Assert.Empty(store.Errors);
    }

    [Fact]
    public async Task ExternalEngineFileAdd_IsPickedUp()
    {
        var store = new SettingsStore(new ConfigPaths(_dir));
        store.Update(new AppSettings());
        store.EnableHotReload(TimeSpan.FromMilliseconds(100));

        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.SettingsChanged += s => { if (s.ManualEngines.Any(e => e.Id == "llama")) changed.TrySetResult(); };

        Directory.CreateDirectory(store.Paths.EnginesDirectory);
        File.WriteAllText(store.Paths.EngineFile("llama"), """{ "name": "Llama", "type": "llamacpp", "port": 8080 }""");

        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(8080, store.Current.ManualEngines.Single().Port);
    }

    [Fact]
    public async Task ExternalInvalidEdit_KeepsLastGood_RaisesConfigInvalid()
    {
        var store = new SettingsStore(new ConfigPaths(_dir));
        store.Update(new AppSettings { Port = 14444 });
        store.EnableHotReload(TimeSpan.FromMilliseconds(100));

        var invalid = new TaskCompletionSource<IReadOnlyList<ConfigFileError>>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.ConfigInvalid += errs => invalid.TrySetResult(errs);

        File.WriteAllText(store.Paths.ConfigFile, "{ broken");

        var errors = await invalid.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(errors, e => e.File == store.Paths.ConfigFile);
        Assert.Equal(14444, store.Current.Port);
        Assert.NotEmpty(store.Errors);

        // Fixing the file clears the error.
        var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.SettingsChanged += s => { if (s.Port == 14445) cleared.TrySetResult(); };
        File.WriteAllText(store.Paths.ConfigFile, """{ "gateway": { "port": 14445 } }""");
        await cleared.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(store.Errors);
    }

    [Fact]
    public async Task OwnWrite_DoesNotRaiseReloadLoop()
    {
        var store = new SettingsStore(new ConfigPaths(_dir));
        store.Update(new AppSettings());
        store.EnableHotReload(TimeSpan.FromMilliseconds(100));

        var count = 0;
        store.SettingsChanged += _ => Interlocked.Increment(ref count);
        store.Patch(s => s.MaxSkipCount = 9);

        await Task.Delay(1200);
        Assert.Equal(1, Volatile.Read(ref count));
    }

    [Fact]
    public void ExistingSettingsJsonPath_StillWorks()
    {
        var legacyPath = Path.Combine(_dir, "settings.json");
        var store = new SettingsStore(legacyPath);
        store.Patch(s => s.Port = 16666);

        Assert.Equal(_dir, store.Paths.DataDirectory);
        Assert.True(File.Exists(Path.Combine(_dir, "config.json")));
        Assert.Equal(16666, new SettingsStore(legacyPath).Current.Port);
    }

    [Fact]
    public void LegacyFile_IsMigrated_ByStoreConstructor()
    {
        File.WriteAllText(Path.Combine(_dir, "settings.json"), """{ "port": 17777, "queuePolicy": "StrictFifo" }""");
        var store = new SettingsStore(new ConfigPaths(_dir));
        Assert.Equal(17777, store.Current.Port);
        Assert.Equal(QueuePolicy.StrictFifo, store.Current.QueuePolicy);
        Assert.True(File.Exists(Path.Combine(_dir, "settings.json.migrated")));
    }
}
