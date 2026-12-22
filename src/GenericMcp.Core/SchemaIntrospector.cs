using Microsoft.Extensions.Options;
using Npgsql;

namespace GenericMcp.Core;

/// <summary>字段信息。</summary>
public sealed record ColumnInfo(
    string Name,
    string DataType,
    bool IsNullable,
    bool IsPrimaryKey,
    string? Comment);

/// <summary>表信息。注释取自 <c>COMMENT ON TABLE/COLUMN</c>，即工具 docstring 的来源。</summary>
public sealed record TableInfo(
    string Schema,
    string Name,
    string? Comment,
    IReadOnlyList<ColumnInfo> Columns,
    bool AllowWrite = false);

/// <summary>
/// Schema 发现能力：读 <c>information_schema</c> + <c>pg_description</c>，
/// 并按 <c>mcp_exposed_tables</c> 白名单过滤，让 Agent 先"看懂库"。
/// </summary>
public interface ISchemaIntrospector
{
    /// <summary>列出白名单内允许暴露的表。</summary>
    Task<IReadOnlyList<TableInfo>> ListTablesAsync(CancellationToken ct = default);

    /// <summary>查看指定表的字段、类型、注释与主键；表不在白名单内时返回 null。</summary>
    Task<TableInfo?> DescribeTableAsync(string tableName, CancellationToken ct = default);

    async Task<bool> IsTableExposedAsync(string tableName, CancellationToken ct = default) =>
        await DescribeTableAsync(tableName, ct) is not null;

    async Task<IReadOnlyList<string>> ListExposedTableNamesAsync(CancellationToken ct = default) =>
        (await ListTablesAsync(ct)).Select(table => table.Name).ToArray();

    /// <summary>列出白名单内允许暴露的视图。</summary>
    Task<IReadOnlyList<string>> ListViewsAsync(CancellationToken ct = default);
}

/// <summary>
/// 基于 Npgsql + 只读角色的 Schema 内省实现。
/// <para>使用 <c>mcp_readonly</c> 角色连接，仅执行元数据查询，不触碰业务数据权限。</para>
/// </summary>
public sealed class SchemaIntrospector : ISchemaIntrospector
{
    private const string Schema = "public";

    private const string ExposedTablesFrom = """
        from information_schema.tables t
        join public.mcp_exposed_tables e
          on e.schema_name = t.table_schema
         and e.table_name = t.table_name
         and e.exposed
        join pg_namespace n on n.nspname = t.table_schema
        join pg_class c on c.relnamespace = n.oid and c.relname = t.table_name
        where t.table_schema = @schema
          and t.table_type = 'BASE TABLE'
          and c.relrowsecurity
          and t.table_name <> 'mcp_exposed_tables'
        """;

    private const string TableListSql = """
        select t.table_name, obj_description(c.oid) as comment, e.allow_write
        """ + "\n" + ExposedTablesFrom + "\norder by t.table_name;";

    private const string ColumnListSql = """
        select c.column_name,
               c.data_type,
               (c.is_nullable = 'YES') as is_nullable,
               col_description(
                   (quote_ident(c.table_schema) || '.' || quote_ident(c.table_name))::regclass,
                   c.ordinal_position) as comment
        from information_schema.columns c
        where c.table_schema = @schema
          and c.table_name = @table
        order by c.ordinal_position;
        """;

    // 主键列：必须查 pg_catalog 而不是 information_schema.table_constraints——
    // 后者对"只有 SELECT 权限"的只读角色不返回任何行（PostgreSQL 只对表属主或有非 SELECT 权限者可见），
    // 会导致只读角色下主键恒为空、无法生成按主键查询工具。
    private const string PrimaryKeySql = """
        select a.attname
        from pg_index i
        join pg_attribute a
          on a.attrelid = i.indrelid
         and a.attnum = any(i.indkey)
        join pg_class c on c.oid = i.indrelid
        join pg_namespace n on n.oid = c.relnamespace
        where i.indisprimary
          and n.nspname = @schema
          and c.relname = @table;
        """;

    private const string ViewListSql = """
        select v.table_name
        from information_schema.views v
        where v.table_schema = @schema
          and exists (
              select 1 from public.mcp_exposed_tables e
              where e.schema_name = v.table_schema
                and e.table_name = v.table_name
                and e.exposed
          )
        order by v.table_name;
        """;

    private readonly string _connectionString;

    public SchemaIntrospector(IOptions<DatabaseOptions> options)
    {
        _connectionString = options.Value.ReadOnlyConnectionString;
    }

