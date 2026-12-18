using System.Text.Json;
using System.Text.Json.Serialization;
using Solovix.Core.Models;

namespace Solovix.Core.Config;

public sealed record ConfigFileError(string File, string Message);

public sealed record ConfigLoadResult(AppSettings Settings, IReadOnlyList<ConfigFileError> Errors);

/// <summary>
/// Reads and writes the split config files (config.json, engines\&lt;id&gt;.json, pins.json).
/// A file that does not parse or validate is reported and that part keeps its last good value;
/// the broken file itself is never rewritten by a load, nor by a save that does not change that part.
/// </summary>
public sealed class ConfigFileStore
{
    private static readonly JsonSerializerOptions LegacyOptions = CreateLegacyOptions();

    private static JsonSerializerOptions CreateLegacyOptions()
    {
        var o = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            TypeInfoResolver = CoreJson.Resolver
        };
        CoreJson.AddEnumConverters(o, naming: null);
        return o;
    }

    private readonly object _gate = new();
    private AppSettings? _lastKnown;
    private HashSet<string> _invalidFiles = new(StringComparer.OrdinalIgnoreCase);

    public ConfigFileStore(ConfigPaths paths)
    {
        Paths = paths;
    }

    public ConfigPaths Paths { get; }

    /// <summary>
    /// First start after the update: splits the old single settings.json into the new files and
    /// renames it to settings.json.migrated. Does nothing when config.json already exists.
    /// </summary>
    public bool MigrateLegacyIfNeeded()
    {
        lock (_gate)
        {
            if (File.Exists(Paths.ConfigFile) || !File.Exists(Paths.LegacySettingsFile)) return false;

            AppSettings legacy;
            try
            {
                legacy = CoreJson.Deserialize<AppSettings>(File.ReadAllText(Paths.LegacySettingsFile), LegacyOptions) ?? new AppSettings();
            }
            catch (JsonException)
            {
                // The old store also fell back to defaults on a corrupt file; keep the file for the user.
                legacy = new AppSettings();
            }

            AppSettingsNormalizer.Normalize(legacy);
            SaveCore(legacy);

            var target = Paths.LegacySettingsFile + ".migrated";
            if (File.Exists(target))
            {
                target = $"{Paths.LegacySettingsFile}.migrated-{DateTime.Now:yyyyMMddHHmmss}";
            }
            File.Move(Paths.LegacySettingsFile, target);
            return true;
        }
    }

    public ConfigLoadResult Load(AppSettings? lastGood = null)
    {
        lock (_gate)
        {
            var fallback = lastGood ?? _lastKnown;
            var fallbackDocs = fallback is null ? default : ConfigMapper.ToDocuments(fallback);
            var errors = new List<ConfigFileError>();
            var invalid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var config = ReadDocument<ConfigDocument>(Paths.ConfigFile, ConfigValidator.Validate, errors, invalid)
                         ?? (File.Exists(Paths.ConfigFile) ? fallbackDocs.Config : null)
                         ?? new ConfigDocument();
            var pins = ReadDocument<PinsDocument>(Paths.PinsFile, ConfigValidator.Validate, errors, invalid)
                       ?? (File.Exists(Paths.PinsFile) ? fallbackDocs.Pins : null)
                       ?? new PinsDocument();

            var engines = new List<(string Id, EngineDocument Doc)>();
            if (Directory.Exists(Paths.EnginesDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(Paths.EnginesDirectory, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var id = Path.GetFileNameWithoutExtension(file);
                    if (!ConfigPaths.IsValidEngineId(id))
                    {
                        errors.Add(new ConfigFileError(file, "File name is not a valid engine id (letters, digits, '-', '_', '.')."));
                        invalid.Add(file);
                        continue;
                    }

                    var doc = ReadDocument<EngineDocument>(file, ConfigValidator.Validate, errors, invalid);
                    if (doc is null)
                    {
                        var previous = fallbackDocs.Engines?.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
                        if (previous?.Doc is null) continue;
                        doc = previous.Value.Doc;
                    }
                    engines.Add((id, doc));
                }
            }

            var settings = ConfigMapper.FromDocuments(config, engines, pins);
            AppSettingsNormalizer.Normalize(settings);
            _lastKnown = settings.Clone();
            _invalidFiles = invalid;
            return new ConfigLoadResult(settings, errors);
        }
    }

    /// <summary>Writes every file whose content changes; removes files of engines that were deleted.</summary>
    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            var copy = settings.Clone();
            AppSettingsNormalizer.Normalize(copy);
            SaveCore(copy);
        }
    }

    private void SaveCore(AppSettings settings)
    {
        var next = ConfigMapper.ToDocuments(settings);
        var prev = _lastKnown is null ? default : ConfigMapper.ToDocuments(_lastKnown);

        ConfigSchemas.WriteSchemas(Paths.SchemaDirectory);

        ConfigValidator.Clamp(next.Config);
        WritePart(Paths.ConfigFile, next.Config, prev.Config);

        foreach (var pin in next.Pins.Pins) ConfigValidator.Clamp(pin);
        WritePart(Paths.PinsFile, next.Pins, prev.Pins);

        foreach (var (id, doc) in next.Engines)
        {
            ConfigValidator.Clamp(doc);
            var before = prev.Engines?.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)).Doc;
            WritePart(Paths.EngineFile(id), doc, before);
        }

        // Only engines this store knew about and that are now gone are deleted: a file a person
        // just dropped in (and that has not been loaded yet) is never removed by a save.
        if (prev.Engines is not null)
        {
            var keep = next.Engines.Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, _) in prev.Engines.Where(e => !keep.Contains(e.Id)))
            {
                var file = Paths.EngineFile(id);
                try { if (File.Exists(file)) File.Delete(file); } catch (IOException) { }
            }
        }

        _lastKnown = settings.Clone();
    }

    private void WritePart<T>(string path, T doc, T? previous) where T : class
    {
        var json = Serialize(doc);
        // A broken file the user is editing stays untouched unless this save changes that part.
        if (_invalidFiles.Contains(path) && previous is not null && Serialize(previous) == json) return;
        AtomicFile.WriteIfChanged(path, json);
        _invalidFiles.Remove(path);
    }

    public static string Serialize<T>(T doc) => CoreJson.Serialize(doc, ConfigMapper.JsonOptions) + Environment.NewLine;

    private static T? ReadDocument<T>(string path, Func<T, IReadOnlyList<string>> validate, List<ConfigFileError> errors, HashSet<string> invalid)
        where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            var text = ReadShared(path);
            var doc = CoreJson.Deserialize<T>(text, ConfigMapper.JsonOptions)
                      ?? throw new JsonException("The file is empty or null.");
            var problems = validate(doc);
            if (problems.Count > 0)
            {
                errors.Add(new ConfigFileError(path, string.Join("; ", problems)));
                invalid.Add(path);
                return null;
            }
            return doc;
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or InvalidOperationException)
        {
            errors.Add(new ConfigFileError(path, ex.Message));
            invalid.Add(path);
            return null;
        }
    }

    private static string ReadShared(string path)
    {
        // Editors may hold the file open briefly while saving.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                return reader.ReadToEnd();
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(50);
            }
        }
    }
}
