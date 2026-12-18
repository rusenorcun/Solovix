using Solovix.Core.Control;
using Solovix.Core.Engines;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class ShortNameTests
{
    private static readonly ModelName[] Models =
    [
        new("gemma4:12b (ollama)", "gemma4:12b"),
        new("translategemma:12b (ollama)", "translategemma:12b"),
        new("gpt-oss:20b (ollama)", "gpt-oss:20b"),
        new("qwen4-35b-a3b-ud-q4_k_xl (strata)", "qwen4-35b-a3b-ud-q4_k_xl"),
        new("qwen4-35b-a3b-custom-abliterated (strata)", "qwen4-35b-a3b-custom-abliterated")
    ];

    [Fact]
    public void Resolve_ExactMatchWins()
    {
        var r = ModelNameResolver.Resolve("gpt-oss:20b (ollama)", Models);
        Assert.Equal(ModelMatchKind.Exact, r.Kind);
        Assert.Equal("gpt-oss:20b (ollama)", r.Id);
    }

    [Fact]
    public void Resolve_CaseInsensitiveExact_ThenRawId()
    {
        Assert.Equal("gpt-oss:20b (ollama)", ModelNameResolver.Resolve("GPT-OSS:20B (OLLAMA)", Models).Id);
        var raw = ModelNameResolver.Resolve("GEMMA4:12b", Models);
        Assert.Equal(ModelMatchKind.IgnoreCase, raw.Kind);
        Assert.Equal("gemma4:12b (ollama)", raw.Id);
    }

    [Fact]
    public void Resolve_Prefix()
    {
        var r = ModelNameResolver.Resolve("gpt", Models);
        Assert.Equal(ModelMatchKind.Prefix, r.Kind);
        Assert.Equal("gpt-oss:20b (ollama)", r.Id);
    }

    [Fact]
    public void Resolve_Contains()
    {
        var r = ModelNameResolver.Resolve("abliterated", Models);
        Assert.Equal(ModelMatchKind.Contains, r.Kind);
        Assert.Equal("qwen4-35b-a3b-custom-abliterated (strata)", r.Id);
    }

    [Fact]
    public void Resolve_Ambiguous_ListsCandidates_AndPicksNothing()
    {
        var r = ModelNameResolver.Resolve("qwen4", Models);
        Assert.Equal(ModelMatchKind.Ambiguous, r.Kind);
        Assert.Null(r.Id);
        Assert.Equal(2, r.Candidates.Count);

        // "gemma" is a prefix of one id but inside two: the prefix stage decides first.
        Assert.Equal("gemma4:12b (ollama)", ModelNameResolver.Resolve("gemma", Models).Id);
        Assert.Equal(ModelMatchKind.Ambiguous, ModelNameResolver.Resolve("12b", Models).Kind);
    }

    [Fact]
    public void Resolve_NoMatch()
    {
        var r = ModelNameResolver.Resolve("llama3", Models);
        Assert.Equal(ModelMatchKind.None, r.Kind);
        Assert.Null(r.Id);
        Assert.Empty(r.Candidates);
    }

    [Theory]
    [InlineData("ollama", "ollama")]
    [InlineData("LM-Studio", "lmstudio")]
    [InlineData("llama.cpp", "llamacpp")]
    [InlineData("", "openai")]
    [InlineData(null, "openai")]
    [InlineData("vLLM", "vllm")]
    public void ProviderGroups_Key(string? engine, string key) => Assert.Equal(key, ProviderGroups.Key(engine));

    [Fact]
    public void ProviderGroups_OrderAndMatch()
    {
        var keys = new[] { "openai", "strata", "custom", "ollama" }.OrderBy(ProviderGroups.Order).ThenBy(k => k).ToList();
        Assert.Equal(["ollama", "strata", "openai", "custom"], keys);

        var present = new[] { "ollama", "strata", "lmstudio", "llamacpp" };
        Assert.Equal(["ollama"], ProviderGroups.Match("OLL", present));
        Assert.Equal(["lmstudio"], ProviderGroups.Match("LM-Studio", present));
        Assert.Equal(["llamacpp", "lmstudio"], ProviderGroups.Match("l", present).OrderBy(x => x));
        Assert.Empty(ProviderGroups.Match("vllm", present));
        Assert.Equal("Ollama", ProviderGroups.DisplayName("ollama"));
    }
}
