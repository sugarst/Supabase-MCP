\set ON_ERROR_STOP on
-- provision.py expands the migration files and runs the whole upgrade atomically.
begin;
do $$ begin
    if current_database() <> 'postgres' or to_regclass('mcp_private.tool_roles') is not null
       or exists (select from pg_roles where rolname='mcp_gateway')
       or not exists (select from public.mcp_exposed_tables
                      where schema_name='public' and table_name='orders' and exposed and not allow_write)
       or not exists (select from pg_policies where schemaname='public' and tablename='orders'
                      and policyname='orders_mcp_read_scope' and permissive='RESTRICTIVE')
    then raise exception 'Expected the original read-only database after migration 005'; end if;
end $$;
create role mcp_gateway login noinherit nosuperuser nocreatedb nocreaterole noreplication
    nobypassrls connection limit 20 password :'mcp_gateway_password';
grant connect on database postgres to mcp_gateway;
grant authenticated to mcp_gateway;
\ir ../../docs/migrations/optional/006_select_rows.sql
\ir ../../docs/migrations/optional/007_order_writes.sql
\ir ../../docs/migrations/009_tool_rbac.sql
update public.mcp_exposed_tables set allow_write=true
    where schema_name='public' and table_name='orders' and exposed;
notify pgrst, 'reload schema';
commit;
