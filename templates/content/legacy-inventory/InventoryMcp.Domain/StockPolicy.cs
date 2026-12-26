namespace InventoryMcp.Domain;

public static class StockPolicy
{
    public static bool Sufficient(int available, int required) => available >= required;
}
