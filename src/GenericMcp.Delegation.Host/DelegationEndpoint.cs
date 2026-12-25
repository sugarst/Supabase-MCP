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
        return async context =>
        {
            var begin = Stopwatch.GetTimestamp();
            var req = context.Request;
            var res = context.Response;
            var redeem = context.Connection.LocalPort == 8080;
            var operation = redeem ? "redeem" : req.Path == "/link" ? "link" : "entry";
            using var span = Instrumentation.Traces.StartActivity(operation);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;
            try
            {
                if (!redeem && req.Method == "GET" && req.Path == "/healthz")
                {
                    if (cfg.Guarded) Require(app.Services.GetRequiredService<IdentityGuard>().Ready, 503);
                    var vault = app.Services.GetRequiredService<Vault>();
                    await app.Services.GetRequiredService<State>().Check("keys", new { ids = vault.KeyIds }, ct, 503);
                    res.StatusCode = 204;
                    return;
                }
                Require(!req.QueryString.HasValue && (redeem ? req.Path.Value is "/mcp" or "/generic" :
                    req.Path.Value is "/mcp" or "/link" or "/session"), 404);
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
                    Require(header.StartsWith("Bearer ", StringComparison.Ordinal), 401);
                    var token = header[7..];
                    var user = await auth.Inspect(token, ct);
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
                    var (session, data, accountId) = await service.Current(user, null, ct);
                    directorySubject = accountId;
                    if (cfg.Guarded)
                    {
                        var store = app.Services.GetRequiredService<State>();
                        recheck = async (upstream, cancel) =>
                        {
                            if (upstream)
                            {
                                var current = await auth.Inspect(token, cancel);
                                Require(current.LoginKey == user.LoginKey);
                            }
                            Require(user.Exp > auth.Now && (await store.Get(user, cancel)).Id == session.Id);
                        };
                    }
                    message.Headers.Authorization = new("Bearer", token);
                    foreach (var key in new[] { "mcp-session-id", "last-event-id" })
                        if (req.Headers.TryGetValue(key, out var values)) message.Headers.TryAddWithoutValidation(key, values.ToArray());
                    if (req.Method == "POST")
                        decision = await service.Issue(req, message, body, user, token, session, data, accountId, ct);
                }
                using var timing = new Instrumentation.Timing(redeem ? "generic" : "gateway");
                using var client = http.CreateClient("upstream");
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
                res.StatusCode = (int)response.StatusCode;
                res.ContentType = response.Content.Headers.ContentType?.ToString();
                foreach (var key in new[] { "mcp-session-id", "mcp-protocol-version", "www-authenticate", "retry-after", "cache-control" })
                    if (response.Headers.TryGetValues(key, out var v)) res.Headers[key] = v.ToArray();
                if (!redeem && cfg.Enforce && body.Text("method") == "tools/list")
                {
                    if (!response.IsSuccessStatusCode) return;
                    var filtered = await CatalogResponse.Filter(response.Content, body, decision!, ct);
                    if (cfg.Governed)
                    {
                        var authz = app.Services.GetRequiredService<ReleaseAuthorization>();
                        var latest = await authz.CurrentStatus(directorySubject!, ct);
                        Require(latest!.Epoch == decision!.Epoch);
                    }
                    if (recheck != null) await recheck(false, ct);
                    res.Headers.CacheControl = "no-store";
                    await res.Body.WriteAsync(filtered, ct);
                    return;
                }
                if (recheck != null && response.IsSuccessStatusCode) await recheck(false, ct);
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
                    res.StatusCode = status;
                }
                app.Logger.LogWarning("Delegation {Operation} rejected {Status} ({Category})",
                    operation, status, error.GetType().Name);
            }
            finally
            {
                Duration.Record(Stopwatch.GetElapsedTime(begin).TotalMilliseconds,
                    new("operation", operation), new("status", res.StatusCode));
            }
        };
    }
}
