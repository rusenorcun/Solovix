using System.Text;

namespace Solovix.Core.Connections;

/// <summary>
/// Line-level edits of a TOML file (Codex's config.toml): top-level keys and whole [tables] are set or
/// removed, every other line is left exactly as it was. The file is checked line by line first (headers,
/// key = value, multi-line strings and arrays); anything else is refused instead of guessed at.
/// </summary>
public static class TomlText
{
    private sealed record Entry(int First, int Last, bool IsTable, string Table, string? Key, string Value);

    /// <summary>Throws <see cref="ClientConfigException"/> if the text is not TOML this editor understands.</summary>
    public static void Validate(string text) => Read(Lines(text));

    public static string? GetTop(string text, string key) => Read(Lines(text)).FirstOrDefault(e => !e.IsTable && e.Table == "" && e.Key == key)?.Value;

    /// <summary>The keys and raw values of [table], or null if the file has no such table.</summary>
    public static Dictionary<string, string>? GetTable(string text, string table)
    {
        var entries = Read(Lines(text));
        if (!entries.Any(e => e.IsTable && e.Table == table)) return null;
        return entries.Where(e => !e.IsTable && e.Table == table && e.Key is not null).ToDictionary(e => e.Key!, e => e.Value);
    }

    public static string SetTop(string text, string key, string rawValue)
    {
        var lines = Lines(text);
        var entries = Read(lines);
        var line = $"{key} = {rawValue}";
        var existing = entries.FirstOrDefault(e => !e.IsTable && e.Table == "" && e.Key == key);
        if (existing is not null)
        {
            lines.RemoveRange(existing.First, existing.Last - existing.First + 1);
            lines.Insert(existing.First, line);
        }
        else
        {
            var lastTop = entries.LastOrDefault(e => !e.IsTable && e.Table == "");
            var firstTable = entries.FirstOrDefault(e => e.IsTable);
            var at = lastTop is not null ? lastTop.Last + 1 : 0;
            lines.Insert(at, line);
            if (lastTop is null && firstTable is not null && firstTable.First == 0) lines.Insert(at + 1, "");
        }
        return Join(lines, text);
    }

    public static string RemoveTop(string text, string key)
    {
        var lines = Lines(text);
        var existing = Read(lines).FirstOrDefault(e => !e.IsTable && e.Table == "" && e.Key == key);
        if (existing is null) return text;
        lines.RemoveRange(existing.First, existing.Last - existing.First + 1);
        return Join(lines, text);
    }

    /// <summary>Replaces (or appends) [table] with exactly these keys and raw values.</summary>
    public static string SetTable(string text, string table, IEnumerable<(string Key, string Raw)> values)
    {
        var lines = Lines(RemoveTable(text, table));
        while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
        if (lines.Count > 0) lines.Add("");
        lines.Add($"[{table}]");
        lines.AddRange(values.Select(v => $"{v.Key} = {v.Raw}"));
        return Join(lines, text, forceTrailingNewLine: true);
    }

    public static string RemoveTable(string text, string table)
    {
        var lines = Lines(text);
        var entries = Read(lines);
        var dotted = table + ".";
        bool Inside(string t) => t == table || t.StartsWith(dotted, StringComparison.Ordinal);
        if (entries.Any(e => !e.IsTable && !Inside(e.Table) && Inside(e.Table == "" ? e.Key! : e.Table + "." + e.Key)))
        {
            throw new ClientConfigException($"'{table}' is written with dotted keys or an inline table; edit it by hand.");
        }
        var header = entries.FirstOrDefault(e => e.IsTable && e.Table == table);
        if (header is null) return text;
        var next = entries.FirstOrDefault(e => e.IsTable && e.First > header.First && !Inside(e.Table));
        var end = next?.First ?? lines.Count;
        // Comments right above the next table describe that table: keep them.
        while (end > header.First + 1 && lines[end - 1].TrimStart().StartsWith('#')) end--;
        var start = header.First;
        if (start > 0 && lines[start - 1].Trim().Length == 0) start--;
        lines.RemoveRange(start, end - start);
        return Join(lines, text);
    }

    /// <summary>A TOML basic string.</summary>
    public static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>The string a raw value holds ("x" or 'x'), or null if it is not a one-line string.</summary>
    public static string? Unquote(string? raw)
    {
        if (raw is null || raw.Length < 2) return null;
        if (raw[0] == '\'' && raw[^1] == '\'' && !raw.StartsWith("'''")) return raw[1..^1];
        if (raw[0] == '"' && raw[^1] == '"' && !raw.StartsWith("\"\"\"")) return raw[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        return null;
    }

    // reading ----

    private static List<string> Lines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines[^1] == "") lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static string Join(List<string> lines, string original, bool forceTrailingNewLine = false)
    {
        var nl = original.Contains("\r\n") ? "\r\n" : "\n";
        var trailing = forceTrailingNewLine || original.Length == 0 || original.EndsWith('\n');
        var text = string.Join(nl, lines) + (trailing && lines.Count > 0 ? nl : "");
        Validate(text);
        return text;
    }

