using System.Globalization;
using System.Reflection;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auth;

namespace GenericMcp.Tools;

internal sealed class OrderWriteAdapter : IWriteAdapter
{
    internal const string Name = "orders-v1";
    public string Id => Name;
    public string Table => "orders";
    public IReadOnlyDictionary<string, string> Operations { get; } = new Dictionary<string, string>
    {
        ["insert_orders"] = "row.insert",
        ["update_orders"] = "row.update",
        ["delete_orders"] = "row.delete"
    };
    public MethodInfo ReceiptTool => typeof(OrderReceiptTools).GetMethod(nameof(OrderReceiptTools.GetOrderOperation))!;
    public bool RequiresRevision(string tool) => tool is "update_orders" or "delete_orders";

    public bool ValidRevision(string value) => value.Length <= 10 &&
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    public async Task<string> ReadRevisionAsync(IPostgrestGateway rpc, WriteRequest request, CancellationToken ct)
    {
        if (!RequiresRevision(request.Tool) || request.Arguments["id"] is not Guid id || id == Guid.Empty)
            throw new InvalidOperationException("无效的订单版本查询。");
        var raw = await rpc.RpcAsync("mcp_order_revision", new Dictionary<string, object> { ["p_id"] = id },
            request.Principal.RawToken, ct);
        using var row = JsonDocument.Parse(raw);
        return row.RootElement.GetProperty("revision").GetString() ?? "";
    }

    public Task<string> ApplyAsync(IPostgrestGateway rpc, WriteRequest request, string nonce, string revision, CancellationToken ct)
    {
        if (!Operations.ContainsKey(request.Tool) || RequiresRevision(request.Tool) != (revision.Length > 0))
            throw new InvalidOperationException("订单操作与版本不匹配。");
        return rpc.RpcAsync("mcp_apply_order", new Dictionary<string, object>
        {
            ["p_nonce"] = nonce, ["p_tool"] = request.Tool,
            ["p_args"] = JsonSerializer.Serialize(request.Arguments), ["p_revision"] = revision
        }, request.Principal.RawToken, ct);
    }

    public Task<string> ReadReceiptAsync(IPostgrestGateway rpc, AuthenticatedPrincipal user, string operationId, CancellationToken ct) =>
        rpc.RpcAsync("mcp_order_receipt", new Dictionary<string, object> { ["p_operation_id"] = operationId },
            user.RawToken, ct);
}
