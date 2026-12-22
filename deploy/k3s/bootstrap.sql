\set ON_ERROR_STOP on
begin;

create table if not exists public.orders (
    id uuid primary key default gen_random_uuid(),
    user_id uuid not null,
    tenant_id text,
    status text not null default 'created',
    amount numeric(12,2) not null default 0,
    created_at timestamptz not null default now()
);
comment on table public.orders is '订单表：记录客户下单信息';
alter table public.orders enable row level security;

create table if not exists public.mcp_exposed_tables (
    schema_name text not null,
    table_name text not null,
    exposed boolean not null default true,
    allow_write boolean not null default false,
    created_at timestamptz not null default now(),
    primary key (schema_name, table_name)
);
revoke all on public.mcp_exposed_tables from public, anon, authenticated;

do $$
begin
    if not exists (select from pg_roles where rolname = 'mcp_readonly') then
        create role mcp_readonly login noinherit nosuperuser nocreatedb nocreaterole noreplication nobypassrls;
        comment on role mcp_readonly is 'generic-mcp isolated metadata reader';
    elsif not exists (
        select from pg_roles r
        where r.rolname = 'mcp_readonly'
          and shobj_description(r.oid, 'pg_authid') = 'generic-mcp isolated metadata reader'
          and not (r.rolsuper or r.rolbypassrls or r.rolcreaterole or r.rolcreatedb or r.rolreplication)
          and not exists (select from pg_auth_members m where m.member = r.oid)
    ) then
        raise exception 'Existing mcp_readonly role is outside this deployment';
    end if;
end
$$;

alter role mcp_readonly password :'mcp_password';
alter role mcp_readonly connection limit 16;
alter role mcp_readonly set default_transaction_read_only = on;
alter role mcp_readonly set statement_timeout = '5s';

grant connect on database postgres to mcp_readonly;
grant usage on schema public to mcp_readonly;
grant select on public.orders, public.mcp_exposed_tables to mcp_readonly;

insert into public.mcp_exposed_tables (schema_name, table_name, exposed, allow_write)
values ('public', 'orders', true, false)
on conflict (schema_name, table_name) do update set allow_write = false;

commit;
