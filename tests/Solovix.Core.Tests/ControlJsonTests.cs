using System.Text.Json;
using Solovix.Core.Control;
using Xunit;

namespace Solovix.Core.Tests;

/// <summary>The control JSON has no reflection fallback: every payload type must be in the source-generated context.</summary>
public sealed class ControlJsonTests
{
    public static TheoryData<object?> Payloads() => new()
    {
        null,
        new List<string> { "gemma4:12b" },
        new GamingState(true),
    };

    [Theory]
    [MemberData(nameof(Payloads))]
    public void OkResult_Data_RoundTrips(object? data)
    {
        var json = CoreJson.Serialize(new OkResult(true, "done", data), ControlJson.Options);

        // The client reads Data back as a JsonElement and must be able to write it out again (CLI --json).
        var read = CoreJson.Deserialize<OkResult>(json, ControlJson.Options)!;
        Assert.Equal(json, CoreJson.Serialize(read, ControlJson.Options));
    }

    [Fact]
    public void GamingState_UsesSnakeCase()
        => Assert.Equal("{\"ok\":true,\"message\":null,\"data\":{\"gaming_mode\":true}}",
            CoreJson.Serialize(new OkResult(true, null, new GamingState(true)), ControlJson.Options));
}
