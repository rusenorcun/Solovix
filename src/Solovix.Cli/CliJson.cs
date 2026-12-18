using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Solovix.Cli.Commands;
using Solovix.Core.Control;

namespace Solovix.Cli;

/// <summary>
/// JSON for --json output. Commands build their own results as <see cref="JsonObject"/>; control DTOs
/// go through the source-generated contexts. No reflection, so the CLI can be published as NativeAOT.
/// </summary>
public static class CliJson
{
    public static JsonSerializerOptions Options { get; } = new(ControlJson.Indented)
    {
        TypeInfoResolver = JsonTypeInfoResolver.Combine(ControlJson.Indented.TypeInfoResolver, CliJsonContext.Default)
    };

    public static string Serialize(object? value) => value switch
    {
        null => "null",
        JsonNode node => node.ToJsonString(Options),
        _ => JsonSerializer.Serialize(value, Options.GetTypeInfo(value.GetType()))
    };

    /// <summary>
    /// A value to put in a JsonObject, serialized as its declared type (a collection expression's hidden
    /// runtime type has no metadata). A node that already sits in another tree is copied.
    /// </summary>
    public static JsonNode? Node<T>(T value) => value switch
    {
        null => null,
        JsonNode { Parent: null } node => node,
        JsonNode node => node.DeepClone(),
        _ => JsonSerializer.SerializeToNode(value, Options.GetTypeInfo(typeof(T) == typeof(object) ? value.GetType() : typeof(T)))
    };
}

/// <summary>The CLI's own result types (the control DTOs are in Solovix.Core's context).</summary>
[JsonSerializable(typeof(List<ModelCommands.ProviderRow>))]
[JsonSerializable(typeof(List<ServiceCommands.Check>))]
[JsonSerializable(typeof(IReadOnlyList<ConfigErrorDto>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
internal sealed partial class CliJsonContext : JsonSerializerContext;
