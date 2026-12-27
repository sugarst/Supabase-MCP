using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;

// Only the published registry v1 schema is supported. Revisit the keyword set on a schema change.
internal static class Registry
{
    internal static void Validate(JsonObject registry)
    {
        const string file="catalog/registry.schema.json";
        var bytes=File.ReadAllBytes(file);
        Require(Catalog.Hash(bytes)=="0a1a65c01ed71840258ac2bc39779616a1e63609040884bcdca1d0e4a6d3f735","unexpected registry schema");
        var root=Parse(System.Text.Encoding.UTF8.GetString(bytes));
        Require(Accepts(root,root,registry),"invalid frozen registry");
    }

    internal static bool Accepts(JsonObject root,JsonNode schema,JsonNode? value)
    {
        if (schema is JsonValue flag) return flag.GetValue<bool>();
        bool Check(JsonNode rule,JsonNode? item)=>Accepts(root,rule,item);
        if (schema["$ref"] is JsonNode reference)
            return Check(root["$defs"]![reference.GetValue<string>().Split('/')[^1]]!,value);
        if (schema["anyOf"] is JsonArray union && !union.Any(option=>Check(option!,value))) return false;
        if (schema["enum"] is JsonArray choices && !choices.Any(item=>JsonNode.DeepEquals(item,value))) return false;
        if (schema.AsObject().ContainsKey("const") && !JsonNode.DeepEquals(schema["const"],value)) return false;
        var type=value?.GetValueKind() switch
        {
            null => "null", JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Array => "array", JsonValueKind.Object => "object", JsonValueKind.Number => "number",
            JsonValueKind.String => "string", _ => throw new InvalidDataException("unrecognized JSON type")
        };
        if (schema["type"] is JsonArray alternatives && !alternatives.Any(t=>t!.GetValue<string>()==type)) return false;
        if (schema["type"] is JsonValue required && required.GetValue<string>()!=type) return false;
        if (value is JsonObject obj)
        {
            if (schema["required"] is JsonArray keys && keys.Any(k=>!obj.ContainsKey(k!.GetValue<string>()))) return false;
            foreach (var (name,child) in obj)
            {
                if (schema["propertyNames"] is JsonNode names && !Check(names,name)) return false;
                var rule=schema["properties"]?[name] ?? schema["additionalProperties"];
                if (rule!=null && !Check(rule,child)) return false;
            }
        }
        if (value is JsonArray list)
        {
            if (list.Count < (schema["minItems"]?.GetValue<int>()??0) ||
                list.Count > (schema["maxItems"]?.GetValue<int>()??int.MaxValue)) return false;
            for (var index=0;index<list.Count;index++)
            {
                var rule=schema["prefixItems"] is JsonArray tuple && index<tuple.Count ? tuple[index] : schema["items"];
                if (rule!=null && !Check(rule,list[index])) return false;
            }
        }
        if (type=="number" && !double.IsFinite(value!.GetValue<double>())) return false;
        if (type!="string") return true;
        var text=value!.GetValue<string>();
        return text.Length >= (schema["minLength"]?.GetValue<int>()??0) &&
            (schema["pattern"]==null || Regex.IsMatch(text,schema.Text("pattern").Replace("$",@"\z"),
                RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1)));
    }
}
