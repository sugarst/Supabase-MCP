using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using static GenericMcp.Delegation.Rejected;

namespace GenericMcp.Delegation;

internal static class DelegationEndpoint
{
    private static readonly System.Diagnostics.Metrics.Histogram<double> Duration =
        Instrumentation.Metrics.CreateHistogram<double>("mcp.delegation.duration", "ms");

    // Keep one copy operation. A quiet stream must also notice a committed block.
    internal static async Task Monitor(Func<CancellationToken, Task> copy, Func<CancellationToken, Task> verify,
        TimeSpan interval, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var transfer = copy(stop.Token);
        try
        {
            while (!transfer.IsCompleted)
            {
                if (await Task.WhenAny(transfer, Task.Delay(interval, stop.Token)) == transfer) break;
                ct.ThrowIfCancellationRequested();
                await verify(ct);
            }
            await transfer;
        }
        finally
        {
            await stop.CancelAsync();
            if (!transfer.IsCompletedSuccessfully)
            {
                // Observe cancellation of the copy without masking the revocation failure.
                try { await transfer; } catch (Exception) { }
            }
        }
    }

    internal static RequestDelegate Create(WebApplication app)
    {
        var cfg = app.Services.GetRequiredService<Settings>();
        var service = app.Services.GetRequiredService<Delegation>();
        var auth = app.Services.GetRequiredService<Identity>();
        var http = app.Services.GetRequiredService<IHttpClientFactory>();
        var signer = app.Services.GetRequiredService<GatewayTokens>();
        return async context =>
        {
            var begin = Stopwatch.GetTimestamp();
            var req = context.Request;
            var res = context.Response;
            var redeem = context.Connection.LocalPort == 8080;
            var portal = !redeem && cfg.Portal && DeveloperPortal.Route(req.Path);
            var operation = portal ? "portal" : redeem ? "redeem" : req.Path == "/link" ? "link" : "entry";
            using var span = Instrumentation.Traces.StartActivity(operation);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;
            Guid? reservation = null;
            Guid? reservedSession = null;
            try
            {
                if (!redeem && cfg.Native && cfg.Rules.Length > 0 && req.Method == "GET" &&
                    req.Path == "/internal/workload/jwks" && !req.QueryString.HasValue)
                {
                    await res.WriteAsJsonAsync(app.Services.GetRequiredService<WorkloadTokens>().Jwks, ct);
                    return;
                }
                if (!redeem && req.Method == "GET" && req.Path == "/healthz")
                {
                    await app.Services.GetRequiredService<IIdentityGuard>().CheckReady(ct);
                    var vault = app.Services.GetRequiredService<Vault>();
                    await app.Services.GetRequiredService<State>().Check("keys", new { ids = vault.KeyIds }, ct, 503);
                    if (cfg.Personal)
                    {
                        var keys = app.Services.GetRequiredService<PersonalKeys>();
                        await app.Services.GetRequiredService<State>().Check("pat_keys", new { ids = keys.Ids }, ct, 503);
                        if (cfg.Portal) await app.Services.GetRequiredService<State>().Check("portal_keys", new { ids = vault.KeyIds }, ct, 503);
                    }
                    res.StatusCode = 204;
                    return;
                }
                if (cfg.Discovery && !redeem && req.Path.Value == OAuthDiscovery.Path)
                {
                    Require(req.Method == "GET", 405);
                    Require(!req.QueryString.HasValue, 404);
                    await OAuthDiscovery.Metadata(res, cfg, ct);
                    return;
                }
                if (cfg.Discovery && !redeem && req.Path.Value == "/mcp" && !req.QueryString.HasValue &&
                    req.Method is "GET" or "POST" or "DELETE")
                    Require(req.Headers.Authorization.Count > 0, 401);
                if (portal)
                {
                    await app.Services.GetRequiredService<DeveloperPortal>().Handle(context, ct);
                    return;
                }
                var control = !redeem && cfg.Personal && req.Path.StartsWithSegments("/console/api", StringComparison.Ordinal)
                    && req.Path.Value!.Length > "/console/api/".Length;
                Require(!req.QueryString.HasValue && (redeem ? req.Path.Value is "/mcp" or "/generic" :
                    control || req.Path.Value is "/mcp" or "/link" or "/session"), 404);
                Require(redeem ? req.Method == "POST" : req.Method is "POST" or "GET" or "DELETE", 405);
                Require(!req.Headers.ContainsKey("Content-Encoding"), 400);
                if (!redeem) Require(!req.Headers.Keys.Any(h => h.StartsWith("x-", StringComparison.OrdinalIgnoreCase)), 400);
                using var buffer = new MemoryStream();
                await req.Body.CopyToAsync(buffer, ct);
                var bytes = buffer.ToArray();
                JsonElement body;
                try
                {
                    body = req.Method == "POST" ? JsonSerializer.Deserialize<JsonElement>(bytes,
                        new JsonSerializerOptions { AllowDuplicateProperties = false }) : default;
                }
                catch (JsonException) { throw new Rejected(400); }
                using var message = new HttpRequestMessage(new HttpMethod(req.Method), cfg.Required(redeem ? "GENERIC" : "GATEWAY"));
                if (req.Method == "POST")
                {
                    message.Content = new ByteArrayContent(bytes);
                    message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                }
                foreach (var key in new[] { "accept", "mcp-method", "mcp-name", "mcp-protocol-version" })
                    if (req.Headers.TryGetValue(key, out var values)) message.Headers.TryAddWithoutValidation(key, values.ToArray());

                PersonalRuntime.Connection? personal = null;
                PersonalRuntime? runtime = null;
                var handle = req.Headers["mcp-session-id"].ToString();
                bool initializing = false;
                Decision? decision = null;
                string? directorySubject = null;
                Func<bool, CancellationToken, Task>? recheck = null;
                if (redeem)
                {
                    var peer = context.Connection.ClientCertificate?.GetNameInfo(X509NameType.DnsName, false);
                    var (token, readOnly, restriction) = await service.Redeem(req, body, peer ?? "", ct);
                    message.Headers.Authorization = new("Bearer", token);
                    // This header can only narrow the Supabase principal. Never copy it from ingress.
                    if (readOnly) message.Headers.Add("X-Mcp-Read-Only", "true");
                    if (restriction != null)
                    {
                        var bound = new { restriction, bodySha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
                        message.Headers.Add("X-Mcp-Context", Convert.ToBase64String(
                            JsonSerializer.SerializeToUtf8Bytes(bound, ReleasePolicy.Json)));
                    }
                }
                else
                {
                    var header = req.Headers.Authorization.ToString();
                    Require(req.Headers.Authorization.Count == 1 && !header.Contains(',') &&
                        header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase), 401);
                    var token = header[7..];
                    if (req.Path == "/mcp" && req.Method == "POST") reservation = Guid.NewGuid();
                    Login user;
                    if (token.StartsWith("mcp_pat_", StringComparison.OrdinalIgnoreCase))
                    {
                        Require(cfg.AcceptPat && req.Path == "/mcp", 401);
                        Require(!req.Headers.ContainsKey("last-event-id") && req.Headers["mcp-session-id"].Count <= 1, 400);
                        initializing = req.Method == "POST" && body.Text("method") == "initialize";
                        Require(initializing ? !req.Headers.ContainsKey("mcp-session-id") : handle.Length != 0, 404);
                        runtime = app.Services.GetRequiredService<PersonalRuntime>();
                        personal = await runtime.Connect(token, reservation, ct);
                        reservedSession = personal.Session.Id;
                        token = personal.Access;
                        user = personal.Login;
                        if (!initializing)
                        {
                            var upstream = await runtime.Resolve(personal, handle, ct);
                            if (req.Method == "DELETE")
                            {
                                Require(await runtime.Drop(personal, handle, ct), 404);
                                res.StatusCode = 204;
                                return;
                            }
                            message.Headers.Add("mcp-session-id", upstream);
                        }
                    }
                    else
                    {
                        Require(!handle.StartsWith(PersonalRuntime.Prefix, StringComparison.Ordinal), 404);
                        user = await auth.Inspect(token, ct, management: control);
                    }
                    if (cfg.Native)
                    {
                        Require(req.Path != "/link", 404);
                        if (personal == null && req.Path != "/session")
                            await service.EnsureNativeSession(user, ct);
                    }
                    if (control)
                    {
                        await app.Services.GetRequiredService<PersonalManagement>().Handle(context, user, body, ct);
                        return;
                    }
                    if (req.Path == "/session")
                    {
                        Require(req.Method == "DELETE", 405);
                        await service.Logout(user, ct);
                        res.StatusCode = 204;
                        return;
                    }
                    if (req.Path == "/link")
                    {
                        if (req.Method == "DELETE") await service.Unlink(user, ct);
                        else
                        {
                            Require(req.Method == "POST" && req.HasJsonContentType(), 400);
                            await service.Link(user, body, ct);
                        }
                        res.StatusCode = 204;
                        return;
                    }
                    var (session, data, accountId) = personal == null ? await service.Begin(user, reservation, ct) :
                        (personal.Session, personal.Data, personal.AccountId);
                    reservedSession = session.Id;
                    directorySubject = accountId;
                    {
                        var store = app.Services.GetRequiredService<State>();
                        recheck = async (upstream, cancel) =>
                        {
                            // Native sessions have no background event feed. Check again before
                            // committing a response, including buffered tools/list results.
                            if (upstream || cfg.Native)
                            {
                                if (personal == null)
                                    Require((await auth.Inspect(token, cancel)).LoginKey == user.LoginKey);
                                else
                                {
                                    var live = await auth.InspectDelegated(token, user.Principal, cancel);
                                    Require(live.Has("offline_access") && (live.NativeData?.Actor ??
                                        (await auth.Account(data.Access, cancel)).Actor) == session.Actor);
                                    if (!initializing) await runtime!.Resolve(personal, handle, cancel);
                                }
                            }
                            Require(user.Exp > auth.Now && (await store.Get(user, cancel)).Id == session.Id);
                        };
                    }
                    if (personal == null)
                        foreach (var key in new[] { "mcp-session-id", "last-event-id" })
                            if (req.Headers.TryGetValue(key, out var values)) message.Headers.TryAddWithoutValidation(key, values.ToArray());
                    if (req.Method == "POST")
                        decision = await service.Issue(req, message, body, user, token, session, data, accountId, reservation!.Value, ct);
                    message.Headers.Authorization = new("Bearer", signer.Issue(user, decision, auth.Now));
                }
                using var timing = new Instrumentation.Timing(redeem ? "generic" : "gateway");
                using var client = http.CreateClient("upstream");
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!redeem && response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    throw new Rejected(502);
                res.StatusCode = (int)response.StatusCode;
                res.ContentType = response.Content.Headers.ContentType?.ToString();
                foreach (var key in new[] { "mcp-session-id", "mcp-protocol-version", "www-authenticate", "retry-after", "cache-control" })
                    if ((personal == null || key != "mcp-session-id") && key != "www-authenticate"
                        && response.Headers.TryGetValues(key, out var v))
                        res.Headers[key] = v.ToArray();
                if (personal != null)
                {
                    res.Headers.CacheControl = "no-store";
                    if (initializing && response.IsSuccessStatusCode)
                    {
                        Require(response.Headers.TryGetValues("mcp-session-id", out var ids), 502);
                        res.Headers["mcp-session-id"] = await runtime!.Save(personal, ids!.Single(), ct);
                    }
                    else if (response.StatusCode == System.Net.HttpStatusCode.NotFound && !initializing)
                        await runtime!.Drop(personal, handle, ct);
                }
                async Task CheckVersion()
                {
                    if (decision?.Epoch is not { } epoch) return;
                    var authz = app.Services.GetRequiredService<ReleaseAuthorization>();
                    var latest = await authz.CurrentStatus(directorySubject!, ct);
                    Require(latest.Epoch == epoch);
                }
                if (!redeem && body.Text("method") == "tools/list")
                {
                    if (!response.IsSuccessStatusCode) return;
                    var filtered = await CatalogResponse.Filter(response.Content, body, decision!, ct);
                    await CheckVersion();
                    if (recheck != null) await recheck(false, ct);
                    res.Headers.CacheControl = "no-store";
                    await res.Body.WriteAsync(filtered, ct);
                    return;
                }
                if (recheck != null && response.IsSuccessStatusCode) await recheck(false, ct);
                if (response.IsSuccessStatusCode) await CheckVersion();
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                if (recheck != null && response.IsSuccessStatusCode)
                    await Monitor(cancel => response.Content.CopyToAsync(res.Body, cancel),
                        cancel => recheck(true, cancel), TimeSpan.FromSeconds(10), ct);
                else await response.Content.CopyToAsync(res.Body, ct);
            }
            catch (Exception error)
            {
                var status = error switch
                {
                    Rejected r => r.Status,
                    HttpRequestException => 503,
                    BadHttpRequestException bad => bad.StatusCode,
                    _ => 503
                };
                if (res.HasStarted) context.Abort();
                else
                {
                    res.Clear();
                    if (portal) DeveloperPortal.Headers(res);
                    res.StatusCode = status;
                    if (cfg.Discovery && !redeem && req.Path.Value == "/mcp")
                        OAuthDiscovery.Challenge(res, cfg, (error as Rejected)?.RequiredScope, req.Headers.Authorization.Count > 0);
                }
                app.Logger.LogWarning("Delegation {Operation} rejected {Status} ({Category})",
                    operation, status, error.GetType().Name);
            }
            finally
            {
                if (reservation != null && reservedSession != null)
                {
                    // Cleanup is independent of client cancellation. A crashed replica
                    // cannot block refresh indefinitely: the database bounds the hold.
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try
                    {
                        await app.Services.GetRequiredService<State>().Try("finish",
                            new { reservation, id = reservedSession }, cleanup.Token);
                    }
                    catch (Exception ex)
                    {
                        app.Logger.LogWarning("Reservation cleanup deferred ({Category})", ex.GetType().Name);
                    }
                }
                Duration.Record(Stopwatch.GetElapsedTime(begin).TotalMilliseconds,
                    new("operation", operation), new("status", res.StatusCode));
            }
        };
    }
}
