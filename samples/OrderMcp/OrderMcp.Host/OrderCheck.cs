using OrderMcp.Domain;
using System.Globalization;
using System.Text.RegularExpressions;

namespace OrderMcp.Host;

internal sealed record CheckResult(string Result, string[] Differences, string[] Checked);

internal sealed record OrderCheck(Guid Id, decimal? Amount, string? Status)
{
    private static bool Known(string? status) => OrderPolicy.Known(status);

    public static OrderCheck Parse(Guid id, string? amount, string? status)
    {
        if (id == Guid.Empty || (amount is null && status is null) ||
            (status is not null && !Known(status)) ||
            (amount is not null && (amount.Length > 13 ||
                !Regex.IsMatch(amount, @"\A[0-9]{1,10}(\.[0-9]{1,2})?\z"))))
            throw new ArgumentException("Invalid order comparison.");
        return new(id, amount is null ? null : decimal.Parse(amount, CultureInfo.InvariantCulture), status);
    }

    public CheckResult Compare(OrderFact? row)
    {
        if (row == null) return new("not_found_or_not_visible", [], []);
        if (row.Id != Id) throw new InvalidDataException("Unexpected order response.");
        if (!Known(row.Status) || row.Amount is < 0 or > 9999999999.99m ||
            ((decimal.GetBits(row.Amount)[3] >> 16) & 255) > 2)
            return new("needs_review", [], []);

        List<string> checks = [], differences = [];
        if (Amount is not null)
        {
            checks.Add("amount");
            if (!OrderPolicy.AmountMatches(row.Amount, Amount.Value)) differences.Add("amount");
        }
        if (Status is not null)
        {
            checks.Add("status");
            if (!OrderPolicy.StatusMatches(row.Status, Status)) differences.Add("status");
        }
        return new(differences.Count == 0 ? "match" : "mismatch", [.. differences], [.. checks]);
    }
}
