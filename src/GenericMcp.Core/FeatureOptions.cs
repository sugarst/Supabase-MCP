namespace GenericMcp.Core;

/// <summary>
/// 功能组开关，绑定 <c>Features</c> 配置节。
/// <para>默认只读：写操作与运维/实时类工具默认关闭。</para>
/// </summary>
public sealed class FeatureOptions
{
    public const string SectionName = "Features";

    /// <summary>按表 CRUD 功能组。</summary>
    public CrudFeatureOptions Crud { get; set; } = new();

    /// <summary>只读 SQL 查询（run_sql）。</summary>
    public bool RunSql { get; set; } = true;

    /// <summary>CSV 导出（export_table_csv）。</summary>
    public bool ExportCsv { get; set; } = true;

    /// <summary>Realtime 订阅组。</summary>
    public bool Realtime { get; set; }

    /// <summary>管理员功能组（auth_list_users 等）。</summary>
    public bool AdminTools { get; set; }

    /// <summary>运维功能组（迁移/日志/顾问），仅内网运维态开启。</summary>
    public bool OpsTools { get; set; }
}

/// <summary>CRUD 功能组读写开关。</summary>
public sealed class CrudFeatureOptions
{
    /// <summary>读工具（list/get/search/count）。</summary>
    public bool Read { get; set; } = true;

    /// <summary>写工具（insert/update/delete），默认关闭。</summary>
    public bool Write { get; set; }
}
