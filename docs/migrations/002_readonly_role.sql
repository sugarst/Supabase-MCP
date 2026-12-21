-- 002_readonly_role.sql
-- 只读角色：用于 Schema 内省与运维态查询。
-- 面向用户的数据访问一律走 PostgREST + 用户 JWT + RLS，不使用本角色。

do
$$
begin
    if not exists (select 1 from pg_roles where rolname = 'mcp_readonly') then
        create role mcp_readonly login;
    end if;
end
$$;

grant connect on database postgres to mcp_readonly;
grant usage on schema public to mcp_readonly;
grant select on all tables in schema public to mcp_readonly;
alter default privileges in schema public grant select on tables to mcp_readonly;

-- 白名单表允许只读角色读取（内省时用于过滤）
grant select on public.mcp_exposed_tables to mcp_readonly;

-- 严禁授予任何写权限；如需运维写操作，请另建独立角色并单独授权。
-- 连接要求：sslmode=require；事务池（6543）场景需关闭 prepared statement。
