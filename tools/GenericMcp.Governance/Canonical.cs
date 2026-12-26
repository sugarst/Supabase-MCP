using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

public static class Canonical
{
    public static JsonNode Decode(string json) =>
        JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })
        ?? throw new InvalidDataException("expected non-null JSON");
    public static JsonObject Parse(string json) => Decode(json).AsObject();

    public static JsonObject Read(string file) => Parse(File.ReadAllText(file));
    public static string Digest(JsonNode? value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Encode(value))));

    // Keep the existing compact JSON contract, including raw UTF-8, slashes and lowercase escapes.
    public static string Encode(JsonNode? value)
    {
        var output = new StringBuilder();
        void Quote(string text)
        {
            output.Append('"');
            foreach (var c in text)
            {
                switch (c)
                {
                    case '"': output.Append("\\\""); break;
                    case '\\': output.Append("\\\\"); break;
                    case '\b': output.Append("\\b"); break;
                    case '\f': output.Append("\\f"); break;
                    case '\n': output.Append("\\n"); break;
                    case '\r': output.Append("\\r"); break;
                    case '\t': output.Append("\\t"); break;
                    case < ' ': output.Append("\\u").Append(((int)c).ToString("x4")); break;
                    default: output.Append(c); break;
                }
            }
            output.Append('"');
        }
        void Visit(JsonNode? node)
        {
            switch (node)
            {
                case null: output.Append("null"); break;
                case JsonObject obj:
                    output.Append('{');
                    var first = true;
                    foreach (var pair in obj.OrderBy(x => x.Key, StringComparer.Ordinal))
                    {
                        if (!first) output.Append(',');
                        first = false;
                        Quote(pair.Key);
                        output.Append(':');
                        Visit(pair.Value);
                    }
                    output.Append('}');
                    break;
                case JsonArray array:
                    output.Append('[');
                    for (int i = 0; i < array.Count; i++)
                    {
                        if (i > 0) output.Append(',');
                        Visit(array[i]);
                    }
                    output.Append(']');
                    break;
                case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String:
                    Quote(scalar.GetValue<string>());
                    break;
                default: output.Append(node.ToJsonString()); break;
            }
        }
        Visit(value);
        return output.ToString();
    }

    public static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    public static JsonObject Obj(this JsonNode node, string key) => node[key]!.AsObject();
    public static string Text(this JsonNode node, string key) => node[key]!.GetValue<string>();
    public static int Number(this JsonNode node, string key) => node[key]!.GetValue<int>();
    public static IEnumerable<JsonObject> Items(this JsonNode node, string key) =>
        node[key] is JsonArray list ? list.Select(entry => entry!.AsObject()) : throw new InvalidDataException("expected array");
}
