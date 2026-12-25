namespace GenericMcp.Delegation;

internal static partial class Compatibility
{
    static partial void Register()
    {
        Reads.UnionWith(["list_tables", "list_views", "describe_table", "get_orders",
            "list_orders", "count_orders", "export_orders_csv"]);
        Writes.UnionWith(["insert_orders", "update_orders", "delete_orders"]);
        Receipts.Add("get_order_operation");
        Keys.Add("order", "WORKLOAD_KEY");
    }
}
