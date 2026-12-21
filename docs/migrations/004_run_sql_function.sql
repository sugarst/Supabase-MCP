-- 004_run_sql_function.sql
-- run_sql 的数据库侧入口：经 PostgREST RPC 调用，以用户 JWT 上下文执行，RLS 生效。
--
-- 安全要点：
--   1) SECURITY INVOKER：以调用者身份执行，RLS 与表权限照常生效；
--   2) 函数内二次守卫：即使应用层 SqlGuard 被绕过，仍拒绝非 SELECT / 多语句；
--   3) statement_timeout：防止慢查询拖垮连接；
--   4) 行数上限：避免一次返回过大结果集。

create or replace function public.mcp_run_sql(p_query text)
returns jsonb
language plpgsql
security invoker
set search_path = public
as
$$
declare
    v_result jsonb;
begin
    if p_query is null or btrim(p_query) = '' then
        raise exception 'query must not be empty';
    end if;

    -- 二次守卫：仅允许 SELECT / WITH 开头
    -- 注意：PostgreSQL 正则中 \b 表示退格符，单词边界必须用 \y
    if p_query !~* '^\s*(select|with)\y' then
        raise exception 'only SELECT / WITH queries are allowed';
    end if;

    -- 禁止多语句（允许结尾单个分号）
    if p_query ~ ';\s*[^[:space:]]' then
        raise exception 'multiple statements are not allowed';
    end if;

    perform set_config('statement_timeout', '5s', true);

    execute format(
        'select coalesce(jsonb_agg(t), ''[]''::jsonb) from (select * from (%s) q limit 1000) t',
        p_query)
    into v_result;

    return v_result;
end
$$;

comment on function public.mcp_run_sql(text) is
    '通用 MCP 的 run_sql 入口：SECURITY INVOKER + 只读守卫 + 超时 + 行数上限';

grant execute on function public.mcp_run_sql(text) to authenticated;

-- 严禁向本函数授予 anon 执行权限：未认证调用没有 RLS 上下文。
revoke execute on function public.mcp_run_sql(text) from anon;
