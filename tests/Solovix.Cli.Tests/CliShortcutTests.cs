using System.Text.Json.Nodes;
using Solovix.Cli;
using Solovix.Cli.Commands;
using Solovix.Cli.Tui;
using Solovix.Core.Control;
using Solovix.Core.Tests;
using Xunit;

namespace Solovix.Cli.Tests;

/// <summary>list / ls, ps / loaded, load, unload, park and short model names, against an in-process daemon.</summary>
public sealed class CliShortcutTests : IAsyncDisposable
{
    private readonly CliHarness _h = new();
    private TestEngines.MockOllama _ollama = null!;

    public ValueTask DisposeAsync() => _h.DisposeAsync();

    private async Task StartAsync()
    {
        _ollama = await _h.Engines.StartOllamaAsync();
        _ollama.Models.Add("gpt-oss:120b");
        _h.DiscoveryPorts = [_ollama.Port];
        Assert.Equal(0, (await _h.RunAsync("start")).ExitCode);
        // A manual Strata engine that is not running: a second provider, offline.
        Assert.Equal(0, (await _h.RunAsync("engine", "add", "strata-test", "--type", "strata", "--port", TestEngines.FreePort().ToString(), "--name", "Strata test", "--models", "qwen4-a")).ExitCode);
    }

    [Fact]
    public async Task List_GroupsByProvider_AndFiltersWithP()
    {
        await StartAsync();

        var list = await _h.RunAsync("list", "--json");
        Assert.Equal(0, list.ExitCode);
        var rows = list.Json.AsArray();
        Assert.Equal(["ollama", "strata"], rows.Select(r => r!["provider"]!.GetValue<string>()));
        Assert.Equal(1, rows[0]!["engines"]!.GetValue<int>());
        Assert.Equal(3, rows[0]!["models"]!.GetValue<int>());
        Assert.Equal("online", rows[0]!["state"]!.GetValue<string>());
        Assert.Equal("offline", rows[1]!["state"]!.GetValue<string>());

        Assert.Equal(list.Out, (await _h.RunAsync("ls", "--json")).Out);

        // -p: case-insensitive prefix; also on models list.
        foreach (var args in new[] { new[] { "list", "-p", "OLL", "--json" }, ["models", "list", "--provider", "oll", "--json"] })
        {
            var models = await _h.RunAsync(args);
            Assert.Equal(0, models.ExitCode);
            var ids = models.Json.AsArray().Select(m => m!["id"]!.GetValue<string>()).ToList();
            Assert.Equal(3, ids.Count);
            Assert.All(ids, id => Assert.EndsWith("(ollama)", id));
        }

        var none = await _h.RunAsync("list", "-p", "vllm", "--json");
        Assert.Equal(4, none.ExitCode);
        Assert.Equal("not_found", none.Json["error"]!["code"]!.GetValue<string>());

        var human = await _h.RunAsync("list");
        Assert.Contains("ollama", human.Out);
        Assert.Contains("PROVIDER", human.Out);
    }

    [Fact]
    public async Task Load_Ps_Park_Unload_WithShortNames()
    {
        await StartAsync();

        var load = await _h.RunAsync("load", "gemma", "--json");
        Assert.Equal(0, load.ExitCode);
        Assert.Contains("gemma4:12b", _ollama.LoadCalls);

        var ps = await _h.RunAsync("ps", "--json");
        Assert.Equal("gemma4:12b", ps.Json.AsArray().Single()!["model"]!.GetValue<string>());
        Assert.Equal(ps.Out, (await _h.RunAsync("loaded", "--json")).Out);
        Assert.Equal(ps.Out, (await _h.RunAsync("models", "loaded", "--json")).Out);

        // `models` alone lists, like `models list`.
        var bare = await _h.RunAsync("models", "--json");
        Assert.Equal(0, bare.ExitCode);
        Assert.Equal((await _h.RunAsync("models", "list", "--json")).Out, bare.Out);

        // Success messages come from the daemon in English; the Turkish CLI shows them in Turkish.
        Assert.Contains("Yüklendi: gemma4:12b", (await _h.RunInAsync("tr", "load", "gemma")).Out);

        var park = await _h.RunAsync("park", "GEMMA4:12B", "--json");
        Assert.Equal(0, park.ExitCode);
        Assert.Equal("ram_parked", (await _h.RunAsync("ps", "--json")).Json.AsArray().Single()!["residency"]!.GetValue<string>());
        var where = await _h.RunAsync("ps");
        Assert.Contains("WHERE", where.Out);
        Assert.Contains("RAM", where.Out.Split('\n').Single(l => l.Contains("gemma4:12b")));

        // load takes a parked model back to VRAM.
        Assert.Equal(0, (await _h.RunAsync("load", "gemma4", "--json")).ExitCode);
        Assert.Equal("vram", (await _h.RunAsync("ps", "--json")).Json.AsArray().Single()!["residency"]!.GetValue<string>());
        Assert.DoesNotContain("gemma4:12b", _ollama.OnCpu);

        var unload = await _h.RunAsync("unload", "gemma4", "--json");
        Assert.Equal(0, unload.ExitCode);
        Assert.Contains("gemma4:12b", _ollama.UnloadCalls);
        Assert.Empty((await _h.RunAsync("ps", "--json")).Json.AsArray());
    }

