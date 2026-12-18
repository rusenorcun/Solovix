using Solovix.Core.Logging;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class LogStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "solovix_logs_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void SeparateFilesCreatedAndReloadedFromDisk()
    {
        var store1 = new LogStore(_tempDir);
        store1.LogRequest(new RequestLogEntry(
            DateTimeOffset.UtcNow, 1, "127.0.0.1", "Cursor", "POST", "/v1/chat/completions",
            "gpt-oss:20b (ollama)", "gpt-oss:20b", "ollama", "[1 msg] hello",
            QueuePolicy.LoadedModelPriority, true, 12, 240, 200, "success"));
        store1.LogLifecycle(new LifecycleLogEntry(
            DateTimeOffset.UtcNow, "model", "model_loaded", "ollama", "gpt-oss:20b", "VRAM", 12000, 48000, "Loaded"));

        var reqFiles = Directory.GetFiles(_tempDir, "requests-*.jsonl");
        var lifeFiles = Directory.GetFiles(_tempDir, "lifecycle-*.jsonl");
        Assert.Single(reqFiles);
        Assert.Single(lifeFiles);

        var store2 = new LogStore(_tempDir);
        Assert.Single(store2.GetRecentRequests());
        Assert.Single(store2.GetRecentLifecycle());
        Assert.Contains("gpt-oss:20b", store2.ExportRequestsCsv());
        Assert.Contains("model_loaded", store2.ExportLifecycleCsv());
    }

    [Fact]
    public void LogFilesHaveNoByteOrderMark()
    {
        var store = new LogStore(_tempDir);
        store.LogLifecycle(new LifecycleLogEntry(DateTimeOffset.UtcNow, "system", "test", null, null, null, null, null, "x"));

        var file = Directory.GetFiles(_tempDir, "lifecycle-*.jsonl").Single();
        var bytes = File.ReadAllBytes(file);
        Assert.Equal((byte)'{', bytes[0]);
    }

    [Fact]
    public void OldLogFilesArePrunedByRetention()
    {
        Directory.CreateDirectory(_tempDir);
        var old = Path.Combine(_tempDir, $"requests-{DateTime.Now.AddDays(-40):yyyy-MM-dd}.jsonl");
        var recent = Path.Combine(_tempDir, $"lifecycle-{DateTime.Now.AddDays(-3):yyyy-MM-dd}.jsonl");
        var unrelated = Path.Combine(_tempDir, "notes.txt");
        File.WriteAllText(old, "");
        File.WriteAllText(recent, "");
        File.WriteAllText(unrelated, "");

        _ = new LogStore(_tempDir, retentionDays: 30);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(unrelated));
    }
}
