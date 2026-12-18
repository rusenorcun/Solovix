using Solovix.Core.Models;

namespace Solovix.App.Localization;

/// <summary>
/// Turns the raw values Core writes into logs (outcomes, event names, enum names, engine ids)
/// into short localized labels. Unknown values are shown as they are.
/// </summary>
public static class DisplayText
{
    public static string EngineName(string? engine) => (engine ?? string.Empty).ToLowerInvariant() switch
    {
        "ollama" => "Ollama",
        "strata" => "Strata",
        "lmstudio" or "lm-studio" or "lm_studio" => "LM Studio",
        "llamacpp" or "llama.cpp" or "llama-cpp" => "llama.cpp",
        "vllm" => "vLLM",
        "openai" => "OpenAI",
        "" => "-",
        _ => engine!
    };

    public static string Outcome(string? outcome)
    {
        if (string.IsNullOrEmpty(outcome)) return "-";
        var loc = Loc.Instance;
        const string httpPrefix = "upstream_http_";
        if (outcome.StartsWith(httpPrefix, StringComparison.Ordinal))
        {
            return string.Format(loc["Outcome_upstream_http"], outcome[httpPrefix.Length..]);
        }
        return Lookup("Outcome_" + outcome, outcome);
    }

    public static string Event(string? eventType)
        => string.IsNullOrEmpty(eventType) ? "-" : Lookup("Event_" + eventType, eventType);

    public static string Category(string? category) => (category ?? string.Empty).ToLowerInvariant() switch
    {
        "model" => Loc.Instance["FilterModel"],
        "service" => Loc.Instance["FilterService"],
        "system" => Loc.Instance["FilterSystem"],
        "" => "-",
        _ => category!
    };

    public static string Residency(string? residency) => (residency ?? string.Empty).ToLowerInvariant() switch
    {
        "vram" => Loc.Instance["ResidencyVram"],
        "ram" or "ramparked" => Loc.Instance["ResidencyRamParked"],
        "unloaded" => Loc.Instance["ResidencyUnloaded"],
        "" => "-",
        _ => residency!
    };

    public static string QueueShort(QueuePolicy policy) => policy switch
    {
        QueuePolicy.StrictFifo => Loc.Instance["QueueShortFifo"],
        QueuePolicy.LoadedModelPriority => Loc.Instance["QueueShortLoaded"],
        QueuePolicy.EngineAffinity => Loc.Instance["QueueShortAffinity"],
        QueuePolicy.SmallestModelFirst => Loc.Instance["QueueShortSmallest"],
        _ => policy.ToString()
    };

    public static string QueueLong(QueuePolicy policy) => policy switch
    {
        QueuePolicy.StrictFifo => Loc.Instance["QueuePolicyFifo"],
        QueuePolicy.LoadedModelPriority => Loc.Instance["QueuePolicyLoaded"],
        QueuePolicy.EngineAffinity => Loc.Instance["QueuePolicyAffinity"],
        QueuePolicy.SmallestModelFirst => Loc.Instance["QueuePolicySmallest"],
        _ => policy.ToString()
    };

    private static string Lookup(string key, string raw)
    {
        var val = Loc.Instance[key];
        return ReferenceEquals(val, key) || val == key ? raw : val;
    }
}