    private static List<Entry> Read(List<string> lines)
    {
        var entries = new List<Entry>();
        var tables = new HashSet<string>(StringComparer.Ordinal);
        var table = "";
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            if (trimmed.StartsWith('['))
            {
                var isArray = trimmed.StartsWith("[[");
                var body = StripComment(trimmed, i).TrimEnd();
                var close = isArray ? "]]" : "]";
                if (!body.EndsWith(close)) throw Bad(i, "a table header must end with ']'");
                var name = NormalizeKey(body[(isArray ? 2 : 1)..^close.Length], i);
                if (!isArray && !tables.Add(name)) throw Bad(i, $"table [{name}] is defined twice");
                table = name;
                entries.Add(new Entry(i, i, true, name, null, ""));
                continue;
            }

            var eq = KeyEnd(lines[i], i);
            var key = NormalizeKey(lines[i][..eq], i);
            var (last, value) = ReadValue(lines, i, eq + 1);
            if (value.Length == 0) throw Bad(i, "missing value");
            if (entries.Any(e => !e.IsTable && e.Table == table && e.Key == key)) throw Bad(i, $"key '{key}' is defined twice");
            entries.Add(new Entry(i, last, false, table, key, value));
            i = last;
        }
        return entries;
    }

    /// <summary>Index of the '=' that ends the key on this line.</summary>
    private static int KeyEnd(string line, int lineNo)
    {
        char? quote = null;
        for (var c = 0; c < line.Length; c++)
        {
            var ch = line[c];
            if (quote is not null) { if (ch == quote) quote = null; continue; }
            if (ch is '"' or '\'') quote = ch;
            else if (ch == '=') return c;
            else if (ch == '#') break;
        }
        throw Bad(lineNo, "expected 'key = value'");
    }

    /// <summary>"a . 'b c'" → "a.b c". Bare keys are letters, digits, '-' and '_'.</summary>
    private static string NormalizeKey(string raw, int lineNo)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        var i = 0;
        raw = raw.Trim();
        if (raw.Length == 0) throw Bad(lineNo, "empty key");
        while (i < raw.Length)
        {
            while (i < raw.Length && raw[i] == ' ') i++;
            if (i < raw.Length && raw[i] is '"' or '\'')
            {
                var q = raw[i];
                var close = raw.IndexOf(q, i + 1);
                if (close < 0) throw Bad(lineNo, "unterminated quoted key");
                parts.Add(raw[(i + 1)..close]);
                i = close + 1;
            }
            else
            {
                sb.Clear();
                while (i < raw.Length && (char.IsAsciiLetterOrDigit(raw[i]) || raw[i] is '-' or '_')) sb.Append(raw[i++]);
                if (sb.Length == 0) throw Bad(lineNo, $"invalid key '{raw}'");
                parts.Add(sb.ToString());
            }
            while (i < raw.Length && raw[i] == ' ') i++;
            if (i < raw.Length)
            {
                if (raw[i] != '.') throw Bad(lineNo, $"invalid key '{raw}'");
                i++;
            }
        }
        return string.Join(".", parts);
    }

    /// <summary>Reads a value that may continue over several lines (multi-line strings, arrays, inline tables).</summary>
    private static (int Last, string Value) ReadValue(List<string> lines, int first, int start)
    {
        var sb = new StringBuilder();
        var depth = 0;
        string? multi = null; // """ or ''' while inside a multi-line string
        for (var i = first; i < lines.Count; i++)
        {
            var line = lines[i];
            var c = i == first ? start : 0;
            while (c < line.Length)
            {
                if (multi is not null)
                {
                    if (line[c] == '\\' && multi == "\"\"\"") { sb.Append(line, c, Math.Min(2, line.Length - c)); c += 2; continue; }
                    if (string.CompareOrdinal(line, c, multi, 0, 3) == 0) { sb.Append(multi); c += 3; multi = null; continue; }
                    sb.Append(line[c++]);
                    continue;
                }
                var ch = line[c];
                if (ch == '#') break;
                if (string.CompareOrdinal(line, c, "\"\"\"", 0, 3) == 0 || string.CompareOrdinal(line, c, "'''", 0, 3) == 0)
                {
                    multi = line.Substring(c, 3);
                    sb.Append(multi);
                    c += 3;
                    continue;
                }
                if (ch is '"' or '\'')
                {
                    var end = c + 1;
                    while (end < line.Length && line[end] != ch) end += ch == '"' && line[end] == '\\' ? 2 : 1;
                    if (end >= line.Length) throw Bad(i, "unterminated string");
                    sb.Append(line, c, end - c + 1);
                    c = end + 1;
                    continue;
                }
                if (ch is '[' or '{') depth++;
                if (ch is ']' or '}') depth--;
                if (depth < 0) throw Bad(i, "unbalanced brackets");
                sb.Append(ch);
                c++;
            }
            if (multi is null && depth == 0) return (i, sb.ToString().Trim());
            sb.Append('\n');
        }
        throw Bad(first, "value is not closed before the end of the file");
    }

    private static string StripComment(string line, int lineNo)
    {
        char? quote = null;
        for (var c = 0; c < line.Length; c++)
        {
            if (quote is not null) { if (line[c] == quote) quote = null; continue; }
            if (line[c] is '"' or '\'') quote = line[c];
            else if (line[c] == '#') return line[..c];
        }
        if (quote is not null) throw Bad(lineNo, "unterminated string");
        return line;
    }

    private static ClientConfigException Bad(int line, string why) => new($"line {line + 1}: {why}");
}
