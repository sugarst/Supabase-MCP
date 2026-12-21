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

    /// <summary>插入一行并返回写入后的记录（未赋值的属性不发送，走数据库默认值）。</summary>
    Task<T?> InsertAsync<T>(
        T row,
        string userJwt,
        CancellationToken ct = default)
        where T : BaseModel, new();

    /// <summary>按条件更新一行并返回更新后的记录（仅发送已赋值的属性）。</summary>
    Task<T?> UpdateAsync<T>(
        T row,
        Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
        string userJwt,
        CancellationToken ct = default)
        where T : BaseModel, new();

    /// <summary>按条件删除记录并返回被删除的记录（PostgREST <c>return=representation</c>）。</summary>
    Task<IReadOnlyList<T>> DeleteAsync<T>(
        Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
        string userJwt,
        CancellationToken ct = default)
        where T : BaseModel, new();
}
