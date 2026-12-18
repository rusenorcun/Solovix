using System.Text.Json;
using Solovix.Core.Models;

namespace Solovix.Core.Engines;

/// <summary>A Strata launch config found under %LOCALAPPDATA%\Strata\launch\&lt;preset&gt;.json.</summary>
public sealed record StrataLaunchPreset(
    string Preset,
    int Port,
    string ModelName,
    string FilePath,
    DateTime LastWriteUtc);

/// <summary>
/// Reads the Strata launch configs on this PC so Solovix knows every Strata server
/// (its preset, backend port and model), even while that server is not running.
/// </summary>
public static class StrataPresetLocator
{
    public static string DefaultStrataRoot
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Strata");

    public static string LaunchDirectory(string strataRoot) => Path.Combine(strataRoot, "launch");

    /// <summary>
    /// One preset per port: when several launch configs claim the same port, the most recently
    /// written one wins (that is the one Strata itself last saved for that server).
    /// </summary>
    public static List<StrataLaunchPreset> Discover(string strataRoot)
    {
        var dir = LaunchDirectory(strataRoot);
        if (!Directory.Exists(dir)) return [];

        var found = new List<StrataLaunchPreset>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            // Side files next to the launch config: <preset>.choices.json, <preset>.tune.json, ...
            if (name.Contains('.')) continue;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (!root.TryGetProperty("port", out var portProp) || !portProp.TryGetInt32(out var port)) continue;
                if (port < 1 || port > 65535) continue;
                var model = root.TryGetProperty("model_name", out var mp) ? mp.GetString()?.Trim() : null;
                if (string.IsNullOrEmpty(model)) continue;

                found.Add(new StrataLaunchPreset(name, port, model, file, File.GetLastWriteTimeUtc(file)));
            }
            catch
            {
                // Unreadable or half-written config: skip it.
            }
        }

        return found
            .GroupBy(p => p.Port)
            .Select(g => g.OrderByDescending(p => p.LastWriteUtc).First())
            .OrderBy(p => p.Port)
            .ToList();
    }

    /// <summary>The command line Solovix uses to start a preset: the same one Strata's own tools use.</summary>
    public static (string FileName, string Arguments, string WorkingDirectory)? BuildLaunchCommand(string strataRoot, StrataLaunchPreset preset)
    {
        var termDir = Path.Combine(strataRoot, "terminal", "current");
        var strataCmd = Path.Combine(termDir, "bin", "strata.cmd");
        if (!File.Exists(strataCmd)) return null;

        // cmd /c ""C:\path\strata.cmd" launch ..." keeps paths with spaces intact.
        var args = $"/c \"\"{strataCmd}\" launch --preset {preset.Preset} --port {preset.Port} --no-tui --yes\"";
        return ("cmd.exe", args, termDir);
    }
}

/// <summary>
/// Keeps the manual Strata engines in settings in step with the Strata launch configs on disk:
/// adds a missing preset, and fixes its port and start command when Strata moved it to another port.
/// The user's own choices on an engine (enabled, auto-start, restore, size estimate) are kept.
/// </summary>
public static class StrataPresetSync
{
    public const string IdPrefix = "strata-preset-";

    public static string IdFor(string preset) => Config.ConfigMapper.SafeEngineId(IdPrefix + preset.ToLowerInvariant());

    /// <returns>Human-readable list of what changed (empty when settings already match).</returns>
    public static List<string> Apply(AppSettings settings, string strataRoot)
    {
        var changes = new List<string>();
        var presets = StrataPresetLocator.Discover(strataRoot);
        if (presets.Count == 0) return changes;

        foreach (var preset in presets)
        {
            var id = IdFor(preset.Preset);
            var launch = StrataPresetLocator.BuildLaunchCommand(strataRoot, preset);
            var existing = settings.ManualEngines.FirstOrDefault(e => e.Id == id);

            if (existing is null)
            {
                // A Strata engine the user added by hand on this port already covers it.
                if (settings.ManualEngines.Any(e =>
                        e.Port == preset.Port &&
                        string.Equals(e.EngineType, "strata", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                settings.ManualEngines.Add(new ManualEngineConfig
                {
                    Id = id,
                    Name = $"Strata · {preset.Preset}",
                    EngineType = "strata",
                    Host = "127.0.0.1",
                    Port = preset.Port,
                    Enabled = true,
                    ManualModels = [preset.ModelName],
                    AutoStartEnabled = launch is not null,
                    StartMode = EngineStartMode.Process,
                    StartCommand = launch?.FileName ?? string.Empty,
                    StartArguments = launch?.Arguments ?? string.Empty,
                    WorkingDirectory = launch?.WorkingDirectory ?? string.Empty,
                    // Strata loads the model on the first request; a cold start can take minutes.
                    StartupTimeoutSec = 600,
                    // `strata launch` hands the server to Strata's own runtime host, so killing the
                    // launcher would not stop it. Leave it running; Solovix frees its VRAM via /unload.
                    RestoreAfterRequest = false
                });
                changes.Add($"added Strata preset '{preset.Preset}' on port {preset.Port} ({preset.ModelName})");
                continue;
            }

            if (existing.Port != preset.Port)
            {
                changes.Add($"Strata preset '{preset.Preset}' moved from port {existing.Port} to {preset.Port}");
                existing.Port = preset.Port;
            }

            if (!existing.ManualModels.Contains(preset.ModelName, StringComparer.OrdinalIgnoreCase))
            {
                changes.Add($"Strata preset '{preset.Preset}' now serves {preset.ModelName}");
                existing.ManualModels = [preset.ModelName];
            }

            // Only rewrite a start command Solovix generated (or an empty one), never a custom one.
            var isGeneratedCommand = string.IsNullOrWhiteSpace(existing.StartCommand) ||
                                     existing.StartArguments.Contains("launch --preset", StringComparison.OrdinalIgnoreCase);
            if (launch is not null && isGeneratedCommand &&
                (existing.StartCommand != launch.Value.FileName ||
                 existing.StartArguments != launch.Value.Arguments ||
                 existing.WorkingDirectory != launch.Value.WorkingDirectory))
            {
                existing.StartCommand = launch.Value.FileName;
                existing.StartArguments = launch.Value.Arguments;
                existing.WorkingDirectory = launch.Value.WorkingDirectory;
                changes.Add($"updated start command of Strata preset '{preset.Preset}'");
            }
        }

        return changes;
    }
}
