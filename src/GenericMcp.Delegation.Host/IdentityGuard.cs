using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using static GenericMcp.Delegation.Rejected;

namespace GenericMcp.Delegation;

internal interface IIdentityGuard
{
    Task CheckReady(CancellationToken ct);
    Task Check(Login login, CancellationToken ct);
}

// A successful introspection only describes the current instant. Keycloak admin events
// supply the history needed to distinguish a fresh login from a restored old session.
internal sealed partial class IdentityGuard(Settings cfg, State state, IHttpClientFactory http, TimeProvider clock)
    : BackgroundService, IIdentityGuard
{
    private readonly SemaphoreSlim gate = new(1);
    private string? credential;
    private long renewAt;
    private long lastSync;
    public Task CheckReady(CancellationToken ct)
    {
        Require(Ready, 503);
        return Task.CompletedTask;
    }

    public bool Ready => Volatile.Read(ref lastSync) > Now - 60;
    private long Now => clock.GetUtcNow().ToUnixTimeSeconds();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex LocalId();

    internal static string AdminRoot(string issuer)
    {
        var uri = new Uri(issuer);
        int index = issuer.LastIndexOf("/realms/", StringComparison.Ordinal);
        if (uri.Scheme != "https" || uri.Query + uri.Fragment + uri.UserInfo != "" ||
            index < 8 || !LocalId().IsMatch(issuer[(index + 8)..]))
            throw new InvalidOperationException("Expected an HTTPS realm issuer.");
        return issuer[..index] + "/admin" + issuer[index..];
    }

    private async Task<string> Reader(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (credential != null && renewAt > Now) return credential;
            using var client = http.CreateClient("identity");
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = cfg.Required("EVENTS_CLIENT"), ["client_secret"] = cfg.Required("EVENTS_SECRET"),
                ["grant_type"] = "client_credentials"
            });
            using var result = await client.PostAsync(cfg.KeycloakEndpoint + "/protocol/openid-connect/token", form, ct);
            Require(result.IsSuccessStatusCode, 503);
            var data = await result.Content.ReadFromJsonAsync<JsonElement>(ct);
            var token = data.Text("access_token");
            Require(!string.IsNullOrEmpty(token), 503);
            renewAt = Now + Math.Clamp(data.Field("expires_in").GetInt32() - 15, 0, 120);
            return credential = token!;
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> Read(string path, CancellationToken ct)
    {
        using var client = http.CreateClient("identity");
        using var request = new HttpRequestMessage(HttpMethod.Get, AdminRoot(cfg.KeycloakEndpoint) + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await Reader(ct));
        using var response = await client.SendAsync(request, ct);
        Require(response.IsSuccessStatusCode, 503);
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private async Task<Dictionary<string,long>> Changes(string? subject, CancellationToken ct)
    {
        var settings = await Read("/events/config", ct);
        Require(settings.Field("adminEventsEnabled").ValueKind == JsonValueKind.True &&
                settings.Field("adminEventsDetailsEnabled").ValueKind == JsonValueKind.False, 503);
        const string path = "/admin-events?resourceTypes=USER&operationTypes=UPDATE&operationTypes=DELETE&direction=desc";
        if (subject != null) Require(LocalId().IsMatch(subject), 403);
        var filter = subject == null ? "&max=100" : "&max=1&resourcePath=users%2F" + subject;
        var events = await Read(path + filter, ct);
        var result = new Dictionary<string,long>(StringComparer.Ordinal);
        foreach (var item in events.EnumerateArray())
        {
            var resource = item.Text("resourcePath") ?? "";
            Require(resource.StartsWith("users/", StringComparison.Ordinal) && LocalId().IsMatch(resource[6..]) &&
                item.Text("operationType") is "UPDATE" or "DELETE" && item.Text("resourceType") == "USER", 503);
            var id = resource[6..];
            Require(subject == null || id == subject, 503);
            var ms = item.Field("time").GetInt64();
            Require(ms > 0 && ms <= (Now + 30) * 1000, 503);
            result[id] = Math.Max(ms, result.GetValueOrDefault(id));
        }
        return result;
    }

    public async Task Check(Login login, CancellationToken ct)
    {
        Require(login.AuthTime > 0 && login.AuthTime <= Now + 5);
        var changes = await Changes(login.Subject, ct);
        // The DB rechecks the fence at link time. Attempts made before an event cannot
        // create a replacement binding by finishing a slow Supabase request afterwards.
        var revision = await state.Execute<long?>("observe", new {
            login.Principal, login.AuthTime, eventMs = changes.GetValueOrDefault(login.Subject)
        }, ct);
        Require(revision.HasValue);
    }

    internal async Task Reconcile(CancellationToken ct)
    {
        foreach (var (subject, eventMs) in await Changes(null, ct))
            await state.Execute<long?>("observe", new {
                principal = Vault.Key(cfg.Issuer, subject, cfg.DataIssuer), eventMs
            }, ct);
        Volatile.Write(ref lastSync, Now);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Reconcile(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception) { Failures.Add(1); }
            await Task.Delay(TimeSpan.FromSeconds(15), clock, stoppingToken);
        }
    }

    private static readonly System.Diagnostics.Metrics.Counter<long> Failures =
        Instrumentation.Metrics.CreateCounter<long>("mcp.delegation.reconciliation.failures");
}
