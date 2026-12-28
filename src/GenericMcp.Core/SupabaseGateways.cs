namespace GenericMcp.Core;

/// <summary>Storage 对象摘要。</summary>
public sealed record StorageObject(
    string Name,
    string? Id,
    long? Size,
    string? MimeType,
    string? CreatedAt);

/// <summary>
/// Storage 网关抽象（Supabase 专属组）。
/// <para>实现基于 <c>Supabase.Storage</c> 官方包，以用户 JWT 访问，受 bucket RLS 策略约束。</para>
/// </summary>
public interface IStorageGateway
{
    /// <summary>列出当前用户可见的 bucket。</summary>
    Task<IReadOnlyList<string>> ListBucketsAsync(string userJwt, CancellationToken ct = default);

    /// <summary>列出指定 bucket 下的对象。</summary>
    Task<IReadOnlyList<StorageObject>> ListFilesAsync(
        string bucket,
        string? path,
        string userJwt,
        CancellationToken ct = default);
}

/// <summary>
/// Edge Functions 网关抽象（<c>invoke_function</c> 工具）。
/// <para>实现基于 <c>Supabase.Functions</c> 官方包。</para>
/// </summary>
public interface IFunctionsGateway
{
    /// <summary>调用 Edge Function，返回响应正文。</summary>
    Task<string> InvokeAsync(
        string functionName,
        string? jsonBody,
        string userJwt,
        CancellationToken ct = default);
}

/// <summary>用户目录条目。</summary>
public sealed record DirectoryUser(
    string Id,
    string? Email,
    bool Enabled,
    string Source);

/// <summary>
/// 用户目录抽象（<c>auth_list_users</c> 工具），按 <c>Auth:Mode</c> 分派：
/// Supabase 模式走 Supabase Auth service 的 Admin API，Keycloak 模式走 Keycloak Admin REST API。
/// <para>属管理员功能组，默认关闭。</para>
/// </summary>
public interface IUserDirectory
{
    /// <summary>列出用户。</summary>
    Task<IReadOnlyList<DirectoryUser>> ListUsersAsync(int max = 50, CancellationToken ct = default);
}
