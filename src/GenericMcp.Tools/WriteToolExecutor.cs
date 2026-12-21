using System.Globalization;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using GenericMcp.Core.Confirmation;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GenericMcp.Tools;

/// <summary>
/// 按表写工具（insert_/update_/delete_）的统一执行器：实现 MRTR（Multi Round-Trip Requests）确认流。
/// <para>
/// 第一轮调用不执行任何写操作，而是抛出 <see cref="InputRequiredException"/>，由客户端把
/// "<c>toolName</c> + 参数"的确认请求展示给用户；用户确认后客户端重试同一调用并回传
/// <c>requestState</c>（绑定用户/工具/参数/租户的 HMAC 令牌）与 <c>inputResponses</c>（确认结果）。
/// 服务端验签、验过期、验绑定、一次性消费通过后才真正执行，并把确认流水号写入审计。
/// </para>
/// <para>
/// 客户端或协议不支持 MRTR（2026-07-28 起）时直接拒绝执行，绝不静默放行。
/// </para>
/// </summary>
public sealed class WriteToolExecutor(
    IConfirmationService confirmation,
    ToolGuard guard,
    ISchemaIntrospector introspector,
    IOptions<FeatureOptions> features)
{
    /// <summary>elicitation 请求在 inputRequests / inputResponses 中的键。</summary>
    internal const string ElicitationKey = "confirm";

    /// <summary>处理一次写工具调用（含首轮确认请求与重试执行）。</summary>
    public Task<string> ExecuteAsync(
        McpServer server,
        RequestContext<CallToolRequestParams> context,
        AuthenticatedPrincipal principal,
        string tableName,
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        Func<CancellationToken, Task<string>> action,
        CancellationToken ct = default) =>
        ExecuteCoreAsync(
            server.IsMrtrSupported,
            context.Params.RequestState,
            context.Params.InputResponses,
            principal,
            tableName,
            toolName,
            arguments,
            action,
            ct);

    internal async Task<string> ExecuteCoreAsync(
        bool mrtrSupported,
        string? requestState,
        IDictionary<string, InputResponse>? inputResponses,
        AuthenticatedPrincipal principal,
        string tableName,
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        Func<CancellationToken, Task<string>> action,
        CancellationToken ct = default)
    {
        if (!features.Value.Crud.Write)
        {
            throw new InvalidOperationException("写工具已关闭（Features:Crud:Write=false）。");
        }

        var table = await introspector.DescribeTableAsync(tableName, ct);
        if (table is null || !table.AllowWrite)
        {
            throw new InvalidOperationException(
                $"表 {tableName} 未开启写权限（mcp_exposed_tables.allow_write=false）或不在白名单内，已拒绝执行。");
        }

        var parameters = JsonSerializer.Serialize(arguments);
        var summary = string.Join(", ", arguments.Select(kv => $"{kv.Key}={FormatValue(kv.Value)}"));

        if (requestState is null)
        {
            if (!mrtrSupported)
            {
                throw new InvalidOperationException(
                    "该写操作需要用户确认（MRTR），当前客户端/协议版本不支持（需要 MCP 2026-07-28 或以上）；已拒绝执行。");
            }

            var token = confirmation.CreateToken(principal.UserId, toolName, parameters, principal.TenantId);
            var request = InputRequest.ForElicitation(new ElicitRequestParams
            {
                Message = $"确认执行写操作 {toolName}（表 {tableName}）？参数：{summary}。确认后将立即生效，可能无法撤销。",
                Mode = "form",
                RequestedSchema = new ElicitRequestParams.RequestSchema
                {
                    Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                    {
                        ["confirm"] = new ElicitRequestParams.BooleanSchema
                        {
                            Type = "boolean",
                            Title = "确认执行",
                            Description = "勾选后表示同意执行本次写操作；取消勾选或拒绝则不会执行。",
                            Default = true,
                        },
                    },
                    Required = ["confirm"],
                },
            });

            throw new InputRequiredException(
                new Dictionary<string, InputRequest> { [ElicitationKey] = request },
                token);
        }

        var elicitation = ReadElicitation(inputResponses);
        if (elicitation is null || !elicitation.IsAccepted || IsExplicitlyDeclined(elicitation))
        {
            return await RejectAsync(principal, toolName, summary, "用户未确认操作，已取消。", ct);
        }

        var verdict = confirmation.ValidateAndConsume(
            requestState,
            principal.UserId,
            toolName,
            parameters,
            principal.TenantId);

        if (!verdict.IsValid)
        {
            return await RejectAsync(
                principal,
                toolName,
                summary,
                $"确认校验失败：{verdict.Reason}。",
                ct);
        }

        return await guard.RunAsync(
            toolName,
            principal,
            summary,
            rateLimited: true,
            action: action,
            ct: ct,
            confirmationId: verdict.ConfirmationId);
    }

    private async Task<string> RejectAsync(
        AuthenticatedPrincipal principal,
        string toolName,
        string summary,
        string reason,
        CancellationToken ct) =>
        await guard.RunAsync(
            toolName,
            principal,
            summary,
            rateLimited: false,
            action: _ => Task.FromException<string>(new InvalidOperationException(reason)),
            ct: ct);

    private static ElicitResult? ReadElicitation(IDictionary<string, InputResponse>? inputResponses)
    {
        if (inputResponses is null || inputResponses.Count == 0)
        {
            return null;
        }

        var response = inputResponses.TryGetValue(ElicitationKey, out var exact)
            ? exact
            : inputResponses.Values.FirstOrDefault();

        if (response is null)
        {
            return null;
        }

        try
        {
            return response.Deserialize(InputResponse.ElicitResultJsonTypeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsExplicitlyDeclined(ElicitResult elicitation) =>
        elicitation.Content is { } content
        && content.TryGetValue("confirm", out var confirm)
        && confirm.ValueKind == JsonValueKind.False;

    private static string FormatValue(object? value) => value switch
    {
        null => "null",
        string s => JsonSerializer.Serialize(s),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };
}
