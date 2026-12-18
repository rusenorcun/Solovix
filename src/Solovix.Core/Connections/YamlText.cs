using System.Text.RegularExpressions;

namespace Solovix.Core.Connections;

/// <summary>
/// Line-level edits of a YAML config (Aider's .aider.conf.yml, Continue's config.yaml): top-level
/// "key: value" lines, and a block of list items between "# solovix:begin" and "# solovix:end" comments
/// under a top-level list. Every other line stays as it was. Files this cannot read safely (tabs in the
/// indentation, several documents, a key twice) are refused.
/// </summary>
public static partial class YamlText
{
    public const string BeginMarker = "# solovix:begin";
    public const string EndMarker = "# solovix:end";

    [GeneratedRegex(@"^(?<key>[A-Za-z0-9_.\-]+|""[^""]+""|'[^']+')\s*:(?:\s+(?<value>.*))?$")]
    private static partial Regex TopKey();

    private sealed record Entry(int First, int Last, string Key, string Value);

    public static void Validate(string text) => Read(Lines(text));

    /// <summary>The scalar on the key's line (quotes and comment removed), or null if the key is missing.</summary>
    public static string? GetTop(string text, string key)
        => Read(Lines(text)).FirstOrDefault(e => e.Key == key) is { } e ? Scalar(e.Value) : null;

    /// <summary>The raw text after "key:" on the key's line, or null if the key is missing.</summary>
    public static string? GetTopRaw(string text, string key) => Read(Lines(text)).FirstOrDefault(e => e.Key == key)?.Value;

    public static string SetTop(string text, string key, string rawValue)
    {
        var lines = Lines(text);
        var line = $"{key}: {rawValue}";
        var existing = Read(lines).FirstOrDefault(e => e.Key == key);
        if (existing is not null)
        {
            lines.RemoveRange(existing.First, existing.Last - existing.First + 1);
            lines.Insert(existing.First, line);
        }
        else
        {
            lines.Add(line);
        }
        return Join(lines, text);
    }

    public static string RemoveTop(string text, string key)
    {
        var lines = Lines(text);
        var existing = Read(lines).FirstOrDefault(e => e.Key == key);
        if (existing is null) return text;
        lines.RemoveRange(existing.First, existing.Last - existing.First + 1);
        return Join(lines, text);
    }

    public static bool HasBlock(string text) => Lines(text).Any(l => l.Trim() == BeginMarker);

    /// <summary>The lines between the markers (indentation kept), or null when there is no block.</summary>
    public static List<string>? GetBlock(string text)
    {
        var lines = Lines(text);
        var (begin, end) = FindBlock(lines);
        return begin < 0 ? null : lines.GetRange(begin + 1, end - begin - 1);
    }

    /// <summary>Puts <paramref name="items"/> (each "- key: value" plus its lines, unindented) first under the top-level list <paramref name="listKey"/>.</summary>
    public static string SetBlock(string text, string listKey, IEnumerable<IReadOnlyList<string>> items)
    {
        var lines = Lines(RemoveBlock(text));
        var entry = Read(lines).FirstOrDefault(e => e.Key == listKey);
        if (entry is null)
        {
            lines.Add(listKey + ":");
            entry = new Entry(lines.Count - 1, lines.Count - 1, listKey, "");
        }
        else if (Scalar(entry.Value) is "[]")
        {
            lines[entry.First] = listKey + ":";
        }
        else if (entry.Value.Trim().Length > 0 && !entry.Value.TrimStart().StartsWith('#'))
        {
            throw new ClientConfigException($"'{listKey}' is not a block list; edit it by hand.");
        }

        var indent = "  ";
        for (var i = entry.First + 1; i <= entry.Last; i++)
        {
            var t = lines[i].TrimStart();
            if (t.Length == 0 || t.StartsWith('#')) continue;
            if (t.StartsWith("- ") || t == "-") indent = lines[i][..(lines[i].Length - t.Length)];
            break;
        }

        var block = new List<string> { indent + BeginMarker };
        foreach (var item in items) block.AddRange(item.Select(l => indent + l));
        block.Add(indent + EndMarker);
        lines.InsertRange(entry.First + 1, block);
        return Join(lines, text);
    }

    public static string RemoveBlock(string text)
    {
        var lines = Lines(text);
        var (begin, end) = FindBlock(lines);
        if (begin < 0) return text;
        lines.RemoveRange(begin, end - begin + 1);
        return Join(lines, text);
    }

    /// <summary>A YAML double-quoted scalar.</summary>
    public static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>"x" / 'x' / x with any trailing comment removed.</summary>
    public static string Scalar(string raw)
    {
        var v = raw.Trim();
        if (v.StartsWith('"'))
        {
            var close = v.IndexOf('"', 1);
            while (close > 0 && v[close - 1] == '\\') close = v.IndexOf('"', close + 1);
            return close > 0 ? v[1..close].Replace("\\\"", "\"").Replace("\\\\", "\\") : v;
        }
        if (v.StartsWith('\''))
        {
            var close = v.IndexOf('\'', 1);
            return close > 0 ? v[1..close] : v;
        }
        var hash = v.IndexOf(" #", StringComparison.Ordinal);
        return (hash >= 0 ? v[..hash] : v).Trim();
    }

    // reading ----

    private static (int Begin, int End) FindBlock(List<string> lines)
    {
        var begin = lines.FindIndex(l => l.Trim() == BeginMarker);
        if (begin < 0) return (-1, -1);
        var end = lines.FindIndex(begin + 1, l => l.Trim() == EndMarker);
        if (end < 0) throw new ClientConfigException($"'{BeginMarker}' has no matching '{EndMarker}'.");
        return (begin, end);
    }

    private static List<string> Lines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines[^1] == "") lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static string Join(List<string> lines, string original)
    {
        var nl = original.Contains("\r\n") ? "\r\n" : "\n";
        var text = string.Join(nl, lines) + (lines.Count > 0 ? nl : "");
        Validate(text);
        return text;
    }

    /// <summary>Top-level keys with the lines that belong to them (indented lines and blank lines in between).</summary>
    private static List<Entry> Read(List<string> lines)
    {
        var entries = new List<Entry>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var indentLength = line.Length - line.TrimStart(' ', '\t').Length;
            if (line[..indentLength].Contains('\t')) throw Bad(i, "tab in indentation");
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith('#') || indentLength > 0) continue;
            if (t == "---") { if (entries.Count > 0) throw Bad(i, "more than one YAML document"); continue; }
            if (t.StartsWith("- ") || t == "-")
            {
                if (entries.Count == 0) throw Bad(i, "the file is a list, not a mapping");
                continue; // a list written at column 0 under the previous key
            }
            var m = TopKey().Match(line.TrimEnd());
            if (!m.Success) throw Bad(i, "expected 'key: value'");
            var key = m.Groups["key"].Value.Trim('"', '\'');
            if (entries.Any(e => e.Key == key)) throw Bad(i, $"key '{key}' is defined twice");
            var value = m.Groups["value"].Value;
            if (value.TrimStart().StartsWith('"') && Scalar(value) == value.Trim()) throw Bad(i, "unterminated string");

            var last = i;
            for (var j = i + 1; j < lines.Count; j++)
            {
                var next = lines[j];
                if (next.Trim().Length == 0 || next.TrimStart().StartsWith('#')) continue;
                if (next[0] == ' ' || next[0] == '\t' || next.StartsWith("- ") || next == "-") last = j;
                else break;
            }
            entries.Add(new Entry(i, last, key, value));
        }
        return entries;
    }

    private static ClientConfigException Bad(int line, string why) => new($"line {line + 1}: {why}");
}
