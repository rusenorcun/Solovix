namespace Solovix.Core.Config;

/// <summary>
/// Where Solovix keeps its files. Settings live in a folder humans and agents can edit
/// (%APPDATA%\Solovix), runtime state of the daemon in %LOCALAPPDATA%\Solovix\run.
/// </summary>
public sealed class ConfigPaths
{
    public ConfigPaths(string dataDirectory, string? runDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) throw new ArgumentException("Data directory is required.", nameof(dataDirectory));
        DataDirectory = Path.GetFullPath(dataDirectory);
        RunDirectory = Path.GetFullPath(runDirectory ?? Path.Combine(DataDirectory, "run"));
    }

    public static string DefaultDataDirectory
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Solovix");

    public static string DefaultRunDirectory
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Solovix", "run");

    /// <summary>The real per-user locations.</summary>
    public static ConfigPaths Default => new(DefaultDataDirectory, DefaultRunDirectory);

    /// <summary>
    /// Accepts either a folder or a path to a legacy settings.json (then its folder is used), so
    /// callers written for the single-file store keep working.
    /// </summary>
    public static ConfigPaths FromPathOrDirectory(string? pathOrDirectory)
    {
        if (string.IsNullOrWhiteSpace(pathOrDirectory)) return Default;
        if (pathOrDirectory.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(pathOrDirectory))!;
            return new ConfigPaths(dir);
        }
        return new ConfigPaths(pathOrDirectory);
    }

    public string DataDirectory { get; }
    public string RunDirectory { get; }

    public string ConfigFile => Path.Combine(DataDirectory, "config.json");
    public string EnginesDirectory => Path.Combine(DataDirectory, "engines");
    public string PinsFile => Path.Combine(DataDirectory, "pins.json");
    public string TakeoverFile => Path.Combine(DataDirectory, "takeover.json");
    public string SchemaDirectory => Path.Combine(DataDirectory, "schema");
    public string LogsDirectory => Path.Combine(DataDirectory, "logs");
    public string LegacySettingsFile => Path.Combine(DataDirectory, "settings.json");
    public string DaemonInfoFile => Path.Combine(RunDirectory, "daemon.json");

    /// <summary>Engine ids are file names, so only letters, digits, '-', '_' and '.' (not leading) are allowed.</summary>
    public static bool IsValidEngineId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 100 || id[0] == '.') return false;
        return id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    }

    public string EngineFile(string id)
    {
        if (!IsValidEngineId(id)) throw new ArgumentException($"Invalid engine id '{id}'.", nameof(id));
        return Path.Combine(EnginesDirectory, id + ".json");
    }
}
