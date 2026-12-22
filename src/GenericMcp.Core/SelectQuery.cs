using System.Globalization;
using System.Text.RegularExpressions;

namespace GenericMcp.Core;

/// <summary>单表 SELECT 子集。解析后只把结构化参数交给 RPC，原始 SQL 永不离开 Host。</summary>
internal sealed partial class SelectQuery
{
    internal sealed record Filter(string Column, string Operator, string Value);
    internal sealed record Sort(string Column, bool Descending);

    internal string Table { get; private set; } = "";
    internal List<string> Columns { get; } = [];
    internal List<Filter> Filters { get; } = [];
    internal List<Sort> Order { get; } = [];
    internal int Limit { get; private set; }
    internal bool Count { get; private set; }

    // A scanner with contiguous matches rejects unrecognized input including comments and escapes.
    [GeneratedRegex("""\G\s*(?:([A-Za-z_][A-Za-z0-9_]*)|"([A-Za-z_][A-Za-z0-9_]*)"|'((?:[^']|'')*)'|(-?[0-9]+(?:\.[0-9]+)?)|(<=|>=|<>|!=|=|<|>|[.,*();]))""", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    internal static SelectQuery Parse(string sql, int maxRows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        if (sql.Length > SqlGuard.MaxLength) throw Invalid();
        var query = new SelectQuery { Limit = maxRows };
        sql = sql.Trim();
        var position = 0;
        Match token = Token().Match(sql);

        void Advance()
        {
            position = token.Index + token.Length;
            token = token.NextMatch();
        }

        bool Take(string value)
        {
            if (!token.Success || !(token.Groups[1].Value.Equals(value, StringComparison.OrdinalIgnoreCase)
                || token.Groups[5].Value == value)) return false;
            Advance();
            return true;
        }

        void Expect(string value)
        {
            if (!Take(value)) throw Invalid();
        }

        string Identifier()
        {
            var name = token.Groups[2].Success ? token.Groups[2].Value : token.Groups[1].Value.ToLowerInvariant();
            if (name.Length is 0 or > 63) throw Invalid();
            Advance();
            return name;
        }

        Expect("select");
        if (Take("count"))
        {
            Expect("(");
            Expect("*");
            Expect(")");
            query.Count = true;
        }
        else if (!Take("*"))
        {
            do { query.Columns.Add(Identifier()); } while (Take(","));
        }

        Expect("from");
        query.Table = Identifier();
        if (Take("."))
        {
            if (query.Table != "public") throw Invalid();
            query.Table = Identifier();
        }

        if (Take("where"))
        {
            var wrapped = Take("(");
            do
            {
                var name = Identifier();
                var op = token.Groups[5].Value;
                if (op is not ("=" or "!=" or "<>" or "<" or "<=" or ">" or ">=")) throw Invalid();
                Advance();
                var value = token.Groups[3].Success ? token.Groups[3].Value.Replace("''", "'")
                    : token.Groups[4].Success ? token.Groups[4].Value
                    : token.Groups[1].Value.ToLowerInvariant() is "true" or "false" ? token.Groups[1].Value
                    : throw Invalid();
                Advance();
                query.Filters.Add(new(name, op, value));
            } while (Take("and"));
            if (wrapped) Expect(")");
        }

        if (!query.Count && Take("order"))
        {
            Expect("by");
            do
            {
                var name = Identifier();
                var descending = Take("desc");
                if (!descending) Take("asc");
                query.Order.Add(new(name, descending));
            } while (Take(","));
        }

        if (Take("limit"))
        {
            if (!int.TryParse(token.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
                || limit < 1 || limit > maxRows) throw Invalid();
            query.Limit = limit;
            Advance();
        }
        Take(";");
        if (position != sql.Length || query.Filters.Count > 16 || query.Order.Count > 8 ||
            query.Columns.Distinct(StringComparer.Ordinal).Count() != query.Columns.Count) throw Invalid();
        return query;
    }

    internal object Bind(TableInfo table)
    {
        var allowed = table.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        if (table.Schema != "public" || table.Name != Table || allowed.Count == 0 ||
            Columns.Concat(Filters.Select(f => f.Column)).Concat(Order.Select(s => s.Column))
                .Any(column => !allowed.Contains(column))) throw Invalid();
        return new
        {
            table = Table,
            columns = Columns.Count == 0 ? table.Columns.Select(c => c.Name).ToList() : Columns,
            filters = Filters.Select(f => new { column = f.Column, op = f.Operator, value = f.Value }).ToArray(),
            order = Order.Select(s => new { column = s.Column, desc = s.Descending }).ToArray(),
            limit = Limit,
            count = Count
        };
    }

    private static InvalidOperationException Invalid() =>
        new("仅允许白名单单表 SELECT，支持列、count(*)、AND 比较、排序和受限的 LIMIT。");
}
