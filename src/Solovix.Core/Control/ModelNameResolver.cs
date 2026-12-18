namespace Solovix.Core.Control;

/// <summary>A model as the daemon lists it: the tagged id ("gpt-oss:20b (ollama)") and the engine's own name.</summary>
public sealed record ModelName(string Id, string? RawId = null, string? Engine = null);

public enum ModelMatchKind
{
    None,
    Exact,
    IgnoreCase,
    Prefix,
    Contains,
    Ambiguous
}

/// <summary>The outcome of resolving a short model name; Id is null unless exactly one model matched.</summary>
public sealed record ModelMatch(ModelMatchKind Kind, string? Id, IReadOnlyList<string> Candidates);

/// <summary>
/// Turns what a user types ("qwen4", "GPT-OSS") into one model id. Stages, first that matches anything wins:
/// exact id; case-insensitive id or engine name; prefix; substring. One match is used, several are reported
/// as ambiguous (nothing is done), none means "not found".
/// </summary>
public static class ModelNameResolver
{
    public static ModelMatch Resolve(string query, IEnumerable<ModelName> models)
    {
        var q = query.Trim();
        var list = models.GroupBy(m => m.Id, StringComparer.Ordinal).Select(g => g.First()).ToList();
        if (q.Length == 0 || list.Count == 0) return new ModelMatch(ModelMatchKind.None, null, []);

        var exact = list.FirstOrDefault(m => string.Equals(m.Id, q, StringComparison.Ordinal));
        if (exact is not null) return new ModelMatch(ModelMatchKind.Exact, exact.Id, [exact.Id]);

        var stages = new (ModelMatchKind Kind, Func<ModelName, bool> Test)[]
        {
            (ModelMatchKind.IgnoreCase, m => Eq(m.Id, q) || (m.RawId is not null && Eq(m.RawId, q))),
            (ModelMatchKind.Prefix, m => m.Id.StartsWith(q, StringComparison.OrdinalIgnoreCase)),
            (ModelMatchKind.Contains, m => m.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
        };
        foreach (var (kind, test) in stages)
        {
            var hits = list.Where(test).Select(m => m.Id).ToList();
            if (hits.Count == 1) return new ModelMatch(kind, hits[0], hits);
            if (hits.Count > 1) return new ModelMatch(ModelMatchKind.Ambiguous, null, hits);
        }
        return new ModelMatch(ModelMatchKind.None, null, []);
    }

    private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
