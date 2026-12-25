using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace GenericMcp.Delegation;

internal sealed record DirectRead(string Tool, string Operation, string Resource, string[] Scopes, string? Key = null);
internal sealed record ReleasePolicy(string ReleaseId, string EntryScope, DirectRead[] Direct, Rule[] Rules,
    int Revision = 0, Dictionary<string, string[]>? Metadata = null)
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    internal static ReleasePolicy? Load(IConfiguration config)
    {
        var mode = config["CATALOG_MODE"];
        var file = config["CATALOG_FILE"];
        var digest = config["CATALOG_SHA256"];
        var approved = config["CATALOG_APPROVED_SHA256"];
        var endpoint = config["CAPABILITIES"];
        if (mode == null && file == null && digest == null && approved == null && endpoint == null) return null;
        if (mode is not ("shadow" or "enforce") || string.IsNullOrWhiteSpace(file) || digest == null ||
            config.GetValue<bool>("ENABLE_MRTR") || (mode == "enforce" && digest != approved) ||
            (mode == "shadow" && approved != null) ||
            !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo + uri.Query + uri.Fragment != "" || uri.AbsolutePath != "/internal/capabilities" ||
            !Uri.TryCreate(config["GENERIC"], UriKind.Absolute, out var backend) || uri.Host != backend.Host ||
            (mode == "enforce" && (uri.Authority != backend.Authority || backend.AbsolutePath != "/mcp")))
            throw new InvalidOperationException("Invalid catalog activation or capability endpoint.");
        var text = File.ReadAllText(file);
        if (Vault.Hash(text) != digest) throw new InvalidOperationException("Catalog digest mismatch.");
        var profile = JsonSerializer.Deserialize<ReleasePolicy>(text, Json)
            ?? throw new InvalidOperationException("Missing release policy.");
        profile.Validate();
        return profile;
    }

    internal void Validate()
    {
        if (!Regex.IsMatch(ReleaseId, @"^[a-zA-Z0-9][a-zA-Z0-9._-]{0,95}\z") ||
            EntryScope != "generic.read" || Direct.Length is 0 or > 128 ||
            Direct.Any(t => t == null || !Regex.IsMatch(t.Tool, @"^generic__[a-z][a-z0-9_]{0,63}\z") ||
                t.Operation is not ("metadata" or "row.get" or "row.list" or "row.count" or "row.export") ||
                (t.Operation == "metadata" ? t.Resource != "public" :
                    !Regex.IsMatch(t.Resource, @"^public\.[a-z][a-z0-9_]{0,62}\z")) ||
                (t.Operation == "row.get" ? !Regex.IsMatch(t.Key ?? "", @"^[a-zA-Z][a-zA-Z0-9_]{0,63}\z") : t.Key != null) ||
                !t.Scopes.Contains(EntryScope) || t.Scopes.Any(s => s == null || !Regex.IsMatch(s, @"^[a-z][a-z0-9]*\.[a-z]+\z")) ||
                t.Scopes.Distinct().Count() != t.Scopes.Length) ||
            Direct.Select(t => t.Tool).Distinct().Count() != Direct.Length ||
            Rules.Any(r => r == null) || Rules.Select(r => r.Tool).Distinct().Count() != Rules.Length)
            throw new InvalidOperationException("Invalid or duplicate release entry.");
        if (Revision < 0 || (Revision > 0 && Rules.Any(r => r.WorkloadKeyRef != r.Service.ToUpperInvariant() + "_WORKLOAD_KEY")) ||
            Metadata?.Any(m => !Regex.IsMatch(m.Key, @"^[a-z][a-z0-9_]{0,62}\z") ||
                m.Value == null || !m.Value.Contains(EntryScope) ||
                m.Value.Any(s => s == null || !Regex.IsMatch(s, @"^[a-z][a-z0-9]*\.[a-z]+\z")) ||
                Direct.Any(t => t.Resource == "public." + m.Key && m.Value.Except(t.Scopes).Any())) == true)
            throw new InvalidOperationException("Invalid policy revision or metadata scope.");
        foreach (var rule in Rules)
        {
            rule.Validate();
            var target = Direct.SingleOrDefault(t => t.Tool == "generic__" + rule.Target);
            var validTarget = rule.Table != null
                ? target?.Operation == "metadata" && rule.To == "tableName" && Metadata?.ContainsKey(rule.Table) == true
                : target?.Operation == "row.get" && target.Resource == "public." + rule.Target[4..] && rule.To == target.Key;
            if (!validTarget ||
                rule.WorkloadKeyRef == null || Rules.Any(r => r.Service == rule.Service &&
                    (r.Scope != rule.Scope || r.Audience != rule.Audience || r.WorkloadKeyRef != rule.WorkloadKeyRef)))
                throw new InvalidOperationException("Invalid nested read or ambiguous discovery ticket.");
        }
    }
}

internal sealed record CapabilityQuery(string ReleaseId, string Subject, string Kind, bool ReadOnly,
    string[] Tools, string[] Resources,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Epoch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Policy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Environment = null);
internal sealed record CatalogStatus(long Epoch, string[] Denied)
{
    internal bool Allows(string name) => !Denied.Contains("tool:" + name) &&
        !Denied.Contains("service:" + name.Split("__", StringSplitOptions.None)[0]);
}
internal sealed record CapabilityResponse(string ReleaseId, string[] Tools, string[] Resources);
internal sealed record Decision(HashSet<string> Tools, string[] Resources, long? Epoch = null)
{
    internal Decision Intersect(Grant grant) => new(Tools.Intersect(grant.Allowed ?? []).ToHashSet(StringComparer.Ordinal),
        Resources.Intersect(grant.Resources ?? []).ToArray(), Epoch);
}

