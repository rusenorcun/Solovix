using System.Text.Json;
using System.Text.Json.Nodes;
using Solovix.Core.Config;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class SchemaTests
{
    private static JsonObject Prop(JsonNode schema, params string[] path)
    {
        JsonNode node = schema;
        foreach (var p in path)
        {
            node = node["properties"]![p]!;
        }
        return node.AsObject();
    }

    [Fact]
    public void Schema_ForbidsUnknownProperties()
    {
        var schema = JsonNode.Parse(ConfigSchemas.Config)!;
        Assert.False(schema["additionalProperties"]!.GetValue<bool>());
        Assert.False(Prop(schema, "gateway")["additionalProperties"]!.GetValue<bool>());
    }

    [Fact]
    public void Schema_ListsEnumValues()
    {
        var schema = JsonNode.Parse(ConfigSchemas.Config)!;
        var values = Prop(schema, "queue", "policy")["enum"]!.AsArray().Select(v => v!.GetValue<string>()).ToList();
        Assert.Contains("strict_fifo", values);
        Assert.Contains("smallest_model_first", values);
    }

    [Fact]
    public void Schema_HasPortRange()
    {
        var schema = JsonNode.Parse(ConfigSchemas.Config)!;
        var port = Prop(schema, "gateway", "port");
        Assert.Equal(1, port["minimum"]!.GetValue<int>());
        Assert.Equal(65535, port["maximum"]!.GetValue<int>());

        var pins = JsonNode.Parse(ConfigSchemas.Pins)!;
        var pinPort = pins["properties"]!["pins"]!["items"]!["properties"]!["port"]!;
        Assert.Equal(65535, pinPort["maximum"]!.GetValue<int>());
    }

    [Fact]
    public void Validator_RejectsPortZero()
    {
        var doc = new ConfigDocument();
        doc.Gateway.Port = 0;
        var errors = ConfigValidator.Validate(doc);
        Assert.Contains(errors, e => e.Contains("gateway.port"));
    }

    [Fact]
    public void Validator_AcceptsDefaults()
    {
        Assert.Empty(ConfigValidator.Validate(new ConfigDocument()));
        Assert.Empty(ConfigValidator.Validate(new EngineDocument()));
        Assert.Empty(ConfigValidator.Validate(new PinsDocument()));
    }

    [Fact]
    public void Strict_Deserialize_RejectsUnknownKey()
    {
        const string json = """{ "gateway": { "port": 11111, "prot": 1 } }""";
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<ConfigDocument>(json, ConfigMapper.JsonOptions));
    }

    [Fact]
    public void Strict_Deserialize_AcceptsSchemaRef()
    {
        const string json = """{ "$schema": "./schema/config.schema.json", "queue": { "policy": "engine_affinity" } }""";
        var doc = JsonSerializer.Deserialize<ConfigDocument>(json, ConfigMapper.JsonOptions)!;
        Assert.Equal(Solovix.Core.Models.QueuePolicy.EngineAffinity, doc.Queue.Policy);
        Assert.Equal(11111, doc.Gateway.Port);
    }

    [Fact]
    public void SchemaRanges_MatchValidator()
    {
        // Every numeric field with a minimum in the schema is rejected by the validator just below it.
        var schema = JsonNode.Parse(ConfigSchemas.Config)!;
        foreach (var (section, sectionNode) in schema["properties"]!.AsObject())
        {
            if (sectionNode?["properties"] is not JsonObject props) continue;
            foreach (var (name, propNode) in props)
            {
                if (propNode?["minimum"] is not JsonNode min) continue;
                var doc = JsonSerializer.Deserialize<ConfigDocument>("{}", ConfigMapper.JsonOptions)!;
                var obj = JsonNode.Parse(JsonSerializer.Serialize(doc, ConfigMapper.JsonOptions))!.AsObject();
                obj[section]![name] = min.GetValue<double>() - 1;
                var bad = JsonSerializer.Deserialize<ConfigDocument>(obj.ToJsonString(), ConfigMapper.JsonOptions)!;
                Assert.Contains(ConfigValidator.Validate(bad), e => e.Contains($"{section}.{name}"));
            }
        }
    }
}
