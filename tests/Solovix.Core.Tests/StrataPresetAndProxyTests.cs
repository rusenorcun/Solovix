using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Solovix.Core.Engines;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class StrataPresetAndProxyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "solovix_strata_" + Guid.NewGuid().ToString("N"));

    public StrataPresetAndProxyTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "launch"));
        Directory.CreateDirectory(Path.Combine(_root, "terminal", "current", "bin"));
        File.WriteAllText(Path.Combine(_root, "terminal", "current", "bin", "strata.cmd"), "@echo off");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void WritePreset(string name, int port, string model, DateTime? writeUtc = null)
    {
        var path = Path.Combine(_root, "launch", name + ".json");
        File.WriteAllText(path, $$"""{ "model_name": "{{model}}", "port": {{port}}, "args": [] }""");
        if (writeUtc is not null) File.SetLastWriteTimeUtc(path, writeUtc.Value);
    }

    [Fact]
    public void Discover_SkipsSideFiles_AndKeepsNewestPresetPerPort()
    {
        WritePreset("qwen4", 18082, "qwen4-35b", DateTime.UtcNow);
        WritePreset("old-128k", 18082, "qwen4-35b-old", DateTime.UtcNow.AddDays(-1));
        WritePreset("qwen4-sansursuz", 18083, "qwen4-abl");
        File.WriteAllText(Path.Combine(_root, "launch", "qwen4.choices.json"), """{ "port": 9999, "model_name": "x" }""");

        var presets = StrataPresetLocator.Discover(_root);

        Assert.Equal(2, presets.Count);
        Assert.Equal(("qwen4", 18082), (presets[0].Preset, presets[0].Port));
        Assert.Equal(("qwen4-sansursuz", 18083), (presets[1].Preset, presets[1].Port));
    }

    [Fact]
    public void Sync_AddsPresetsAsAutoStartStrataEngines()
    {
        WritePreset("qwen4", 18082, "qwen4-35b");
        var settings = new AppSettings();

        var changes = StrataPresetSync.Apply(settings, _root);

        Assert.Single(changes);
        var e = Assert.Single(settings.ManualEngines);
        Assert.Equal("strata", e.EngineType);
        Assert.Equal(18082, e.Port);
        Assert.Equal(["qwen4-35b"], e.ManualModels);
        Assert.True(e.AutoStartEnabled);
        Assert.False(e.RestoreAfterRequest);
        Assert.Equal("cmd.exe", e.StartCommand);
        Assert.Contains("launch --preset qwen4 --port 18082 --no-tui --yes", e.StartArguments);

        // Second run is a no-op.
        Assert.Empty(StrataPresetSync.Apply(settings, _root));
    }

    [Fact]
    public void Sync_FixesPortWhenStrataMovedPreset_AndKeepsUserChoices()
    {
        WritePreset("qwen4", 18082, "qwen4-35b");
        var settings = new AppSettings();
        StrataPresetSync.Apply(settings, _root);
        settings.ManualEngines[0].Enabled = false;
        settings.ManualEngines[0].EstimatedModelSizeMb = 20000;

        WritePreset("qwen4", 18090, "qwen4-35b");
        var changes = StrataPresetSync.Apply(settings, _root);

        var e = Assert.Single(settings.ManualEngines);
        Assert.Equal(18090, e.Port);
        Assert.Contains("--port 18090", e.StartArguments);
        Assert.False(e.Enabled);
        Assert.Equal(20000, e.EstimatedModelSizeMb);
        Assert.Contains(changes, c => c.Contains("moved from port 18082 to 18090"));
    }

    [Fact]
    public void Sync_DoesNotDuplicateUserStrataEngineOnSamePort()
    {
        WritePreset("qwen4", 18082, "qwen4-35b");
        var settings = new AppSettings();
        settings.ManualEngines.Add(new ManualEngineConfig { Name = "mine", EngineType = "strata", Port = 18082 });

        Assert.Empty(StrataPresetSync.Apply(settings, _root));
        Assert.Single(settings.ManualEngines);
    }

    [Fact]
    public async Task Discovery_SkipsLegacyVramProxyMirrorPort()
    {
        var realPort = FreePort();
        var mirrorPort = FreePort();
        const string health = """{"status":"ok","model":"qwen4-35b","loaded":false,"service":"strata"}""";
        const string models = """{"object":"list","data":[{"id":"qwen4-35b","owned_by":"strata"}]}""";

        await using var real = await StartServer(realPort, path => path switch
        {
            "/health" => health,
            "/v1/models" => models,
            _ => null
        });
        await using var mirror = await StartServer(mirrorPort, path => path switch
        {
            "/health" => health,
            "/v1/models" => models,
            "/_vram/status" => """{"status":"ok","listen":{"unified":"0.0.0.0:11111"}}""",
            _ => null
        });

        var found = await new PortDiscovery().DiscoverAsync(explicitPorts: [realPort, mirrorPort], probeTimeout: TimeSpan.FromSeconds(1));

        var b = Assert.Single(found);
        Assert.Equal(realPort, b.Port);
        Assert.Equal("strata", b.Engine);
    }

    [Fact]
    public async Task PortOwnerLookup_FindsOwnListener()
    {
        var port = FreePort();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            var owner = PortOwnerLookup.FindListener(port);
            Assert.NotNull(owner);
            Assert.Equal(Environment.ProcessId, owner!.ProcessId);
        }
        finally
        {
            listener.Stop();
        }
        await Task.CompletedTask;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task<WebApplication> StartServer(int port, Func<string, string?> respond)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        app.Run(async ctx =>
        {
            var body = respond(ctx.Request.Path.Value ?? "/");
            if (body is null) { ctx.Response.StatusCode = 404; return; }
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(body);
        });
        await app.StartAsync();
        return app;
    }
}
