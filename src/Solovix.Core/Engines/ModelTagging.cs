using System.Globalization;
using System.Text.RegularExpressions;
using Solovix.Core.Models;

namespace Solovix.Core.Engines;

public static partial class ModelTagging
{
    public static readonly IReadOnlySet<string> KnownEngines = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ollama", "strata", "lmstudio", "llamacpp", "vllm", "openai"
    };

    [GeneratedRegex(@"^(?<raw>.+?)\s+\((?<engine>[a-zA-Z0-9._-]+)\)$")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"(?:^|[:\-_])(?<b_val>\d+(?:\.\d+)?)b(?:$|[:\-_])", RegexOptions.IgnoreCase)]
    private static partial Regex ParamBillionsRegex();

    public static string NormalizeOllamaModel(string? name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return string.Empty;
        return trimmed.Contains(':', StringComparison.Ordinal) ? trimmed : $"{trimmed}:latest";
    }

    public static string FormatModelId(string? rawId, string engine, bool tagged = true)
    {
        var raw = (rawId ?? string.Empty).Trim();
        if (!tagged || string.IsNullOrEmpty(raw)) return raw;
        return $"{raw} ({engine})";
    }

    public static (string RawId, string? EngineHint) ParseModelId(string? modelId)
    {
        var text = (modelId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return (string.Empty, null);

        var m = TagRegex().Match(text);
        if (!m.Success) return (text, null);

        var engine = m.Groups["engine"].Value.ToLowerInvariant();
        if (KnownEngines.Contains(engine))
        {
            return (m.Groups["raw"].Value.Trim(), engine);
        }
        return (text, null);
    }

    public static string TargetKeyFor(BackendInfo backend, string rawModel)
    {
        if (string.Equals(backend.Engine, "ollama", StringComparison.OrdinalIgnoreCase))
        {
            return $"ollama:{backend.Port}:{NormalizeOllamaModel(rawModel)}";
        }
        return $"{backend.Engine.ToLowerInvariant()}:{backend.Port}";
    }

    /// <summary>
    /// Heuristic fallback to estimate model weight size in bytes from name (e.g. "35b" + "q4").
    /// Returns null if parameter count cannot be inferred.
    /// </summary>
    public static long? EstimateModelSizeFromNameBytes(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return null;
        var m = ParamBillionsRegex().Match(modelName);
        if (!m.Success) return null;

        if (!double.TryParse(m.Groups["b_val"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var billions) || billions <= 0)
        {
            return null;
        }

        var lower = modelName.ToLowerInvariant();
        double bytesPerParam = 0.62; // ~Q4_K_M / Q4 average including KV buffer overhead
        if (lower.Contains("fp16") || lower.Contains("bf16") || lower.Contains("f16"))
            bytesPerParam = 2.1;
        else if (lower.Contains("q8") || lower.Contains("int8"))
            bytesPerParam = 1.1;
        else if (lower.Contains("q6"))
            bytesPerParam = 0.85;
        else if (lower.Contains("q5"))
            bytesPerParam = 0.75;
        else if (lower.Contains("q2") || lower.Contains("iq2"))
            bytesPerParam = 0.38;
        else if (lower.Contains("q3") || lower.Contains("iq3"))
            bytesPerParam = 0.48;

        return (long)(billions * 1_000_000_000.0 * bytesPerParam);
    }
}
