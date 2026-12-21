namespace GenericMcp.Core;

/// <summary>
/// PostgREST RPC 网关抽象。
/// <para>
/// Core 只依赖本抽象，不直接引用 <c>supabase</c> 组合包，避免把 Realtime 等重量依赖
/// 带进轻量的定开 MCP；具体实现（基于 <c>Supabase.Client</c>）由 Host 项目提供。
/// </para>
/// </summary>
public interface IPostgrestGateway
{
    /// <summary>
    /// 以指定用户 JWT 调用数据库函数，返回原始 JSON 响应。
    /// </summary>
    /// <param name="functionName">PostgREST RPC 函数名。</param>
    /// <param name="parameters">函数参数。</param>
    /// <param name="userJwt">用户 Bearer 令牌，透传后由 RLS 生效。</param>
    Task<string> RpcAsync(
        string functionName,
        IReadOnlyDictionary<string, object> parameters,
        string userJwt,
        CancellationToken ct = default);
}
