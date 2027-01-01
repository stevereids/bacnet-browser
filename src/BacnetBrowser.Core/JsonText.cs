using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BacnetBrowser.Core;

/// <summary>JSON laid out for people: anything short enough stays on one line.</summary>
internal static class JsonText
{
    private const int LineLength = 100;
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Format(JsonObject root)
    {
        var text = new StringBuilder();
        Write(text, root, 0, expand: true);
        return text.ToString();
    }

    private static void Write(StringBuilder text, JsonNode? node, int indent, bool expand = false)
    {
        var line = OneLine(node);
        if ((!expand && indent + line.Length <= LineLength) || node is not (JsonObject { Count: > 0 } or JsonArray { Count: > 0 }))
        {
            text.Append(line);
            return;
        }
        var inner = new string(' ', indent + 2);
        text.Append(node is JsonObject ? "{\n" : "[\n");
        var first = true;
        foreach (var (key, value) in node is JsonObject o ? o.Select(p => ((string?)p.Key, p.Value)) : ((JsonArray)node).Select(v => ((string?)null, v)))
        {
            if (!first) text.Append(",\n");
            first = false;
            text.Append(inner);
            if (key is not null) text.Append(Quote(key)).Append(": ");
            Write(text, value, indent + 2);
        }
        text.Append('\n').Append(' ', indent).Append(node is JsonObject ? '}' : ']');
    }

    private static string OneLine(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject { Count: 0 } => "{}",
        JsonArray { Count: 0 } => "[]",
        JsonObject o => "{ " + string.Join(", ", o.Select(p => $"{Quote(p.Key)}: {OneLine(p.Value)}")) + " }",
        JsonArray a => "[ " + string.Join(", ", a.Select(OneLine)) + " ]",
        _ => node.ToJsonString(Plain),
    };

    private static string Quote(string text) => JsonSerializer.Serialize(text, Plain);

    /// <exception cref="StructureException">The text is not valid JSON. The message says where.</exception>
    public static JsonDocument Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new StructureException("", "The text is empty. Use Revert to get it back");
        try
        {
            return JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, AllowDuplicateProperties = false });
        }
        catch (JsonException e)
        {
            // The parser's own message ends with its position, counted from zero. Ours starts with it, counted from one.
            var problem = e.Message.Split(" LineNumber:")[0].Split(" Path:")[0].TrimEnd('.')
                .Replace("Duplicate property", "Property").Replace(" encountered during deserialization", " is there twice");
            throw new StructureException(e.LineNumber is { } line ? $"Line {line + 1}" : "", problem);
        }
    }
}
