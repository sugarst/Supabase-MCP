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
    public bool RunSql { get; set; }

    /// <summary>显式启用扩展配置。旧开关单独开启时仍保持只读首发行为。</summary>
    public bool Extended { get; set; }

    /// <summary>由构建产物静态登记的原子写入适配器标识。缺省禁用。</summary>
    public string? WriteAdapter { get; set; }

    /// <summary>每次写入授权策略变更或回退均使用新的正整数版本。</summary>
    public long WritePolicyVersion { get; set; } = 1;

    /// <summary>允许列举的私有存储桶名称。</summary>
    public string[] StorageBuckets { get; set; } = [];

    /// <summary>经运维审查为只读的 Edge Function 名称。</summary>
    public string[] ReadOnlyFunctions { get; set; } = [];

    /// <summary>可访问用户目录的签发方内用户 sub 白名单。</summary>
    public string[] DirectorySubjects { get; set; } = [];

    public bool CanListUsers(Auth.AuthenticatedPrincipal principal) =>
        Extended && AdminTools && principal.Claims.FindAll("sub").ToArray() is [{ Value: var subject }]
        && DirectorySubjects.Contains(subject, StringComparer.Ordinal);

    /// <summary>CSV 导出（export_table_csv）。</summary>
    public bool ExportCsv { get; set; } = true;

    /// <summary>Realtime 订阅组。</summary>
    public bool Realtime { get; set; }

    /// <summary>管理员功能组（auth_list_users 等）。</summary>
    public bool AdminTools { get; set; }

    /// <summary>运维功能组（迁移/日志/顾问），仅内网运维态开启。</summary>
    public bool OpsTools { get; set; }

    public void ValidateExtended(Auth.AuthOptions auth)
    {
        static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 128 &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
        if (StorageBuckets.Concat(ReadOnlyFunctions).Any(name => !ValidName(name)))
            throw new InvalidOperationException("存储桶和函数白名单仅支持字母、数字、连字符和下划线。");
        if (!AdminTools) return;
        if (DirectorySubjects.Length == 0 || DirectorySubjects.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("用户目录必须显式配置 Features:DirectorySubjects。");
        if (auth.Mode == Auth.AuthMode.Supabase)
        {
            if (string.IsNullOrWhiteSpace(auth.Supabase.AdminServiceRoleKey))
                throw new InvalidOperationException("用户目录需要 Auth:Supabase:AdminServiceRoleKey。");
            return;
        }

        var admin = auth.Keycloak.Admin;
        Auth.AuthOptions.ValidateHttpsUrl(admin.ServerUrl, "Auth:Keycloak:Admin:ServerUrl");
        if (!ValidName(admin.Realm) || string.IsNullOrWhiteSpace(admin.ClientId) ||
            string.IsNullOrWhiteSpace(admin.ClientSecret) ||
            auth.Keycloak.Authority.TrimEnd('/') != $"{admin.ServerUrl.TrimEnd('/')}/realms/{admin.Realm}")
            throw new InvalidOperationException("用户目录需要配置同一 realm 的 Auth:Keycloak:Admin 凭据。");
    }
}

/// <summary>CRUD 功能组读写开关。</summary>
public sealed class CrudFeatureOptions
{
    /// <summary>读工具（list/get/search/count）。</summary>
    public bool Read { get; set; } = true;

    /// <summary>写工具（insert/update/delete），默认关闭。</summary>
    public bool Write { get; set; }
}
