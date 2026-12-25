using OrderMcp.Domain;
using System.Globalization;
using System.Text.Json;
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

    public CheckResult Compare(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var row = doc.RootElement;
        if (row.ValueKind == JsonValueKind.Null) return new("not_found_or_not_visible", [], []);
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id) || id.GetGuid() != Id)
            throw new InvalidDataException("Unexpected order response.");

        List<string> checks = [], differences = [];
        if (Amount is not null)
        {
            if (!row.TryGetProperty("amount", out var value) || value.ValueKind != JsonValueKind.Number ||
                !value.TryGetDecimal(out var amount)) return new("needs_review", [], []);
            checks.Add("amount");
            if (!OrderPolicy.AmountMatches(amount, Amount.Value)) differences.Add("amount");
        }
        if (Status is not null)
        {
            if (!row.TryGetProperty("status", out var value) || value.ValueKind != JsonValueKind.String ||
                !Known(value.GetString())) return new("needs_review", [], []);
            checks.Add("status");
            if (!OrderPolicy.StatusMatches(value.GetString(), Status)) differences.Add("status");
        }
        return new(differences.Count == 0 ? "match" : "mismatch", [.. differences], [.. checks]);
    }
}
