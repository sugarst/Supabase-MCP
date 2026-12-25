namespace OrderMcp.Domain;

public static class OrderPolicy
{
    public static bool Known(string? status) => status is "created" or "paid" or "cancelled";
    public static bool AmountMatches(decimal actual, decimal expected) => actual == expected;
    public static bool StatusMatches(string? actual, string expected) => actual == expected;
}
