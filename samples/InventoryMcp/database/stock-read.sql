-- Optional inventory example for fresh installations. Approve exposure separately.
begin;
create table public.stock_items (
    id uuid primary key default gen_random_uuid(),
    sku text not null,
    available integer not null check (available >= 0),
    user_id uuid not null,
    tenant_id text not null check (tenant_id <> ''),
    private_note text,
    unique(tenant_id,user_id,sku)
);
alter table public.stock_items enable row level security;
revoke all on public.stock_items from public,anon,authenticated,mcp_readonly,mcp_gateway;
grant select(id,sku,available) on public.stock_items to authenticated,mcp_readonly;
create policy stock_visible on public.stock_items for select to authenticated using (true);
create policy stock_scope on public.stock_items as restrictive for select to authenticated
    using ((select mcp_private.exposed('stock_items',false))
        and user_id=(select auth.uid()) and tenant_id=nullif((select auth.jwt())->>'tenant_id',''));
insert into public.mcp_exposed_tables(schema_name,table_name,exposed,allow_write)
values ('public','stock_items',false,false);
notify pgrst, 'reload schema';
commit;
