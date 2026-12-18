using Solovix.Core.Models;

namespace Solovix.Core.Control;

/// <summary>
/// Log filtering shared by the control API and the CLI's offline mode. Results are chronological
/// (oldest first) and hold the newest <see cref="LogQuery.Tail"/> entries. Outcome / event type match
/// exactly; for requests "error" means any HTTP status of 400 or more.
/// </summary>
public static class LogQueries
{
    public static List<RequestLogEntry> Apply(IEnumerable<RequestLogEntry> items, LogQuery q) => Tail(items
        .Where(e => q.Since is null || e.TimestampUtc > q.Since)
        .Where(e => q.Outcome is null || (q.Outcome.Equals("error", StringComparison.OrdinalIgnoreCase)
            ? e.HttpStatus >= 400
            : e.Outcome.Equals(q.Outcome, StringComparison.OrdinalIgnoreCase)))
        .Where(e => q.Filter is null || Matches(q.Filter, e.RequestedModel, e.ResolvedModel, e.Engine, e.Path, e.ClientApp, e.Outcome, e.ErrorMessage, e.RequestSummary, e.HttpStatus.ToString())), q.Tail);

    public static List<LifecycleLogEntry> Apply(IEnumerable<LifecycleLogEntry> items, LogQuery q) => Tail(items
        .Where(e => q.Since is null || e.TimestampUtc > q.Since)
        .Where(e => q.Outcome is null || e.EventType.Equals(q.Outcome, StringComparison.OrdinalIgnoreCase))
        .Where(e => q.Filter is null || Matches(q.Filter, e.Category, e.EventType, e.Engine, e.Model, e.Details)), q.Tail);

    private static DateTimeOffset Time<T>(T e) => e switch
    {
        RequestLogEntry r => r.TimestampUtc,
        LifecycleLogEntry l => l.TimestampUtc,
        _ => default
    };

    private static bool Matches(string filter, params string?[] fields)
        => fields.Any(f => f is not null && f.Contains(filter, StringComparison.OrdinalIgnoreCase));

    private static List<T> Tail<T>(IEnumerable<T> items, int tail)
    {
        var list = items.ToList();
        list.Reverse(); // LogStore hands them newest first
        list = list.OrderBy(Time).ToList();
        return tail > 0 && list.Count > tail ? list.GetRange(list.Count - tail, tail) : list;
    }
}
