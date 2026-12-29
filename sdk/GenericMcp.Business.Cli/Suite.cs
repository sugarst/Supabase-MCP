using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

// The approved base owns both locks, the host wiring and all tests. An R may edit none of them.
internal sealed record Suite(string Service, string Scope, Binding[] Tools)
{
    internal const string SpecVersion = "1.2";
    private static readonly string Release = typeof(Suite).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public static Suite Load(string box, JsonSerializerOptions options, Work task)
    {
        var spec = JsonSerializer.Deserialize<WorkloadSpec>(File.ReadAllBytes(Path.Combine(box,"spec.lock.json")),options);
        var suite = JsonSerializer.Deserialize<Suite>(File.ReadAllBytes(Path.Combine(box,"capabilities.lock.json")),options);
        if (spec == null || spec.SpecVersion != SpecVersion || spec.Hosting != Release ||
            spec.Sdk != Release || spec.Verifier != Release || string.IsNullOrWhiteSpace(spec.Contract) ||
            suite == null || suite.Service != task.Service || suite.Scope != task.Service+".check" ||
            suite.Tools is not ([not null] or [not null, not null]) ||
            suite.Tools.Select(t => t.Name).Distinct().Count() != suite.Tools.Length ||
            suite.Tools.Select(t => t.From).Distinct(StringComparer.OrdinalIgnoreCase).Count() != suite.Tools.Length ||
            suite.Tools.Any(t => !Regex.IsMatch(t.Name, @"\A[a-z][a-z0-9_]{0,63}\z") || t.Name.Contains("__") ||
                t.DeadlineMs != 6000 || t.Columns.GetValueOrDefault("id") != "uuid" ||
                t.Columns.Any(p => !Regex.IsMatch(p.Key, @"\A[a-z][a-z0-9_]{0,62}\z") ||
                    p.Key != "id" && p.Value is not ("integer" or "numeric" or "text")) ||
                t.Parameters.ContainsKey(t.From) || t.Parameters.Any(p =>
                    !Regex.IsMatch(p.Key, @"\A[a-z][a-zA-Z0-9]{0,63}\z") || p.Value is not ("int32" or "string?")) ||
                t.Output.Any(k => k is "result" or "traceId" || !Regex.IsMatch(k, @"\A[a-z][a-zA-Z0-9]{0,63}\z")) ||
                t.Output.Distinct().Count() != t.Output.Length ||
                t.Results.Length is < 2 or > 8 || t.Results.Distinct().Count() != t.Results.Length ||
                !t.Results.Any(r => r is "not_visible" or "not_found_or_not_visible") || t.Results.Any(label =>
                    !Regex.IsMatch(label, @"\A[a-z][a-z0-9_]{0,62}\z")) ||
                !Regex.IsMatch(t.From, @"\A[A-Za-z][A-Za-z0-9_]{0,63}\z") ||
                !Regex.IsMatch(t.Target, @"\Aget_[a-z][a-z0-9_]*\z") || !t.ReadOnly || t.MaxCalls != 1 || t.To != "id"))
            throw new InvalidDataException("AI006: invalid workload locks");
        return suite;
    }

    public Binding Selected(Work task)
    {
        var tool = Tools.SingleOrDefault(t => Service+"__"+t.Name == task.Tool);
        if (tool == null || new Capability(tool.Target,tool.From,tool.To,tool.MaxCalls) != task.Capabilities.Single())
            throw new InvalidDataException("AI006: task does not match the selected tool's binding");
        return tool;
    }

    public void Verify(JsonElement sdk)
    {
        var workload = sdk.GetProperty("workload");
        var samples = sdk.GetProperty("samples");
        var tools = sdk.GetProperty("tools").EnumerateArray().ToArray();
        if (workload.GetProperty("service").GetString() != Service || workload.GetProperty("scope").GetString() != Scope ||
            samples.EnumerateObject().Count() != Tools.Length || tools.Length != Tools.Length)
            throw new InvalidDataException("AI004: SDK workload or tool count differs");
        foreach (var t in Tools)
        {
            var matches = tools.Where(x => x.GetProperty("name").GetString() == t.Name).ToArray();
            if (matches.Length != 1 || !samples.TryGetProperty(t.Name,out var sample))
                throw new InvalidDataException("AI004: SDK tool set differs");
            var schema = matches[0].GetProperty("inputSchema");
            var lookup = sample.GetProperty("lookup");
            var args = lookup.GetProperty("arguments");
            var properties = schema.GetProperty("properties");
            var input = sample.GetProperty("arguments");
            var columns = sample.GetProperty("columns");
            if (columns.EnumerateObject().Count() != t.Columns.Count ||
                columns.EnumerateObject().Any(p => t.Columns.GetValueOrDefault(p.Name) != p.Value.GetString()))
                throw new InvalidDataException("AI004: SDK projection differs for "+t.Name);
            using var result = JsonDocument.Parse(sample.GetProperty("text").GetString()!,
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (!t.Results.Contains(result.RootElement.GetProperty("result").GetString()) ||
                !result.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet().SetEquals(
                    t.Output.Concat(["result", "traceId"])) ||
                t.Output.Any(k => result.RootElement.GetProperty(k).ValueKind != JsonValueKind.Array))
                throw new InvalidDataException("AI004: result outside approved contract");
            var required = t.Parameters.Where(p => p.Value == "int32").Select(p => p.Key).Append(t.From).ToHashSet();
            foreach (var (name, type) in t.Parameters)
            {
                if (!properties.TryGetProperty(name, out var param) ||
                    (type == "int32" ? param.GetProperty("type").GetString() != "integer" ||
                        !input.TryGetProperty(name, out var number) || !number.TryGetInt32(out _) :
                        !param.GetProperty("type").EnumerateArray().Select(p => p.GetString()).SequenceEqual(["string","null"]) ||
                        input.TryGetProperty(name, out var text) && text.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
                    throw new InvalidDataException("AI004: SDK input differs for "+t.Name);
            }
            if (!matches[0].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean() ||
                schema.GetProperty("type").GetString() != "object" || properties.EnumerateObject().Count() != 1 + t.Parameters.Count ||
                !properties.TryGetProperty(t.From,out var prop) || prop.GetProperty("type").GetString() != "string" ||
                prop.GetProperty("format").GetString() != "uuid" ||
                !required.SetEquals(schema.GetProperty("required").EnumerateArray().Select(p => p.GetString()!)) ||
                lookup.GetProperty("name").GetString() != t.Target || args.EnumerateObject().Count() != 1 ||
                input.EnumerateObject().Any(p => p.Name != t.From && !t.Parameters.ContainsKey(p.Name)) ||
                !input.TryGetProperty(t.From,out var value) ||
                !value.TryGetGuid(out var id) || id == Guid.Empty || !args.TryGetProperty(t.To,out var to) || id != to.GetGuid())
                throw new InvalidDataException("AI004: SDK binding differs for "+t.Name);
        }
    }
}

internal sealed record Binding(string Name, string From, string Target, string To, int MaxCalls, bool ReadOnly,
    Dictionary<string,string> Columns, Dictionary<string,string> Parameters, string[] Output, string[] Results, int DeadlineMs);
internal sealed record WorkloadSpec(string SpecVersion, string Sdk, string Hosting, string Verifier, string Contract);
