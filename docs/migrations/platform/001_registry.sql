-- Fresh database only. The provider supplies auth.uid(), auth.jwt(), anon and authenticated.
begin;
do $$ begin
    if to_regprocedure('auth.uid()') is null or to_regprocedure('auth.jwt()') is null then
        raise exception 'Missing provider identity functions';
    end if;
    if not exists (select from pg_roles where rolname='mcp_readonly') then
        create role mcp_readonly nologin noinherit;
    end if;
    if not exists (select from pg_roles where rolname='mcp_gateway') then
        create role mcp_gateway nologin noinherit;
    end if;
    if exists (select from pg_roles where rolname in ('mcp_readonly','mcp_gateway')
        and (rolsuper or rolbypassrls or rolcreaterole or rolcreatedb)) then
        raise exception 'Privileged runtime role';
    end if;
end $$;
grant usage on schema public to mcp_readonly, authenticated;
create table public.mcp_exposed_tables (
    schema_name  text    not null,
    table_name   text    not null,
    exposed      boolean not null default false,
    allow_write  boolean not null default false,
    created_at   timestamptz not null default now(),
    primary key (schema_name, table_name)
);

comment on table public.mcp_exposed_tables is
    '通用 MCP 暴露白名单：exposed 控制是否可被发现，allow_write 控制是否生成写工具';
comment on column public.mcp_exposed_tables.exposed is '是否对该 MCP 暴露';
comment on column public.mcp_exposed_tables.allow_write is '是否允许生成 insert/update/delete 工具（默认关闭）';

-- 白名单表自身不得经 PostgREST 暴露，避免泄露表清单
revoke all on public.mcp_exposed_tables from public, anon, authenticated, mcp_gateway, mcp_readonly;
grant select on public.mcp_exposed_tables to mcp_readonly;
commit;
