using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Solovix.Core.Connections;

/// <summary>
/// Edits a JSON or JSONC file (comments, trailing commas) in place: a value is replaced, inserted or
/// removed as text, so comments, key order and formatting elsewhere in the file stay as they were.
/// Every method takes the whole text and returns the new text; the result is always re-parsed.
/// </summary>
public static class JsoncText
{
    private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly JsonReaderOptions ReaderOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Parses the text (empty text is an empty object); throws <see cref="ClientConfigException"/> if it is not JSON/JSONC.</summary>
    public static JsonNode Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        try
        {
            return JsonNode.Parse(text, documentOptions: ReadOptions) ?? throw new ClientConfigException("File holds only null.");
        }
        catch (JsonException e)
        {
            throw new ClientConfigException(e.Message);
        }
    }

    /// <summary>The value at <paramref name="path"/> (object keys), or null if any part is missing.</summary>
    public static JsonNode? Get(JsonNode? root, params string[] path)
    {
        var node = root;
        foreach (var key in path)
        {
            if (node is not JsonObject obj || !obj.TryGetPropertyValue(key, out node)) return null;
        }
        return node;
    }

    public static string? GetString(JsonNode? root, params string[] path)
        => Get(root, path) is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>The value as compact JSON text (what the state file keeps to put it back later).</summary>
    public static string? Raw(JsonNode? node) => node?.ToJsonString(Compact);

    /// <summary>Sets <paramref name="path"/> to <paramref name="value"/>, creating missing parent objects.</summary>
    public static string Set(string text, string[] path, JsonNode value)
    {
        var bytes = Bytes(text);
        var root = Tree.Read(bytes);
        if (root.Kind != JsonTokenType.StartObject) throw new ClientConfigException("The file is not a JSON object.");

        var node = root;
        for (var i = 0; i < path.Length; i++)
        {
            var prop = node.Props!.LastOrDefault(p => p.Key == path[i]);
            if (prop is null)
            {
                // Build the rest of the path as one nested value and add it to this object.
                JsonNode rest = value.DeepClone();
                for (var j = path.Length - 1; j > i; j--) rest = new JsonObject { [path[j]] = rest };
                return Finish(InsertProperty(bytes, node, path[i], rest));
            }
            if (i == path.Length - 1) return Finish(Splice(bytes, prop.Value.Start, prop.Value.End, Format(value, IndentAt(bytes, prop.KeyStart), bytes)));
            if (prop.Value.Kind != JsonTokenType.StartObject) throw new ClientConfigException($"'{string.Join(".", path[..(i + 1)])}' is not an object.");
            node = prop.Value;
        }
        return text;
    }

    /// <summary>Removes the property at <paramref name="path"/>; unchanged text if it is not there.</summary>
    public static string Remove(string text, params string[] path)
    {
        var bytes = Bytes(text);
        var node = Tree.Read(bytes);
        for (var i = 0; i < path.Length; i++)
        {
            if (node.Kind != JsonTokenType.StartObject) return text;
            var index = node.Props!.FindLastIndex(p => p.Key == path[i]);
            if (index < 0) return text;
            if (i == path.Length - 1) return Finish(RemoveMember(bytes, node, index));
            node = node.Props[index].Value;
        }
        return text;
    }

    /// <summary>Index of the first element of the root array that matches, or -1.</summary>
    public static int FindElement(string text, Func<JsonNode?, bool> match)
    {
        if (Parse(text) is not JsonArray array) return -1;
        for (var i = 0; i < array.Count; i++)
        {
            if (match(array[i])) return i;
        }
        return -1;
    }

    /// <summary>Replaces element <paramref name="index"/> of the root array, or appends when index is -1.</summary>
    public static string SetElement(string text, int index, JsonNode value)
    {
        if (string.IsNullOrWhiteSpace(text)) text = "[]";
        var bytes = Bytes(text);
        var root = Tree.Read(bytes);
        if (root.Kind != JsonTokenType.StartArray) throw new ClientConfigException("The file is not a JSON array.");
        if (index >= 0)
        {
            var item = root.Items![index];
            return Finish(Splice(bytes, item.Start, item.End, Format(value, IndentAt(bytes, item.Start), bytes)));
        }
        return Finish(InsertMember(bytes, root, root.Items!.Select(i => (i.Start, i.End)).ToList(), m => Format(value, m, bytes)));
    }

    public static string RemoveElement(string text, int index)
    {
        var bytes = Bytes(text);
        var root = Tree.Read(bytes);
        if (root.Kind != JsonTokenType.StartArray || index < 0 || index >= root.Items!.Count) return text;
        return Finish(RemoveMember(bytes, root, index));
    }

    // editing ----

    private static byte[] InsertProperty(byte[] bytes, Tree obj, string key, JsonNode value)
        => InsertMember(bytes, obj, obj.Props!.Select(p => (p.KeyStart, p.Value.End)).ToList(),
            indent => JsonValue.Create(key).ToJsonString(Compact) + ": " + Format(value, indent, bytes));

    /// <summary>Adds a member after the last one (or into an empty container), on its own line.</summary>
    private static byte[] InsertMember(byte[] bytes, Tree container, List<(int Start, int End)> members, Func<string, string> member)
    {
        var nl = NewLine(bytes);
        if (members.Count == 0)
        {
            var outer = IndentAt(bytes, container.Start);
            var inner = outer + IndentUnit(bytes);
            return Splice(bytes, container.Start + 1, container.End - 1, nl + inner + member(inner) + nl + outer);
        }

        var last = members[^1];
        if (LineStart(bytes, container.Start) == LineStart(bytes, container.End - 1))
        {
            // A container written on one line stays on one line.
            return Splice(bytes, last.End, last.End, ", " + member(IndentAt(bytes, container.Start)));
        }
        var indent = IndentAt(bytes, last.Start);
        var text = member(indent);
        var lineEnd = LineEnd(bytes, last.End);
        var rest = Encoding.UTF8.GetString(bytes, last.End, lineEnd - last.End).Trim();
        var hasComma = rest.StartsWith(',');
        var restAfterComma = hasComma ? rest[1..].TrimStart() : rest;

        if (restAfterComma.Length == 0 || restAfterComma.StartsWith("//"))
        {
            // Put the new member on the next line, keeping a trailing comment with the member it belongs to.
            // A file that ends its last member with a comma gets one after the new member too.
            var withNew = Splice(bytes, lineEnd, lineEnd, nl + indent + text + (hasComma ? "," : ""));
            return hasComma ? withNew : Splice(withNew, last.End, last.End, ",");
        }
        return Splice(bytes, last.End, last.End, "," + nl + indent + text);
    }

    /// <summary>Removes member <paramref name="index"/> of an object or array with its comma (and its line, if it had one alone).</summary>
    private static byte[] RemoveMember(byte[] bytes, Tree container, int index)
    {
        var spans = container.Kind == JsonTokenType.StartObject
            ? container.Props!.Select(p => (Start: p.KeyStart, End: p.Value.End)).ToList()
            : container.Items!.Select(i => (i.Start, i.End)).ToList();
        var (start, end) = spans[index];

        var next = SkipSpace(bytes, end);
        if (next < bytes.Length && bytes[next] == (byte)',')
        {
            end = next + 1;
            while (end < bytes.Length && bytes[end] == (byte)' ') end++;
        }
        else if (index > 0 && Encoding.UTF8.GetString(bytes, spans[index - 1].End, start - spans[index - 1].End).Trim() == ",")
        {
            // Last member right after the previous one's comma: take the comma and the space with it.
            return Splice(bytes, spans[index - 1].End, end, "");
        }
        else if (index > 0)
        {
            // Last member with comments in between: drop only the comma that followed the previous one.
            var comma = SkipSpace(bytes, spans[index - 1].End);
            if (comma < start && bytes[comma] == (byte)',') bytes = Splice(bytes, comma, comma + 1, "");
            start--;
            end--;
        }

        // Take the whole line when the member stood on it alone (a comment at its end goes with it).
        var lineStart = LineStart(bytes, start);
        var lineEnd = LineEnd(bytes, end);
        var before = Encoding.UTF8.GetString(bytes, lineStart, start - lineStart);
        var after = Encoding.UTF8.GetString(bytes, end, lineEnd - end).Trim();
        if (before.Trim().Length == 0 && (after.Length == 0 || after.StartsWith("//")))
        {
            start = lineStart;
            end = lineEnd < bytes.Length ? NextLine(bytes, lineEnd) : lineEnd;
            if (end == bytes.Length && start > 0) start = PreviousLineEnd(bytes, start);
        }
        return Splice(bytes, start, end, "");
    }

    // formatting ----

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The value as indented JSON whose inner lines start at <paramref name="indent"/>.</summary>
    private static string Format(JsonNode value, string indent, byte[] file)
    {
        var unit = IndentUnit(file);
        var options = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
            IndentCharacter = unit[0],
            IndentSize = unit.Length,
            NewLine = NewLine(file)
        };
        var json = value.ToJsonString(options);
        return json.Replace(options.NewLine, options.NewLine + indent);
    }

    private static string IndentUnit(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        foreach (var line in text.Split('\n'))
        {
            var ws = line.Length - line.TrimStart(' ', '\t').Length;
            if (ws > 0 && ws < line.TrimEnd('\r').Length) return line[..ws].Contains('\t') ? "\t" : new string(' ', Math.Min(ws, 8));
        }
        return "  ";
    }

    private static string NewLine(byte[] bytes) => Array.IndexOf(bytes, (byte)'\r') >= 0 ? "\r\n" : "\n";

    private static string IndentAt(byte[] bytes, int pos)
    {
        var start = LineStart(bytes, pos);
        var i = start;
        while (i < pos && bytes[i] is (byte)' ' or (byte)'\t') i++;
        return Encoding.UTF8.GetString(bytes, start, i - start);
    }

    // bytes ----

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(text) ? "{}" : text);

    private static string Finish(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        Parse(text); // the edit must leave valid JSON(C)
        return text;
    }

    private static byte[] Splice(byte[] bytes, int start, int end, string insert)
    {
        var mid = Encoding.UTF8.GetBytes(insert);
        var result = new byte[start + mid.Length + bytes.Length - end];
        bytes.AsSpan(0, start).CopyTo(result);
        mid.CopyTo(result, start);
        bytes.AsSpan(end).CopyTo(result.AsSpan(start + mid.Length));
        return result;
    }

    /// <summary>First position at or after <paramref name="pos"/> that is not whitespace or a comment.</summary>
    private static int SkipSpace(byte[] b, int pos)
    {
        while (pos < b.Length)
        {
            if (b[pos] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') pos++;
            else if (b[pos] == (byte)'/' && pos + 1 < b.Length && b[pos + 1] == (byte)'/') pos = LineEnd(b, pos);
            else if (b[pos] == (byte)'/' && pos + 1 < b.Length && b[pos + 1] == (byte)'*')
            {
                var close = b.AsSpan(pos + 2).IndexOf("*/"u8);
                pos = close < 0 ? b.Length : pos + 2 + close + 2;
            }
            else break;
        }
        return pos;
    }

    private static int LineStart(byte[] b, int pos)
    {
        while (pos > 0 && b[pos - 1] != (byte)'\n') pos--;
        return pos;
    }

    /// <summary>Position of the line break (\r or \n) ending the line, or the end of the text.</summary>
    private static int LineEnd(byte[] b, int pos)
    {
        while (pos < b.Length && b[pos] is not ((byte)'\n' or (byte)'\r')) pos++;
        return pos;
    }

    private static int NextLine(byte[] b, int lineEnd)
    {
        if (lineEnd < b.Length && b[lineEnd] == (byte)'\r') lineEnd++;
        if (lineEnd < b.Length && b[lineEnd] == (byte)'\n') lineEnd++;
        return lineEnd;
    }

    private static int PreviousLineEnd(byte[] b, int lineStart)
    {
        var p = lineStart;
        if (p > 0 && b[p - 1] == (byte)'\n') p--;
        if (p > 0 && b[p - 1] == (byte)'\r') p--;
        return p;
    }

    /// <summary>Byte spans of every value in the document (from the JSON reader's token positions).</summary>
    private sealed class Tree
    {
        public JsonTokenType Kind;
        public int Start, End;
        public List<Prop>? Props;
        public List<Tree>? Items;

        public sealed record Prop(string Key, int KeyStart, Tree Value);

        public static Tree Read(byte[] bytes)
        {
            try
            {
                var reader = new Utf8JsonReader(bytes, ReaderOptions);
                if (!reader.Read()) throw new ClientConfigException("The file is empty.");
                var tree = ReadValue(ref reader);
                if (reader.Read()) throw new ClientConfigException("Unexpected data after the JSON value.");
                return tree;
            }
            catch (JsonException e)
            {
                throw new ClientConfigException(e.Message);
            }
        }

        private static Tree ReadValue(ref Utf8JsonReader r)
        {
            var node = new Tree { Kind = r.TokenType, Start = (int)r.TokenStartIndex };
            if (r.TokenType == JsonTokenType.StartObject)
            {
                node.Props = [];
                while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
                {
                    var key = r.GetString()!;
                    var keyStart = (int)r.TokenStartIndex;
                    r.Read();
                    node.Props.Add(new Prop(key, keyStart, ReadValue(ref r)));
                }
            }
            else if (r.TokenType == JsonTokenType.StartArray)
            {
                node.Items = [];
                while (r.Read() && r.TokenType != JsonTokenType.EndArray) node.Items.Add(ReadValue(ref r));
            }
            node.End = (int)r.BytesConsumed;
            return node;
        }
    }
}

/// <summary>A tool's config file could not be read or changed safely; nothing was written.</summary>
public sealed class ClientConfigException(string message) : Exception(message);