    [Fact]
    public async Task AmbiguousName_DoesNothing_Exit2_ListsCandidates()
    {
        await StartAsync();

        foreach (var args in new[] { new[] { "load", "gpt", "--json" }, ["models", "load", "gpt-oss", "--json"] })
        {
            var r = await _h.RunAsync(args);
            Assert.Equal(2, r.ExitCode);
            var error = r.Json["error"]!;
            Assert.Equal("ambiguous_model", error["code"]!.GetValue<string>());
            var candidates = error["candidates"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
            Assert.Equal(["gpt-oss:20b (ollama)", "gpt-oss:120b (ollama)"], candidates);
        }
        Assert.Empty(_ollama.LoadCalls);

        var text = await _h.RunAsync("load", "gpt");
        Assert.Equal(2, text.ExitCode);
        Assert.Contains("gpt-oss:120b (ollama)", text.Err);
    }

    [Fact]
    public async Task UnknownName_KeepsNotFound()
    {
        await StartAsync();
        var r = await _h.RunAsync("load", "llama3", "--json");
        Assert.Equal(4, r.ExitCode);
        Assert.Equal("not_found", r.Json["error"]!["code"]!.GetValue<string>());
        Assert.Equal(4, (await _h.RunAsync("models", "park", "llama3", "--json")).ExitCode);
    }

    [Fact]
    public async Task Tui_CommandLine_RunsShortcuts_AndCompletesProviders()
    {
        await StartAsync();
        var ctx = _h.CreateContext(new StringWriter(), new StringWriter());
        ctx.Lang = "en";
        using var tui = new TuiController(ctx);
        await tui.RefreshAsync(CancellationToken.None);
        Assert.Contains("ollama", tui.State.Providers);

        await tui.SubmitAsync("/list -p ollama", CancellationToken.None);
        Assert.Contains(tui.Log, l => l.Contains("gpt-oss:120b (ollama)"));
        Assert.DoesNotContain(tui.Log, l => l.StartsWith("(exit"));

        Assert.Equal("/list -p ollama ", TuiCompletion.Complete(tui.Root, "/list -p ol", tui.State, out _));
        Assert.Equal("/unload \"gemma4:12b (ollama)\" ", TuiCompletion.Complete(tui.Root, "/unload gem", tui.State, out _));
    }

    [Fact]
    public void Group_CountsEnginesModelsAndState()
    {
        var engines = new List<EngineDto>
        {
            new("a", "a", "ollama", "h", 1, false, true, true, false, false, ["m1", "m2"]),
            new("b", "b", "LM-Studio", "h", 2, true, true, false, false, false, ["m3"]),
            new("c", "c", "lmstudio", "h", 3, false, true, true, false, false, []),
            new("d", "d", "", "h", 4, false, true, false, false, false, ["m4"])
        };
        var rows = ModelCommands.Group(engines);
        Assert.Equal(["ollama", "lmstudio", "openai"], rows.Select(r => r.Provider));
        Assert.Equal(("partial", 2, 1, 1), (rows[1].State, rows[1].Engines, rows[1].EnginesOnline, rows[1].Models));
        Assert.Equal("offline", rows[2].State);
        Assert.Equal("LM Studio", rows[1].Name);
    }

    [Fact]
    public void Table_IgnoresColourCodesWhenAligning()
    {
        Assert.Equal(4, Table.Visible("\u001b[32maçık\u001b[0m"));
        Assert.Equal(3, Table.Visible("abc"));
    }
}
