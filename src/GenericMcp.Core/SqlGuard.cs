using System.Text;
using System.Text.RegularExpressions;

namespace GenericMcp.Core;

/// <summary>
/// 只读 SQL 守卫：确保交给 <c>run_sql</c> 的语句只能是单条 SELECT / WITH 查询。
/// <para>
/// 采用"先剥离字面量与注释、再做词法检查"的策略，避免用注释或字符串字面量绕过关键字检查。
/// 这是纵深防御的一层，实际执行仍由只读角色 + <c>statement_timeout</c> 兜底。
/// </para>
/// </summary>
public static partial class SqlGuard
{
    /// <summary>允许的最大 SQL 长度。</summary>
    public const int MaxLength = 20_000;

    private static readonly string[] ForbiddenKeywords =
    [
        "INSERT", "UPDATE", "DELETE", "MERGE", "UPSERT", "DROP", "ALTER", "CREATE",
        "TRUNCATE", "GRANT", "REVOKE", "COPY", "CALL", "DO", "EXECUTE", "EXEC",
        "SET", "VACUUM", "ANALYZE", "REINDEX", "CLUSTER", "COMMENT", "LOCK",
        "LISTEN", "NOTIFY", "UNLISTEN", "PREPARE", "DEALLOCATE", "DISCARD",
        "REFRESH", "SECURITY", "IMPORT", "PG_SLEEP", "PG_TERMINATE_BACKEND",
        "PG_READ_FILE", "PG_LS_DIR", "PG_READ_BINARY_FILE", "LO_IMPORT", "LO_EXPORT"
    ];

    private static readonly Regex ForbiddenPattern = new(
        @"\b(" + string.Join("|", ForbiddenKeywords) + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FirstTokenPattern = new(
        @"^\s*([A-Za-z_]+)",
        RegexOptions.Compiled);

    /// <summary>
    /// 校验 SQL 是否为单条只读查询，返回规范化后的语句。
    /// <para>
    /// 校验基于"剥离字面量与注释"后的文本（避免绕过），但<strong>返回的是原始语句</strong>——
    /// 剥离后的文本会把 <c>'paid'</c>、<c>"col"</c> 变成空格，直接拿去执行会语法错误。
    /// 因此剥离函数保持等长替换，使校验文本与原文索引一一对应。
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentException">SQL 为空。</exception>
    /// <exception cref="InvalidOperationException">SQL 违反只读约束。</exception>
    public static string EnsureSelectOnly(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        if (sql.Length > MaxLength)
        {
            throw new InvalidOperationException($"SQL 长度超过上限 {MaxLength} 字符。");
        }

        // 剥离文本与原文等长，索引可直接对应到原文
        var stripped = StripLiteralsAndComments(sql);

        // 最后一个"真实代码字符"的位置（注释与字面量在剥离文本中已变成空格）
        var codeEnd = stripped.AsSpan().TrimEnd().Length;
        if (codeEnd == 0)
        {
            throw new InvalidOperationException("无法解析 SQL 语句。");
        }

        // 允许结尾单个分号，其余分号视为多语句
        var hasTrailingSemicolon = stripped[codeEnd - 1] == ';';
        var body = hasTrailingSemicolon ? stripped[..(codeEnd - 1)] : stripped[..codeEnd];

        if (body.Contains(';'))
        {
            throw new InvalidOperationException("不允许执行多条语句（检测到多余的分号）。");
        }

        var firstToken = FirstTokenPattern.Match(body);
        if (!firstToken.Success)
        {
            throw new InvalidOperationException("无法解析 SQL 语句。");
        }

        var keyword = firstToken.Groups[1].Value.ToUpperInvariant();
        if (keyword is not ("SELECT" or "WITH" or "TABLE" or "VALUES"))
        {
            throw new InvalidOperationException($"仅允许 SELECT / WITH 查询，检测到：{keyword}。");
        }

        var forbidden = ForbiddenPattern.Match(body);
        if (forbidden.Success)
        {
            throw new InvalidOperationException($"检测到被禁止的关键字：{forbidden.Value.ToUpperInvariant()}。");
        }

        // 返回原文而非剥离文本：字面量（'paid'）与带引号标识符（"col"）必须原样保留，
        // 否则执行时会报语法错误。只在存在结尾分号时截断到分号之前。
        return hasTrailingSemicolon
            ? sql[..(codeEnd - 1)].Trim()
            : sql.Trim();
    }

    /// <summary>
    /// 剥离字符串字面量、带引号标识符、行注释与块注释，替换为等长空格，
    /// 使后续关键字检查无法被注释或字面量绕过，同时保持与原文的索引对应关系。
    /// </summary>
    internal static string StripLiteralsAndComments(string sql)
    {
        var buffer = new char[sql.Length];

        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];

            // 单引号字符串字面量（支持 '' 转义）
            if (c == '\'')
            {
                i = Blank(buffer, sql, i, SkipQuoted(sql, i, '\''));
                continue;
            }

            // 双引号标识符（支持 "" 转义）
            if (c == '"')
            {
                i = Blank(buffer, sql, i, SkipQuoted(sql, i, '"'));
                continue;
            }

            // -- 行注释
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                var start = i;
                while (i < sql.Length && sql[i] != '\n')
                {
                    i++;
                }

                i = Blank(buffer, sql, start, i - 1);
                continue;
            }

            // /* */ 块注释
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var start = i;
                i += 2;
                while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/'))
                {
                    i++;
                }

                i = Math.Min(i + 1, sql.Length - 1);
                i = Blank(buffer, sql, start, i);
                continue;
            }

            buffer[i] = c;
        }

        return new string(buffer);
    }

    /// <summary>把 [start, end] 区间在剥离缓冲区中填成空格，返回区间末尾索引。</summary>
    private static int Blank(char[] buffer, string sql, int start, int end)
    {
        for (var i = start; i <= end && i < sql.Length; i++)
        {
            // 保留换行，避免行号错位影响报错定位
            buffer[i] = sql[i] == '\n' ? '\n' : ' ';
        }

        return end;
    }

    private static int SkipQuoted(string sql, int start, char quote)
    {
        var i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] == quote)
            {
                // 连续两个引号表示转义
                if (i + 1 < sql.Length && sql[i + 1] == quote)
                {
                    i += 2;
                    continue;
                }

                return i;
            }

            i++;
        }

        return sql.Length - 1;
    }
}
