using Supabase.Postgrest.Interfaces;
using Supabase.Postgrest.Models;

namespace GenericMcp.Tools;

/// <summary>
/// 按表类型化访问 PostgREST 的网关抽象。
/// <para>
/// 工具层只依赖本接口；具体实现由 Host 用官方 <c>Supabase.Client</c> 以用户 JWT 调用
/// <c>Postgrest.From&lt;T&gt;()</c>，从而保持 RLS 生效且不把 <c>supabase</c> 组合包带进工具层。
/// </para>
/// </summary>
public interface IPostgrestTableGateway
{
    /// <summary>按查询配置读取多行。</summary>
    Task<IReadOnlyList<T>> GetAsync<T>(
        Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
        string userJwt,
        CancellationToken ct = default)
        where T : BaseModel, new();

    /// <summary>按查询配置精确计数（PostgREST <c>Content-Range</c>）。</summary>
    Task<int> CountAsync<T>(
        Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
        string userJwt,
        CancellationToken ct = default)
        where T : BaseModel, new();

    /// <summary>按查询配置导出 CSV（PostgREST 原生 <c>text/csv</c>）。</summary>
    Task<string> GetCsvAsync<T>(
        Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
        string userJwt,
        CancellationToken ct = default)
        where T : BaseModel, new();
}
