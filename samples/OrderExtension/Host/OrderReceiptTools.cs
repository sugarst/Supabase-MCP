using GenericMcp.Core;
using GenericMcp.Core.Auth;
using ModelContextProtocol.Server;

namespace GenericMcp.Tools;

public sealed class OrderReceiptTools(ICurrentPrincipalAccessor accessor, ISchemaIntrospector schema,
    ToolGuard guard, IPostgrestGateway gateway, IWriteAdapter adapter)
{
    [McpServerTool(Name = "get_order_operation", ReadOnly = true)]
    [System.ComponentModel.Description("按确认时的操作号查询本人订单写入回执。unknown 时人工对账，不要重发写入。")]
    public async Task<string> GetOrderOperation(string operationId, CancellationToken ct = default)
    {
        var user = await accessor.GetRequiredAsync(ct);
        return await guard.RunAsync("get_order_operation", user, null, true, async inner =>
        {
            if (user.IsReadOnly || adapter is not OrderWriteAdapter || operationId is not { Length: 64 } || !operationId.All(char.IsAsciiHexDigitUpper)
                || (await schema.DescribeTableAsync("orders", inner))?.AllowWrite != true)
                throw new InvalidOperationException("无效的操作号或未开放回执查询。");
            return await adapter.ReadReceiptAsync(gateway, user, operationId, inner);
        }, ct);
    }
}
