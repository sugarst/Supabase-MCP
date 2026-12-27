using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed class Bridge(Login login, Ticket initial, TimeProvider clock)
{
    private sealed class Session(string remote, string version, string init, int generation)
    {
        public readonly SemaphoreSlim Gate = new(1);
        public string Remote = remote;
        public readonly string Version = version;
        public readonly string Initialize = init;
        public int Generation = generation;
    }

    private readonly Dictionary<string, Session> sessions = new();
    private readonly SemaphoreSlim rotate = new(1);
    private readonly long start = clock.GetTimestamp();
    private long last = clock.GetTimestamp();
    private Ticket? current = initial;
    private int generation;
    public string Key { get; } = Loopback.Random();
    public bool Expired => Volatile.Read(ref current) == null ||
        clock.GetElapsedTime(Interlocked.Read(ref last)) >= TimeSpan.FromMinutes(30) ||
        clock.GetElapsedTime(start) >= TimeSpan.FromHours(8);

    private void Close()
    {
        lock (sessions) { current = null; sessions.Clear(); }
    }

    private async Task<(Ticket, int)> Active(CancellationToken cancel)
    {
        await rotate.WaitAsync(cancel);
        try
        {
            if (Expired) throw new Rejected(401);
            var ticket = current!;
            if (ticket.Until - clock.GetUtcNow() <= TimeSpan.FromSeconds(75))
            {
                try
                {
                    var next = await login.Exchange(new() { ["grant_type"]="refresh_token", ["refresh_token"]=ticket.Refresh }, cancel);
                    lock (sessions)
                    {
                        if (Expired) throw new Rejected(401);
                        ticket = current = next;
                        generation++;
                    }
                }
                catch { Close(); throw new Rejected(401); }
            }
            return (ticket, generation);
        }
        finally { rotate.Release(); }
    }

    private static async Task<(string Id, string Version, string Body)> Initialized(HttpResponseMessage response, CancellationToken cancel)
    {
        if (!response.IsSuccessStatusCode) throw new Rejected((int)response.StatusCode);
        var id = response.Headers.GetValues("Mcp-Session-Id").Single();
        await response.Content.LoadIntoBufferAsync(131072, cancel);
        var body = await response.Content.ReadAsStringAsync(cancel);
        var data = Regex.Match(body, @"(?m)^data:[ \t]*(.+)$");
        var version = JsonSerializer.Deserialize<JsonElement>(data.Success ? data.Groups[1].Value : body)
            .GetProperty("result").GetProperty("protocolVersion").GetString();
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(version)) throw new Rejected(502);
        return (id, version, body);
    }

    private async Task Reconnect(Session session, Ticket ticket, int epoch, CancellationToken cancel)
    {
        using var init = await login.Send(ticket, "POST", session.Initialize, null, null, cancel);
        var (id, version, _) = await Initialized(init, cancel);
        if (version != session.Version) throw new Rejected(502);
        using var ready = await login.Send(ticket, "POST", """{"jsonrpc":"2.0","method":"notifications/initialized"}""", id, version, cancel);
        if (!ready.IsSuccessStatusCode) throw new Rejected((int)ready.StatusCode);
        session.Remote = id;
        session.Generation = epoch;
    }

    public async Task Handle(HttpContext context)
    {
        var req = context.Request;
        var res = context.Response;
        res.Headers.CacheControl = "no-store";
        var host = "127.0.0.1:" + context.Connection.LocalPort;
        try
        {
            if (req.Path.Value != "/mcp" || req.QueryString.HasValue || req.Host.Value != host) throw new Rejected(404);
            if (req.Headers.ContainsKey("Origin") && req.Headers.Origin != "http://" + host) throw new Rejected(403);
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(req.Headers.Authorization.ToString()),
                Encoding.UTF8.GetBytes("Bearer " + Key))) throw new Rejected(401);
            if (req.Method is not ("POST" or "GET" or "DELETE")) throw new Rejected(405);
            if (Expired) throw new Rejected(401);
            string? body = null, method = null, tool = null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            var cancel = deadline.Token;
            if (req.Method == "POST")
            {
                if (!string.Equals(req.ContentType?.Split(';')[0], "application/json", StringComparison.OrdinalIgnoreCase))
                    throw new Rejected(415);
                try
                {
                    var rpc = await JsonSerializer.DeserializeAsync<JsonElement>(req.Body,
                        new JsonSerializerOptions { AllowDuplicateProperties = false }, cancel);
                    if (rpc.GetProperty("jsonrpc").GetString() != "2.0") throw new Rejected(400);
                    method = rpc.GetProperty("method").GetString();
                    if (method == "tools/call")
                    {
                        tool = rpc.GetProperty("params").GetProperty("name").GetString();
                        if (!login.Policy.Tools.Contains(tool)) throw new Rejected(403);
                    }
                    else if (method is not ("initialize" or "notifications/initialized" or "ping" or "tools/list"))
                        throw new Rejected(403);
                    body = rpc.GetRawText();
                }
                catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
                { throw new Rejected(400); }
            }

            var key = req.Headers["Mcp-Session-Id"].ToString();
            Session? session = null;
            if (method != "initialize")
            {
                lock (sessions)
                    if (!sessions.TryGetValue(key, out session)) throw new Rejected(404);
                if (req.Headers.ContainsKey("MCP-Protocol-Version") && req.Headers["MCP-Protocol-Version"] != session.Version)
                    throw new Rejected(400);
            }

            // Serialize reconnects for a session, but release before streaming the response body.
            if (session != null) await session.Gate.WaitAsync(cancel);
            HttpResponseMessage upstream;
            int epoch;
            try
            {
                if (session != null) lock (sessions) if (!sessions.ContainsKey(key)) throw new Rejected(404);
                var active = await Active(cancel);
                epoch = active.Item2;
                Task<HttpResponseMessage> Send() => login.Send(active.Item1, req.Method, body, session?.Remote, session?.Version, cancel);
                if (session != null && session.Generation != epoch && req.Method != "DELETE")
                    await Reconnect(session, active.Item1, epoch, cancel);
                upstream = await Send();
                if (session != null && req.Method == "POST" && upstream.StatusCode == HttpStatusCode.NotFound
                    && (tool == null || login.Policy.RetryOnSession404.Contains(tool)))
                {
                    upstream.Dispose();
                    await Reconnect(session, active.Item1, epoch, cancel);
                    upstream = await Send();
                }
                if (upstream.StatusCode == HttpStatusCode.Unauthorized) Close();
                if (req.Method == "DELETE") lock (sessions) sessions.Remove(key);
            }
            catch (Rejected error) when (error.Status == 401) { Close(); throw; }
            finally { session?.Gate.Release(); }

            using (upstream)
            {
                res.StatusCode = (int)upstream.StatusCode;
                foreach (var name in new[] { "Retry-After", "WWW-Authenticate" })
                    if (upstream.Headers.TryGetValues(name, out var values)) res.Headers[name] = values.ToArray();
                res.ContentType = upstream.Content.Headers.ContentType?.ToString();
                if (upstream.IsSuccessStatusCode) Interlocked.Exchange(ref last, clock.GetTimestamp());
                if (method == "initialize" && upstream.IsSuccessStatusCode)
                {
                    var (remote, version, text) = await Initialized(upstream, cancel);
                    var local = Loopback.Random();
                    lock (sessions)
                    {
                        if (Expired) throw new Rejected(401);
                        if (sessions.Count >= 16) sessions.Remove(sessions.Keys.First());
                        sessions.Add(local, new Session(remote, version, body!, epoch));
                    }
                    res.Headers["Mcp-Session-Id"] = local;
                    await res.WriteAsync(text, cancel);
                }
                else await upstream.Content.CopyToAsync(res.Body, cancel);
            }
        }
        catch (Exception e)
        {
            if (res.HasStarted) { context.Abort(); return; }
            res.Clear();
            res.Headers.CacheControl = "no-store";
            res.StatusCode = e switch { Rejected failure => failure.Status, BadHttpRequestException bad => bad.StatusCode, _ => 502 };
        }
    }
}
