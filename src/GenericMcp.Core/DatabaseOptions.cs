namespace GenericMcp.Core;

/// <summary>数据库连接配置，绑定 <c>Database</c> 配置节。</summary>
public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    /// <summary>
    /// 只读角色连接串（<c>mcp_readonly</c>），仅用于 Schema 内省与运维态查询。
    /// <para>生产宿主要求 <c>SSL Mode=VerifyFull</c> 并关闭 GSS 协商。事务池（6543）场景需关闭 prepared statement。</para>
    /// </summary>
    public string ReadOnlyConnectionString { get; set; } = string.Empty;

    /// <summary>run_sql 的语句超时（毫秒）。</summary>
    public int StatementTimeoutMs { get; set; } = 5_000;

    /// <summary>run_sql 的最大返回行数。</summary>
    public int MaxRows { get; set; } = 1_000;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ReadOnlyConnectionString))
        {
            throw new InvalidOperationException("缺少必需配置项 Database:ReadOnlyConnectionString。");
        }

        if (StatementTimeoutMs is <= 0 or > 60_000)
        {
            throw new InvalidOperationException("Database:StatementTimeoutMs 必须在 1–60000 之间。");
        }

        if (MaxRows is <= 0 or > 10_000)
        {
            throw new InvalidOperationException("Database:MaxRows 必须在 1–10000 之间。");
        }
    }
}
