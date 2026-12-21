using GenericMcp.Core;

namespace GenericMcp.Tests;

/// <summary>
/// 只读 SQL 守卫测试：确保 run_sql 只能执行单条 SELECT / WITH 查询，
/// 且无法用注释或字符串字面量绕过关键字检查。
/// </summary>
public class SqlGuardTests
{
    [Theory]
    [InlineData("select * from orders")]
    [InlineData("SELECT id FROM orders WHERE user_id = auth.uid()")]
    [InlineData("with recent as (select * from orders) select * from recent")]
    [InlineData("select count(*) from orders;")]
    [InlineData("  select 1  ")]
    public void EnsureSelectOnly_AllowsReadOnlyQueries(string sql)
    {
        var result = SqlGuard.EnsureSelectOnly(sql);
        Assert.False(string.IsNullOrWhiteSpace(result));
    }

    [Theory]
    [InlineData("delete from orders")]
    [InlineData("update orders set status = 'paid'")]
    [InlineData("insert into orders (id) values (1)")]
    [InlineData("drop table orders")]
    [InlineData("truncate orders")]
    [InlineData("grant select on orders to public")]
    [InlineData("select 1; delete from orders")]
    [InlineData("select pg_sleep(10)")]
    public void EnsureSelectOnly_RejectsWritesAndDangerousCalls(string sql)
    {
        Assert.Throws<InvalidOperationException>(() => SqlGuard.EnsureSelectOnly(sql));
    }

    [Fact]
    public void EnsureSelectOnly_RejectsMultipleStatementsHiddenByComment()
    {
        const string sql = "select 1 -- comment\n; delete from orders";
        Assert.Throws<InvalidOperationException>(() => SqlGuard.EnsureSelectOnly(sql));
    }

    [Fact]
    public void EnsureSelectOnly_AllowsKeywordInsideStringLiteral()
    {
        // 字符串字面量中的 delete 不应被当作关键字
        const string sql = "select 'delete from orders' as note";
        var result = SqlGuard.EnsureSelectOnly(sql);
        Assert.Contains("select", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnsureSelectOnly_AllowsKeywordInsideBlockComment()
    {
        // 注释中的 delete 会被剥离，不应误判为写操作
        const string sql = "select /* delete from orders */ 1";
        var result = SqlGuard.EnsureSelectOnly(sql);
        Assert.StartsWith("select", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnsureSelectOnly_RejectsEmptySql()
    {
        Assert.Throws<ArgumentException>(() => SqlGuard.EnsureSelectOnly("   "));
    }

    [Fact]
    public void EnsureSelectOnly_RejectsOverlongSql()
    {
        var sql = "select " + new string('1', SqlGuard.MaxLength);
        Assert.Throws<InvalidOperationException>(() => SqlGuard.EnsureSelectOnly(sql));
    }

    [Fact]
    public void EnsureSelectOnly_StripsTrailingSemicolon()
    {
        var result = SqlGuard.EnsureSelectOnly("select 1;");
        Assert.False(result.EndsWith(';'));
    }

    /// <summary>
    /// 回归：守卫必须返回原始语句而非"剥离字面量后的文本"，
    /// 否则 'paid' / "col" 会被替换成空格，导致执行时报语法错误。
    /// </summary>
    [Theory]
    [InlineData("select * from orders where status = 'paid'", "status = 'paid'")]
    [InlineData("select \"id\", \"amount\" from orders", "\"id\", \"amount\"")]
    [InlineData("select 'it''s' as note", "'it''s'")]
    [InlineData("select 1 -- 尾部注释", "select 1")]
    [InlineData("select 1 /* 尾部注释 */", "select 1")]
    public void EnsureSelectOnly_PreservesLiteralsAndQuotedIdentifiers(string sql, string expected)
    {
        var result = SqlGuard.EnsureSelectOnly(sql);
        Assert.Contains(expected, result, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureSelectOnly_StripsTrailingSemicolonBeforeComment()
    {
        var result = SqlGuard.EnsureSelectOnly("select 1; -- done");
        Assert.Equal("select 1", result);
    }
}
