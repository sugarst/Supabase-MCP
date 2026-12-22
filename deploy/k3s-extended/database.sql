\set ON_ERROR_STOP on
-- Run once as supabase_admin against a new mcp_extended database created from template0.
begin;
do $$ begin
    if current_database() <> 'mcp_extended' or to_regclass('public.orders') is not null then
        raise exception 'Expected an empty mcp_extended database';
    end if;
end $$;
revoke all on database mcp_extended from public;
grant connect on database mcp_extended to mcp_readonly, authenticator;
revoke create on schema public from public;
grant usage on schema public to mcp_readonly, authenticated;
create schema auth;
revoke all on schema auth from public;
grant usage on schema auth to authenticated;

-- PostgREST supplies the verified original JWT in a transaction-local setting.
create function auth.jwt() returns jsonb language sql stable set search_path = pg_catalog as $$
    select nullif(current_setting('request.jwt.claims',true),'')::jsonb
$$;
create function auth.uid() returns uuid language sql stable set search_path = pg_catalog as $$
    select nullif(auth.jwt()->>'sub','')::uuid
$$;
revoke execute on function auth.uid(),auth.jwt() from public;
grant execute on function auth.uid(),auth.jwt() to authenticated;

create table public.orders (
    id uuid primary key default gen_random_uuid(),
    user_id uuid not null default auth.uid(),
    tenant_id text default nullif(auth.jwt()->>'tenant_id',''),
    status text not null default 'created',
    amount numeric(12,2) not null default 0,
    created_at timestamptz not null default now()
);
alter table public.orders enable row level security;
comment on column public.orders.user_id is '下单用户 ID，对应 auth.uid()';
comment on column public.orders.tenant_id is '租户 ID，用于多租户隔离';
comment on column public.orders.status is '订单状态：created / paid / cancelled';
comment on column public.orders.amount is '订单金额（元）';
comment on column public.orders.created_at is '下单时间';
\ir ../../docs/migrations/001_exposed_tables.sql
grant select on public.orders,public.mcp_exposed_tables to mcp_readonly;
commit;
\ir ../../docs/migrations/005_read_only_launch.sql
\ir ../../docs/migrations/optional/006_select_rows.sql
\ir ../../docs/migrations/optional/007_order_writes.sql
update public.mcp_exposed_tables set allow_write=true
    where schema_name='public' and table_name='orders' and exposed;
notify pgrst, 'reload schema';
