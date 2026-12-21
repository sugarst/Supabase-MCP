using GenericMcp.Tools;
using Supabase.Postgrest;
using Supabase.Postgrest.Interfaces;
using Supabase.Postgrest.Models;

namespace GenericMcp.Host;

/// <summary>
/// <see cref="IPostgrestTableGateway"/> 的官方包实现：以用户 JWT 构造 <c>Supabase.Client</c>，
/// 经 <c>client.Postgrest.From&lt;T&gt;()</c> 调用 PostgREST，RLS 由 PostgREST 套用。
/// </summary>
internal sealed class SupabaseTableGateway(SupabaseClientProvider provider) : IPostgrestTableGateway
{
    public async Task<IReadOnlyList<T>> GetAsync<T>(
        Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
        string userJwt,
        CancellationToken ct = default)
        where T : BaseModel, new()
    {
        var table = await CreateTableAsync(configure, userJwt);
        var response = await table.Get(ct);
        return response.Models;
    }

    public async Task<int> CountAsync<T>(
        Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
        string userJwt,
        CancellationToken ct = default)
        where T : BaseModel, new()
    {
        var table = await CreateTableAsync(configure, userJwt);
        return await table.Count(Constants.CountType.Exact, ct);
    }

    public async Task<string> GetCsvAsync<T>(
        Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
        string userJwt,
        CancellationToken ct = default)
        where T : BaseModel, new()
    {
        var table = await CreateTableAsync(configure, userJwt);
        return await table.GetCsvAsync(ct);
    }

    public async Task<T?> InsertAsync<T>(
        T row,
        string userJwt,
        CancellationToken ct = default)
        where T : BaseModel, new()
    {
        // 默认序列化会写出 null（IgnoreCondition=Never）；StripNulls 让未赋值列不参与 INSERT，走数据库默认值。
        var table = await CreateTableAsync<T>(t => t.StripNulls(), userJwt);
        var response = await table.Insert(row, cancellationToken: ct);
        return response.Models.Count > 0 ? response.Models[0] : null;
    }

    public async Task<T?> UpdateAsync<T>(
        T row,
        Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
        string userJwt,
        CancellationToken ct = default)
        where T : BaseModel, new()
    {
        var table = await CreateTableAsync<T>(t => configure(t.StripNulls()), userJwt);
        var response = await table.Update(row, cancellationToken: ct);
        return response.Models.Count > 0 ? response.Models[0] : null;
    }

    public async Task<IReadOnlyList<T>> DeleteAsync<T>(
        Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
        string userJwt,
        CancellationToken ct = default)
        where T : BaseModel, new()
    {
        var table = await CreateTableAsync(configure, userJwt);
        var response = await table.Delete(cancellationToken: ct);
        return response.Models;
    }

    private async Task<IPostgrestTable<T>> CreateTableAsync<T>(
        Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
        string userJwt)
        where T : BaseModel, new()
    {
        var client = await provider.CreateForUserAsync(userJwt);

        // client.From<T>() 返回 ISupabaseTable<T, RealtimeChannel>，其实现同时是 IPostgrestTable<T>，
        // 表名由模型上的 [Table] 特性提供（client.Postgrest.From<T>(tableName) 需要显式传表名）。
        var table = (IPostgrestTable<T>)client.From<T>();
        return configure(table);
    }
}
