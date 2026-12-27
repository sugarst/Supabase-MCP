-- Optional, after order-read. The allow_write flag stays off until approval.
begin;
alter table public.orders enable row level security;
grant insert, update, delete on public.orders to authenticated;
revoke insert, update, delete, truncate on public.orders from public, anon;
revoke truncate on public.orders from authenticated;
drop policy if exists orders_mcp_insert on public.orders;
drop policy if exists orders_mcp_update on public.orders;
drop policy if exists orders_mcp_delete on public.orders;
create policy orders_mcp_insert on public.orders for insert to authenticated with check (true);
create policy orders_mcp_update on public.orders for update to authenticated using (true) with check (true);
create policy orders_mcp_delete on public.orders for delete to authenticated using (true);

create or replace function mcp_private.order_writable(owner_id uuid, tenant text)
returns boolean language sql stable security invoker set search_path = pg_catalog as $$
    select mcp_private.exposed('orders', true)
        and auth.uid() = owner_id
        and tenant is not distinct from nullif(auth.jwt()->>'tenant_id', '')
        and lower(coalesce(auth.jwt()->>'read_only','false')) = 'false'
$$;
revoke all on function mcp_private.order_writable(uuid,text) from public, anon;
grant execute on function mcp_private.order_writable(uuid,text) to authenticated;

drop policy if exists orders_mcp_insert_scope on public.orders;
drop policy if exists orders_mcp_update_scope on public.orders;
drop policy if exists orders_mcp_delete_scope on public.orders;
create policy orders_mcp_insert_scope on public.orders as restrictive for insert to authenticated
    with check (mcp_private.order_writable(user_id, tenant_id));
create policy orders_mcp_update_scope on public.orders as restrictive for update to authenticated
    using (mcp_private.order_writable(user_id, tenant_id))
    with check (mcp_private.order_writable(user_id, tenant_id));
create policy orders_mcp_delete_scope on public.orders as restrictive for delete to authenticated
    using (mcp_private.order_writable(user_id, tenant_id));
alter table public.orders alter column user_id set default auth.uid();
alter table public.orders alter column tenant_id set default nullif(auth.jwt()->>'tenant_id','');
create policy orders_role_insert on public.orders as restrictive for insert to authenticated
    with check ((select mcp_private.permitted(array['writer'])));
create policy orders_role_update on public.orders as restrictive for update to authenticated
    using ((select mcp_private.permitted(array['writer'])))
    with check ((select mcp_private.permitted(array['writer'])));
create policy orders_role_delete on public.orders as restrictive for delete to authenticated
    using ((select mcp_private.permitted(array[]::text[])));

-- Keep the implementations out of the exposed schema. The wrappers retain caller RLS.
notify pgrst, 'reload schema';
commit;