    public async Task<IReadOnlyList<TableInfo>> ListTablesAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var names = await LoadTableHeadersAsync(conn, ct);
        var result = new List<TableInfo>(names.Count);
        foreach (var (name, comment, allowWrite) in names)
        {
            var columns = await LoadColumnsAsync(conn, name, ct);
            result.Add(new TableInfo(Schema, name, comment, columns, allowWrite));
        }

        return result;
    }

    public async Task<bool> IsTableExposedAsync(string tableName, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        const string sql = "select exists (select 1\n" + ExposedTablesFrom + "\nand t.table_name = @table);";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("schema", Schema);
        cmd.Parameters.AddWithValue("table", tableName);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    public async Task<IReadOnlyList<string>> ListExposedTableNamesAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        return (await LoadTableHeadersAsync(conn, ct)).Select(table => table.Name).ToArray();
    }

    private static async Task<List<(string Name, string? Comment, bool AllowWrite)>> LoadTableHeadersAsync(
        NpgsqlConnection conn, CancellationToken ct)
    {
        var names = new List<(string Name, string? Comment, bool AllowWrite)>();
        await using (var cmd = new NpgsqlCommand(TableListSql, conn))
        {
            cmd.Parameters.AddWithValue("schema", Schema);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                names.Add((
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetBoolean(2)));
            }
        }

        return names;
    }

    public async Task<TableInfo?> DescribeTableAsync(string tableName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        var (exposed, allowWrite) = await GetWhitelistEntryAsync(tableName, ct);
        if (!exposed)
        {
            return null;
        }

        await using var conn = await OpenAsync(ct);

        string? comment = null;
        await using (var cmd = new NpgsqlCommand(
                         "select obj_description((quote_ident(@schema) || '.' || quote_ident(@table))::regclass);", conn))
        {
            cmd.Parameters.AddWithValue("schema", Schema);
            cmd.Parameters.AddWithValue("table", tableName);
            var value = await cmd.ExecuteScalarAsync(ct);
            comment = value is string s ? s : null;
        }

        var columns = await LoadColumnsAsync(conn, tableName, ct);
        return new TableInfo(Schema, tableName, comment, columns, allowWrite);
    }

    public async Task<IReadOnlyList<string>> ListViewsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(ViewListSql, conn);
        cmd.Parameters.AddWithValue("schema", Schema);

        var views = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            views.Add(reader.GetString(0));
        }

        return views;
    }

    private async Task<(bool Exposed, bool AllowWrite)> GetWhitelistEntryAsync(
        string tableName, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            select e.exposed, e.allow_write
            from public.mcp_exposed_tables e
            where e.schema_name = @schema and e.table_name = @table;
            """, conn);
        cmd.Parameters.AddWithValue("schema", Schema);
        cmd.Parameters.AddWithValue("table", tableName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? (reader.GetBoolean(0), reader.GetBoolean(1))
            : (false, false);
    }

    private static async Task<IReadOnlyList<ColumnInfo>> LoadColumnsAsync(
        NpgsqlConnection conn, string tableName, CancellationToken ct)
    {
        var primaryKeys = new HashSet<string>(StringComparer.Ordinal);
        await using (var pkCmd = new NpgsqlCommand(PrimaryKeySql, conn))
        {
            pkCmd.Parameters.AddWithValue("schema", Schema);
            pkCmd.Parameters.AddWithValue("table", tableName);
            await using var pkReader = await pkCmd.ExecuteReaderAsync(ct);
            while (await pkReader.ReadAsync(ct))
            {
                primaryKeys.Add(pkReader.GetString(0));
            }
        }

        var columns = new List<ColumnInfo>();
        await using (var cmd = new NpgsqlCommand(ColumnListSql, conn))
        {
            cmd.Parameters.AddWithValue("schema", Schema);
            cmd.Parameters.AddWithValue("table", tableName);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var name = reader.GetString(0);
                columns.Add(new ColumnInfo(
                    name,
                    reader.GetString(1),
                    reader.GetBoolean(2),
                    primaryKeys.Contains(name),
                    reader.IsDBNull(3) ? null : reader.GetString(3)));
            }
        }

        return columns;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            throw new InvalidOperationException(
                "未配置 Database:ReadOnlyConnectionString，无法执行 Schema 内省。");
        }

        var conn = new NpgsqlConnection(_connectionString);
        try
        {
            await conn.OpenAsync(ct);
            return conn;
        }
        catch (PostgresException ex) when (ex.SqlState == "42P01")
        {
            await conn.DisposeAsync();
            throw new InvalidOperationException(
                "未找到白名单表 public.mcp_exposed_tables，请先执行 docs/migrations 下的迁移脚本。", ex);
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }
}
