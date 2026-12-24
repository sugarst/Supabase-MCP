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
    IOptions<FeatureOptions> features,
    IPostgrestGateway? gateway = null)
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

        if (principal.IsReadOnly) throw new InvalidOperationException("只读身份不能执行写操作。");
        if (!mrtrSupported)
        {
            throw new InvalidOperationException("当前客户端/协议版本不支持 MRTR，已拒绝执行。");
        }

        async Task<bool> CheckTableAsync(CancellationToken token)
        {
            var table = await introspector.DescribeTableAsync(tableName, token);
            if (table is null || !table.AllowWrite)
            {
                throw new InvalidOperationException(
                    $"表 {tableName} 未开启写权限（mcp_exposed_tables.allow_write=false）或不在白名单内，已拒绝执行。");
            }
            return true;
        }

        if (requestState is null && features.Value.Extended)
            await guard.RunAsync(toolName + ".confirm", principal, tableName, true, CheckTableAsync, ct);
        else
            await CheckTableAsync(ct);

        var parameters = JsonSerializer.Serialize(new
        {
            issuer = principal.Claims.FindFirst("iss")?.Value,
            subject = principal.Claims.FindFirst("sub")?.Value,
            arguments
        });
        var atomic = features.Value.Extended && features.Value.AtomicOrderWrites && tableName == "orders";
        var versioned = atomic && toolName is "update_orders" or "delete_orders";
        var revision = "";
        if (versioned)
        {
            if (requestState == null)
            {
                var rpc = gateway ?? throw new InvalidOperationException("未注册订单版本查询。");
                var raw = await rpc.RpcAsync("mcp_order_revision",
                    new Dictionary<string, object> { ["p_id"] = arguments["id"]! }, principal.RawToken, ct);
                using var row = JsonDocument.Parse(raw);
                revision = row.RootElement.GetProperty("revision").GetString() ?? "";
            }
            else
            {
                var separator = requestState.IndexOf(':');
                if (separator is < 1 or > 10) throw new InvalidOperationException("缺少订单版本。");
                revision = requestState[..separator];
                requestState = requestState[(separator + 1)..];
            }
            if (!uint.TryParse(revision, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new InvalidOperationException("订单版本无效。");
            parameters = JsonSerializer.Serialize(new { parameters, revision });
        }
        var auditFields = string.Join(",", arguments.Where(pair => pair.Value is not null).Select(pair => pair.Key));

        if (requestState is null)
        {
            var summary = string.Join(", ", arguments.Select(kv => $"{kv.Key}={FormatValue(kv.Value)}"));
            var token = confirmation.CreateToken(principal.UserId, toolName, parameters, principal.TenantId);
            if (atomic)
            {
                // Only the server's just-issued challenge is used to display this opaque receipt reference.
                using var issued = JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(token.AsSpan(0, token.IndexOf('.'))));
                var nonce = issued.RootElement.GetProperty("Nonce").GetString()!;
                var reference = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(nonce)));
                summary += $"，操作号 {reference}";
            }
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
                            Default = false,
                        },
                    },
                    Required = ["confirm"],
                },
            });

            throw new InputRequiredException(
                new Dictionary<string, InputRequest> { [ElicitationKey] = request },
                versioned ? revision + ":" + token : token);
        }

        var elicitation = ReadElicitation(inputResponses);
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
                auditFields,
                $"确认校验失败：{verdict.Reason}。",
                ct);
        }

        var accepted = elicitation is { IsAccepted: true, Content: { } content }
            && content.TryGetValue("confirm", out var confirm) && confirm.ValueKind == JsonValueKind.True;
        return await guard.RunAsync(
            toolName,
            principal,
            auditFields,
            rateLimited: true,
            action: async innerCt =>
            {
                // The extended Host consumes the nonce atomically across replicas before doing any DML.
                if (features.Value.Extended)
                {
                    var rpc = gateway ?? throw new InvalidOperationException("未注册共享确认流水存储。");
                    if (atomic && accepted)
                    {
                        // One transaction, including the receipt. Never retry with the legacy DML on RPC errors.
                        return await rpc.RpcAsync("mcp_apply_order", new Dictionary<string, object>
                        {
                            ["p_nonce"] = verdict.ConfirmationId!,
                            ["p_tool"] = toolName,
                            ["p_args"] = JsonSerializer.Serialize(arguments),
                            ["p_revision"] = revision
                        }, principal.RawToken, innerCt);
                    }
                    var consumed = await rpc.RpcAsync("mcp_consume_confirmation",
                        new Dictionary<string, object> { ["p_nonce"] = verdict.ConfirmationId! },
                        principal.RawToken, innerCt);
                    if (!JsonSerializer.Deserialize<bool>(consumed))
                        throw new InvalidOperationException("确认令牌已被使用。");
                }
                if (!accepted) throw new InvalidOperationException("用户未确认操作，已取消。");
                return await action(innerCt);
            },
            ct: ct,
            confirmationId: accepted ? verdict.ConfirmationId : null);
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
            rateLimited: true,
            action: _ => Task.FromException<string>(new InvalidOperationException(reason)),
            ct: ct);

    private static ElicitResult? ReadElicitation(IDictionary<string, InputResponse>? inputResponses)
    {
        if (inputResponses is not { Count: 1 } || !inputResponses.TryGetValue(ElicitationKey, out var response))
        {
            return null;
        }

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

    private static string FormatValue(object? value) => value switch
    {
        null => "null",
        string s => JsonSerializer.Serialize(s),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };
}
