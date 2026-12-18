namespace Solovix.Core.Engines;

/// <summary>
/// How engines are grouped by provider (ollama, strata, lmstudio, ...). One implementation for the GUI's
/// Engines page, the TUI and `solovix list`, so all three show the same groups in the same order.
/// </summary>
public static class ProviderGroups
{
    public static readonly string[] Known = ["ollama", "strata", "lmstudio", "llamacpp", "vllm", "openai"];

    /// <summary>The group an engine type belongs to; unknown OpenAI-compatible servers (no type) are "openai".</summary>
    public static string Key(string? engine) => (engine ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "lm-studio" or "lm_studio" or "lm studio" => "lmstudio",
        "llama.cpp" or "llama-cpp" or "llama_cpp" => "llamacpp",
        "" => "openai",
        var e => e
    };

    /// <summary>Sort position: the known providers first, in <see cref="Known"/> order, then the rest.</summary>
    public static int Order(string key)
    {
        var i = Array.IndexOf(Known, Key(key));
        return i >= 0 ? i : Known.Length;
    }

    public static string DisplayName(string key) => Key(key) switch
    {
        "ollama" => "Ollama",
        "strata" => "Strata",
        "lmstudio" => "LM Studio",
        "llamacpp" => "llama.cpp",
        "vllm" => "vLLM",
        "openai" => "OpenAI-compatible",
        var k => k
    };

    /// <summary>
    /// Providers among <paramref name="present"/> that <paramref name="query"/> names: an exact key (after
    /// normalising, case-insensitive) wins, otherwise every provider the query is a prefix of.
    /// </summary>
    public static IReadOnlyList<string> Match(string query, IEnumerable<string> present)
    {
        var keys = present.Select(Key).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var q = Key(query);
        var exact = keys.Where(k => string.Equals(k, q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) return exact;
        var raw = query.Trim();
        return keys.Where(k => k.StartsWith(q, StringComparison.OrdinalIgnoreCase)
                               || DisplayName(k).StartsWith(raw, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}
