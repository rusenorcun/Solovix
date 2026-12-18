using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Solovix.Core.Engines;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class OllamaLoadedSizeTests : IAsyncDisposable
{
    private WebApplication? _ollama;

    private async Task<int> StartOllamaAsync(object psModels)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        _ollama = builder.Build();
        _ollama.MapGet("/api/ps", () => Results.Json(new { models = psModels }));
        await _ollama.StartAsync();
        return new Uri(_ollama.Urls.First()).Port;
    }

    public async ValueTask DisposeAsync()
    {
        if (_ollama is not null) { await _ollama.StopAsync(); await _ollama.DisposeAsync(); }
    }

    private static BackendInfo Backend(int port, long diskBytes) =>
        new("ollama", "127.0.0.1", port, false, null, true, [new ModelDescriptor("gemma4:12b", "library", diskBytes)]);

    [Fact]
    public async Task LoadedSizeSmallerThanTheFileOnDisk_UsesTheFileSize()
    {
        // Ollama 0.40 reports gemma4:12b (7.5 GB on disk) as 1.5 GB loaded.
        const long disk = 7_470_000_000, reported = 1_650_000_000;
        var port = await StartOllamaAsync(new[] { new { name = "gemma4:12b", size = reported, size_vram = reported } });

        var loaded = await new EngineAdapter().ProbeLoadedModelsAsync(Backend(port, disk), TimeSpan.FromSeconds(5));

        var m = Assert.Single(loaded);
        Assert.Equal(ModelResidency.Vram, m.Residency);
        Assert.Equal(disk, m.SizeBytes);
        Assert.Equal(disk, m.VramBytes);
    }

    [Fact]
    public async Task ParkedInRam_StaysParked()
    {
        const long disk = 7_470_000_000, reported = 1_650_000_000;
        var port = await StartOllamaAsync(new[] { new { name = "gemma4:12b", size = reported, size_vram = 0L } });

        var loaded = await new EngineAdapter().ProbeLoadedModelsAsync(Backend(port, disk), TimeSpan.FromSeconds(5));

        var m = Assert.Single(loaded);
        Assert.Equal(ModelResidency.RamParked, m.Residency);
        Assert.Equal(disk, m.SizeBytes);
        Assert.Equal(0, m.VramBytes);
    }

    [Fact]
    public async Task LoadedSizeLargerThanTheFile_IsKept()
    {
        // The usual case: weights plus the KV cache are bigger than the file.
        const long disk = 7_470_000_000, reported = 9_800_000_000;
        var port = await StartOllamaAsync(new[] { new { name = "gemma4:12b", size = reported, size_vram = reported } });

        var loaded = await new EngineAdapter().ProbeLoadedModelsAsync(Backend(port, disk), TimeSpan.FromSeconds(5));

        var m = Assert.Single(loaded);
        Assert.Equal(reported, m.SizeBytes);
        Assert.Equal(reported, m.VramBytes);
    }
}
