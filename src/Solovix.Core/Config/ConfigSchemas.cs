using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;

namespace Solovix.Core.Config;

/// <summary>JSON schemas for the config files, generated from the document types so they never drift.</summary>
public static class ConfigSchemas
{
    public const string ConfigFileName = "config.schema.json";
    public const string EngineFileName = "engine.schema.json";
    public const string PinsFileName = "pins.schema.json";

    private static readonly Lazy<string> ConfigLazy = new(() => Export(typeof(ConfigDocument), "Solovix config.json"));
    private static readonly Lazy<string> EngineLazy = new(() => Export(typeof(EngineDocument), "Solovix engine (engines\\<id>.json)"));
    private static readonly Lazy<string> PinsLazy = new(() => Export(typeof(PinsDocument), "Solovix pins.json"));

    public static string Config => ConfigLazy.Value;
    public static string Engine => EngineLazy.Value;
    public static string Pins => PinsLazy.Value;

    /// <summary>Writes the three schema files (only when their content differs).</summary>
    public static void WriteSchemas(string schemaDirectory)
    {
        Directory.CreateDirectory(schemaDirectory);
        AtomicFile.WriteIfChanged(Path.Combine(schemaDirectory, ConfigFileName), Config);
        AtomicFile.WriteIfChanged(Path.Combine(schemaDirectory, EngineFileName), Engine);
        AtomicFile.WriteIfChanged(Path.Combine(schemaDirectory, PinsFileName), Pins);
    }

    private static string Export(Type type, string title)
    {
        var exporterOptions = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (ctx, node) =>
            {
                if (node is not JsonObject obj) return node;
                var attrs = ctx.PropertyInfo?.AttributeProvider;
                if (attrs is null) return node;

                foreach (var a in attrs.GetCustomAttributes(inherit: true))
                {
                    switch (a)
                    {
                        case DescriptionAttribute d:
                            obj["description"] = d.Description;
                            break;
                        case RangeAttribute r:
                            obj["minimum"] = JsonValue.Create(Convert.ToDouble(r.Minimum));
                            obj["maximum"] = JsonValue.Create(Convert.ToDouble(r.Maximum));
                            break;
                        case AllowedValuesAttribute av:
                            obj["enum"] = new JsonArray(av.Values.Select(v => (JsonNode?)JsonValue.Create(v?.ToString())).ToArray());
                            break;
                        case NotEmptyAttribute:
                            obj["minLength"] = 1;
                            break;
                    }
                }
                return obj;
            }
        };

        var schema = ConfigMapper.JsonOptions.GetJsonSchemaAsNode(type, exporterOptions).AsObject();
        var ordered = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = title
        };
        foreach (var (k, v) in schema.ToList())
        {
            schema.Remove(k);
            ordered[k] = v;
        }
        return ordered.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}

/// <summary>Write-to-temp-then-replace, so a reader never sees half a file.</summary>
public static class AtomicFile
{
    public static void Write(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(tmp, content);
        try
        {
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <returns>true when the file was written.</returns>
    public static bool WriteIfChanged(string path, string content)
    {
        try
        {
            if (File.Exists(path) && File.ReadAllText(path) == content) return false;
        }
        catch (IOException)
        {
            // Unreadable right now: just write it.
        }
        Write(path, content);
        return true;
    }
}
