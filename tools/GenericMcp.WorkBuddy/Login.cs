using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

internal sealed record Ticket(string Access, string Refresh, DateTimeOffset Until);

internal sealed class Login(HttpClient http, ClientPolicy policy, string issuer)
{
    private readonly Uri authority = ValidateIssuer(issuer);
    private string Endpoint => issuer + "/protocol/openid-connect";

    private static Uri ValidateIssuer(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            url.HostNameType != UriHostNameType.Dns || url.Port == 0 || !url.IsWellFormedOriginalString() ||
            value != "https://" + url.Authority + url.AbsolutePath ||
            !Regex.IsMatch(url.AbsolutePath, @"\A/realms/[A-Za-z0-9_-]{1,128}\z"))
            throw new Rejected(400);
        return url;
    }
    private const string Redirect = "http://127.0.0.1:18763/callback";
    private readonly string origin = http.BaseAddress!.GetLeftPart(UriPartial.Authority);
    public ClientPolicy Policy => policy;

    private async Task<JsonElement?> Metadata(string path, CancellationToken cancel)
    {
        using var response = await http.GetAsync(path, cancel);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new Rejected(502);
        return await response.Content.ReadFromJsonAsync<JsonElement>(cancel);
    }

    internal async Task<string> Discover(CancellationToken cancel)
    {
        static bool Has(JsonElement doc, string key, string value) =>
            doc.GetProperty(key).EnumerateArray().Any(v => v.GetString() == value);

        var scopes = policy.Scopes.AsEnumerable();
        {
            const string path = "/.well-known/oauth-protected-resource/mcp";
            using var request = new HttpRequestMessage(HttpMethod.Get, "/mcp");
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            using var probe = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
            if (probe.StatusCode != HttpStatusCode.Unauthorized) throw new Rejected(502);
            var header = probe.Headers.WwwAuthenticate.ToString();
            if (header.Length != 0 && !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                throw new Rejected(502);
            if (header.Contains("resource_metadata", StringComparison.OrdinalIgnoreCase))
            {
                var matches = Regex.Matches(header, @"(?i)\bresource_metadata\s*=\s*""([^""]*)""");
                if (matches.Count != 1 || matches[0].Groups[1].Value != origin + path) throw new Rejected(502);
            }
            var doc = await Metadata(path, cancel) ?? throw new Rejected(502);
            scopes = scopes.Prepend("generic.read").Distinct();
            if (doc.GetProperty("resource").GetString() != origin + "/mcp" ||
                doc.GetProperty("authorization_servers").EnumerateArray().Single().GetString() != issuer ||
                scopes.Any(s => s != "openid" && !Has(doc, "scopes_supported", s))) throw new Rejected(502);
        }

        var identityOrigin = authority.GetLeftPart(UriPartial.Authority);
        string[] paths = [identityOrigin + "/.well-known/oauth-authorization-server" + authority.AbsolutePath,
            identityOrigin + "/.well-known/openid-configuration" + authority.AbsolutePath,
            issuer + "/.well-known/openid-configuration"];
        foreach (var path in paths)
        {
            if (await Metadata(path, cancel) is not { } doc) continue;
            if (doc.GetProperty("issuer").GetString() != issuer ||
                doc.GetProperty("authorization_endpoint").GetString() != Endpoint + "/auth" ||
                doc.GetProperty("token_endpoint").GetString() != Endpoint + "/token" ||
                !Has(doc, "code_challenge_methods_supported", "S256") ||
                !Has(doc, "response_types_supported", "code")) throw new Rejected(502);
            return string.Join(' ', scopes);
        }
        throw new Rejected(502);
    }

    public async Task<Ticket> Browser(CancellationToken cancel, Func<Uri, Uri, Task>? launch = null)
    {
        var scopes = await Discover(cancel);
        var state = Loopback.Random();
        var verifier = Loopback.Random();
        var query = new Dictionary<string, string?>
        {
            ["client_id"]="desktop", ["redirect_uri"]=Redirect, ["response_type"]="code",
            ["scope"]=scopes, ["state"]=state, ["code_challenge_method"]="S256",
            ["code_challenge"]=WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
        };
        query["resource"] = origin + "/mcp";
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var callback = Loopback.Listen(launch == null ? 18763 : 0);
        callback.Run(async context =>
        {
            var req = context.Request;
            var q = req.Query;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (req.Method != "GET" || req.Host.Value != $"127.0.0.1:{context.Connection.LocalPort}" || req.Path.Value != "/callback" ||
                q["state"].Count != 1 || q["state"] != state ||
                q["iss"].Count != 1 || q["iss"] != issuer)
            {
                context.Response.StatusCode = 400;
                return;
            }
            if (q.ContainsKey("error") || q["code"].Count != 1 || string.IsNullOrEmpty(q["code"]))
                result.TrySetCanceled();
            else result.TrySetResult(q["code"].ToString());
            await context.Response.WriteAsync("Close this page and return to WorkBuddy.");
        });
        await callback.StartAsync(cancel);
        string code;
        try
        {
            var url = new Uri(QueryHelpers.AddQueryString(Endpoint + "/auth", query));
            if (launch != null)
                await launch(url, new Uri(callback.Urls.Single() + "/callback"));
            else
                Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            code = await result.Task.WaitAsync(TimeSpan.FromMinutes(10), cancel);
        }
        finally { await callback.StopAsync(); }
        return await Exchange(new() { ["grant_type"]="authorization_code", ["redirect_uri"]=Redirect,
            ["code"]=code, ["code_verifier"]=verifier }, cancel);
    }

    public async Task<Ticket> Exchange(Dictionary<string,string> fields, CancellationToken cancel)
    {
        fields["client_id"] = "desktop";
        fields["resource"] = origin + "/mcp";
        using var response = await http.PostAsync(Endpoint + "/token", new FormUrlEncodedContent(fields), cancel);
        response.EnsureSuccessStatusCode();
        var doc = await response.Content.ReadFromJsonAsync<JsonElement>(cancel);
        var access = doc.GetProperty("access_token").GetString();
        var refresh = doc.GetProperty("refresh_token").GetString();
        var lifetime = doc.GetProperty("expires_in").GetInt32();
        if (string.IsNullOrEmpty(access) || string.IsNullOrEmpty(refresh) || lifetime <= 0) throw new Rejected(401);
        return new Ticket(access, refresh, DateTimeOffset.UtcNow.AddSeconds(lifetime));
    }

    public async Task<HttpResponseMessage> Send(Ticket ticket, string method, string? body, string? id, string? version, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), "/mcp");
        request.Headers.Authorization = new("Bearer", ticket.Access);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (id != null) request.Headers.Add("Mcp-Session-Id", id);
        if (version != null) request.Headers.Add("MCP-Protocol-Version", version);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
    }

    public async Task Bind(Ticket ticket, CancellationToken cancel)
    {
        var probe = JsonSerializer.Serialize(new { jsonrpc="2.0", id=1, method="initialize",
            @params=new { protocolVersion="2025-06-18", capabilities=new {}, clientInfo=new { name="workbuddy-login", version="1" } } });
        using var check = await Send(ticket, "POST", probe, null, null, cancel);
        if (check.StatusCode == HttpStatusCode.OK)
        {
            using var end = await Send(ticket, "DELETE", null, check.Headers.GetValues("Mcp-Session-Id").Single(), "2025-06-18", cancel);
            return;
        }
        if (check.StatusCode != HttpStatusCode.Forbidden || check.Headers.WwwAuthenticate.ToString().Contains("insufficient_scope"))
            throw new Rejected((int)check.StatusCode);
        Console.Write($"Supabase 邮箱（绑定到 {origin}）: ");
        var email = Console.ReadLine();
        Console.Write("Supabase 密码: ");
        var password = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Escape) throw new OperationCanceledException();
            if (key.Key == ConsoleKey.Backspace && password.Length > 0) password.Length--;
            else if (!char.IsControl(key.KeyChar)) password.Append(key.KeyChar);
        }
        Console.WriteLine();
        using var link = new HttpRequestMessage(HttpMethod.Post, "/link")
            { Content = JsonContent.Create(new { email, password = password.ToString() }) };
        password.Clear();
        link.Headers.Authorization = new("Bearer", ticket.Access);
        using var response = await http.SendAsync(link, cancel);
        if (response.StatusCode != HttpStatusCode.NoContent) throw new Rejected(403);
    }
}
