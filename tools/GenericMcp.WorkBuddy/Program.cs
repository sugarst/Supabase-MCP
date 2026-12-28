using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

if (args is ["--help"] or ["-h"])
{
    Console.WriteLine("GenericMcp.WorkBuddy -Origin https://host[:port] -Issuer https://sso.example.org/realms/team");
    return 0;
}

try
{
    var policy = ClientPolicy.Load(AppContext.BaseDirectory);
    if (args is ["--check-policy"])
    {
        Console.WriteLine($"Policy verified: {policy.ReleaseId} ({policy.Tools.Length} tools)");
        return 0;
    }
    if (args is not ["-Origin", _, "-Issuer", _] ||
        !Uri.TryCreate(args[1], UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
        "https://" + uri.Authority != args[1] || uri.UserInfo != "" || !uri.IsWellFormedOriginalString())
        throw new Rejected(400);
    if (Console.IsOutputRedirected || Console.IsInputRedirected)
        throw new InvalidOperationException("Interactive terminal required.");

    using var http = new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10)
    }) { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 131072 };
    var auth = new Login(http, policy, args[3]);
    await using var local = Loopback.Listen(18764);
    using var quit = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Cancel(); };
    Bridge? relay = null;
    local.Run(ctx => relay == null ? Task.FromResult(ctx.Response.StatusCode = 503) : relay.Handle(ctx));
    await local.StartAsync(quit.Token);
    try
    {
        var credentials = await auth.Browser(quit.Token);
        await auth.Bind(credentials, quit.Token);
        var bridge = new Bridge(auth, credentials, TimeProvider.System);
        relay = bridge;
        Console.WriteLine("WorkBuddy · Streamable HTTP     http://127.0.0.1:18764/mcp");
        Console.WriteLine("Bearer Token（仅本机有效）");
        Console.WriteLine(bridge.Key);
        Console.WriteLine("保留此窗口。按 Ctrl+C 退出，空闲 30 分钟或累计 8 小时后重新登录。");
        while (!bridge.Expired && !quit.IsCancellationRequested)
            await Task.Delay(1000, quit.Token);
    }
    finally { await local.StopAsync(); }
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(e switch
    {
        OperationCanceledException => "已取消或登录超时。",
        Rejected { Status: 403 } => "权限不足或绑定失败。请核对授权范围和已有绑定。",
        Rejected { Status: 400 } => "请使用 -Origin 指定 MCP 的 HTTPS 源站，使用 -Issuer 指定受信的 Keycloak HTTPS 地址及 /realms/<realm>。",
        _ => "启动或登录失败，请核对发布包、终端、证书、登录配置和本机端口。"
    });
    return 1;
}

internal sealed class Rejected(int status) : Exception
{
    public int Status { get; } = status;
}

internal static class Loopback
{
    public static string Random() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static WebApplication Listen(int port)
    {
        // Never load application settings or request logging for the callback containing a code.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = 65536;
        });
        builder.Logging.ClearProviders();
        builder.Services.AddRoutingCore();
        return builder.Build();
    }
}

internal sealed record ClientPolicy(string ReleaseId, string[] Scopes, string[] Tools, string[] RetryOnSession404)
{
    public static ClientPolicy Load(string directory)
    {
        var bytes = File.ReadAllBytes(Path.Combine(directory, "workbuddy.json"));
        var document = File.ReadAllBytes(Path.Combine(directory, "manifest.json"));
        var pin = typeof(ClientPolicy).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>().Single(a => a.Key == "ApprovedManifest").Value;
        if (!string.Equals(pin, Convert.ToHexString(SHA256.HashData(document)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unapproved desktop release.");
        var manifest = JsonSerializer.Deserialize<JsonElement>(document, new JsonSerializerOptions { AllowDuplicateProperties = false });
        var hash = manifest.GetProperty("sha256").GetProperty("workbuddy.json").GetString();
        if (hash != Convert.ToHexStringLower(SHA256.HashData(bytes))) throw new InvalidDataException();
        return Parse(bytes, manifest.GetProperty("releaseId").GetString());
    }

    internal static ClientPolicy Parse(byte[] bytes, string? releaseId)
    {
        var policy = JsonSerializer.Deserialize<ClientPolicy>(bytes, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            AllowDuplicateProperties = false,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true
        }) ?? throw new InvalidDataException();
        if (string.IsNullOrWhiteSpace(policy.ReleaseId) || releaseId != policy.ReleaseId ||
            policy.Scopes.Any(scope => string.IsNullOrWhiteSpace(scope) || scope.Any(char.IsWhiteSpace)) ||
            policy.Scopes.Distinct().Count() != policy.Scopes.Length ||
            policy.RetryOnSession404.Distinct().Count() != policy.RetryOnSession404.Length ||
            !policy.Scopes.Contains("openid") || policy.Tools.Length == 0 || policy.Tools.Any(string.IsNullOrWhiteSpace) ||
            policy.Tools.Distinct().Count() != policy.Tools.Length || policy.RetryOnSession404.Except(policy.Tools).Any())
            throw new InvalidDataException();
        return policy;
    }
}
