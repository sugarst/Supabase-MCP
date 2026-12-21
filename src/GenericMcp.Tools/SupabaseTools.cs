using System.ComponentModel;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace GenericMcp.Tools;

/// <summary>
/// Supabase 专属组：Storage / Edge Functions / 用户目录。
/// <para>全部走官方包 API，不直连 PostgreSQL；用户态访问均以用户 JWT 进行。</para>
/// </summary>
[McpServerToolType]
public sealed class SupabaseTools(
    IStorageGateway storage,
    IFunctionsGateway functions,
    IUserDirectory userDirectory,
    ICurrentPrincipalAccessor principalAccessor,
    ToolGuard guard,
    IOptions<FeatureOptions> features)
{
    [McpServerTool]
    [Description("列出当前用户可见的 Storage bucket。")]
    public async Task<string> ListBuckets(CancellationToken ct = default)
    {
        var principal = await principalAccessor.GetRequiredAsync(ct);

        return await guard.RunAsync(
            toolName: "list_buckets",
            principal,
            parameters: null,
            rateLimited: false,
            action: async innerCt =>
            {
                var buckets = await storage.ListBucketsAsync(principal.RawToken, innerCt);
                return JsonSerializer.Serialize(buckets);
            },
            ct);
    }

    [McpServerTool]
    [Description("列出指定 bucket 下的文件对象。")]
    public async Task<string> ListFiles(
        [Description("bucket 名称")] string bucket,
        [Description("可选的路径前缀")] string? path = null,
        CancellationToken ct = default)
    {
        var principal = await principalAccessor.GetRequiredAsync(ct);

        return await guard.RunAsync(
            toolName: "list_files",
            principal,
            parameters: path is null ? bucket : $"{bucket}/{path}",
            rateLimited: false,
            action: async innerCt =>
            {
                var files = await storage.ListFilesAsync(bucket, path, principal.RawToken, innerCt);
                return JsonSerializer.Serialize(files);
            },
            ct);
    }

    [McpServerTool]
    [Description("调用 Supabase Edge Function 并返回响应正文。")]
    public async Task<string> InvokeFunction(
        [Description("Edge Function 名称")] string functionName,
        [Description("可选的 JSON 请求体")] string? jsonBody = null,
        CancellationToken ct = default)
    {
        var principal = await principalAccessor.GetRequiredAsync(ct);

        return await guard.RunAsync(
            toolName: "invoke_function",
            principal,
            parameters: functionName,
            rateLimited: true,
            action: innerCt => functions.InvokeAsync(functionName, jsonBody, principal.RawToken, innerCt),
            ct);
    }

    [McpServerTool]
    [Description("列出用户（管理员功能组，默认关闭）。" +
                 "Supabase 模式走 Gotrue Admin API，Keycloak 模式走 Keycloak Admin REST API。")]
    public async Task<string> AuthListUsers(
        [Description("最大返回条数")] int max = 50,
        CancellationToken ct = default)
    {
        if (!features.Value.AdminTools)
        {
            throw new InvalidOperationException("管理员功能组已关闭（Features:AdminTools=false）。");
        }

        if (max is <= 0 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(max), "max 必须在 1–500 之间。");
        }

        var principal = await principalAccessor.GetRequiredAsync(ct);

        return await guard.RunAsync(
            toolName: "auth_list_users",
            principal,
            parameters: $"max={max}",
            rateLimited: true,
            action: async innerCt =>
            {
                var users = await userDirectory.ListUsersAsync(max, innerCt);
                return JsonSerializer.Serialize(users);
            },
            ct);
    }
}
