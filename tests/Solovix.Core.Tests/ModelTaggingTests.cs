using Solovix.Core.Engines;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class ModelTaggingTests
{
    [Fact]
    public void FormatAndParseRoundTrip()
    {
        var tagged = ModelTagging.FormatModelId("gpt-oss:20b", "ollama");
        Assert.Equal("gpt-oss:20b (ollama)", tagged);
        Assert.Equal(("gpt-oss:20b", "ollama"), ModelTagging.ParseModelId(tagged));
    }

    [Fact]
    public void NonEngineParenthesesArePreserved()
    {
        Assert.Equal(("my-model (v2)", null), ModelTagging.ParseModelId("my-model (v2)"));
    }

    [Fact]
    public void UntaggedPassthroughWorks()
    {
        Assert.Equal("qwen4", ModelTagging.FormatModelId("qwen4", "strata", tagged: false));
        Assert.Equal(("qwen4", null), ModelTagging.ParseModelId("qwen4"));
    }

    [Fact]
    public void NormalizeOllamaAppendsLatestWhenMissingTag()
    {
        Assert.Equal("llama3:latest", ModelTagging.NormalizeOllamaModel("llama3"));
        Assert.Equal("gpt-oss:20b", ModelTagging.NormalizeOllamaModel("gpt-oss:20b"));
    }

    [Fact]
    public void EstimateSizeFromNameParsesBillions()
    {
        var est = ModelTagging.EstimateModelSizeFromNameBytes("gemma4:12b");
        Assert.NotNull(est);
        Assert.InRange(est!.Value, 6_000_000_000L, 9_000_000_000L);
    }
}