// The candidate sees the verified Supabase subject, never the Keycloak token or browser-supplied claims.
internal sealed class ReleaseAuthorization(Settings cfg, State state, IHttpClientFactory clients, ILogger<ReleaseAuthorization> logger)
{
    private static readonly System.Diagnostics.Metrics.Counter<long> Comparisons =
        Instrumentation.Metrics.CreateCounter<long>("mcp.delegation.policy.comparisons");

    internal async Task<CatalogStatus?> CurrentStatus(string subject, CancellationToken ct)
    {
        if (!cfg.Governed) return null;
        var status = await state.Execute<CatalogStatus>("catalog", new
        {
            environment = cfg.EnvironmentName, policy = cfg.ActiveDigest, projection = cfg.Projection,
            subject = Vault.Hash(subject.ToLowerInvariant())
        }, ct);
        if (status is not { Epoch: > 0, Denied: not null }) throw new Rejected(503);
        if (status.Denied.Contains("subject") || status.Denied.Contains("service:generic"))
            throw new Rejected();
        return status;
    }

    internal async Task<Decision?> Evaluate(Login user, string subject, string access, string stage,
        string? requested, Rule? nested, CancellationToken ct)
    {
        var policy = cfg.Candidate;
        if (policy == null) return null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(cfg.Enforce ? 3 : 1));
            var status = await CurrentStatus(subject, deadline.Token);
            bool Visible(string resource) => status?.Denied.Contains("resource:" + resource) != true;
            var candidates = policy.Direct.Where(t => t.Scopes.All(user.Has) &&
                Visible(t.Resource) && status?.Allows(t.Tool) != false &&
                (nested == null || t.Tool == "generic__" + nested.Target)).ToArray();
            var tools = candidates.Select(t => t.Tool).ToArray();
            var metadata = (policy.Metadata ?? []).Where(m => m.Value.All(user.Has) && Visible("public." + m.Key) &&
                (nested == null || nested.Table == m.Key)).Select(m => "public." + m.Key);
            var resources = candidates.Select(t => t.Resource).Where(r => r != "public")
                .Union(metadata, StringComparer.Ordinal).ToArray();
            var query = new CapabilityQuery(policy.ReleaseId, subject, nested == null ? "direct" : "nested", true, tools, resources,
                status?.Epoch, cfg.Governed ? cfg.ActiveDigest : null, cfg.Governed ? nested?.Tool : null, cfg.EnvironmentName);
            var result = nested != null && (tools.Length == 0 || resources.Length != 1)
                ? new Decision([], []) : await Query(query, access, deadline.Token);
            foreach (var rule in policy.Rules)
                if (status?.Allows(rule.Tool) != false && rule.Allows(user) && result.Tools.Contains("generic__" + rule.Target) &&
                    (rule.Table == null || result.Resources.Contains("public." + rule.Table)))
                    result.Tools.Add(rule.Tool);

            if (cfg.Discovery && stage == "issue" && requested != null)
                OAuthDiscovery.CheckScope(policy, user, requested, status, result);
            if (cfg.Enforce) return result with { Epoch = status?.Epoch };
            var previous = Delegation.Reads.Select(t => "generic__" + t)
                .Concat(cfg.Rules.Where(r => r.Allows(user)).Select(r => r.Tool)).ToHashSet(StringComparer.Ordinal);
            if (requested != null)
            {
                Compare(stage, requested, previous.Contains(requested), result.Tools.Contains(requested));
            }
            else
                foreach (var name in previous.Union(result.Tools))
                    Compare(stage, name, previous.Contains(name), result.Tools.Contains(name));
        }
        catch (Rejected) when (cfg.Enforce) { throw; }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            if (cfg.Enforce) throw new Rejected(503);
            Record(stage, "unavailable", "unknown");
        }
        // Shadow decisions must never authorize, deny or enlarge a legacy grant.
        return null;
    }

    private void Compare(string stage, string name, bool legacy, bool candidate)
    {
        var outcome = legacy == candidate ? "same" : legacy ? "narrower" : "broader";
        Record(stage, outcome, legacy || candidate ? name : "unknown");
    }

    private void Record(string stage, string outcome, string name)
    {
        Comparisons.Add(1, new("stage", stage), new("outcome", outcome));
        if (outcome != "same")
            logger.LogWarning("Catalog {Release} {Stage} {Outcome} {Tool}", cfg.Candidate!.ReleaseId, stage, outcome, name);
    }

    private async Task<Decision> Query(CapabilityQuery query, string access, CancellationToken ct)
    {
        using var client = clients.CreateClient("upstream");
        using var request = new HttpRequestMessage(HttpMethod.Post, cfg.Capabilities);
        request.Headers.Authorization = new("Bearer", access);
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(query, ReleasePolicy.Json));
        request.Content.Headers.ContentType = new("application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new Rejected(503);
        await response.Content.LoadIntoBufferAsync(32768, ct);
        var data = await response.Content.ReadFromJsonAsync<CapabilityResponse>(ReleasePolicy.Json, ct);
        if (data == null || data.ReleaseId != query.ReleaseId ||
            data.Tools.Except(query.Tools).Any() || data.Resources.Except(query.Resources).Any() ||
            data.Tools.Distinct().Count() != data.Tools.Length || data.Resources.Distinct().Count() != data.Resources.Length)
            throw new Rejected(503);
        var approved = data.Tools.ToHashSet(StringComparer.Ordinal);
        foreach (var item in cfg.Candidate!.Direct)
            if (item.Resource != "public" && !data.Resources.Contains(item.Resource)) approved.Remove(item.Tool);
        return new(approved, data.Resources);
    }
}
