-- Optional example for a dedicated writable deployment, after 006.
-- Installing this script does NOT turn on allow_write. The final switch is a separate DBA decision.
begin;
create table if not exists mcp_private.consumed (
    subject uuid not null,
    nonce text not null,
    consumed_at timestamptz not null default now(),
    primary key(subject, nonce)
);
create index if not exists consumed_at_idx on mcp_private.consumed(consumed_at);
revoke all on mcp_private.consumed from public, anon, authenticated, mcp_readonly;

-- The only privileged mutation is an atomic insert of an opaque receipt for the authenticated subject.
create or replace function public.mcp_consume_confirmation(p_nonce text)
returns boolean language plpgsql volatile security definer set search_path = pg_catalog as $$
begin
    if auth.uid() is null or p_nonce is null or p_nonce !~ '^[a-zA-Z0-9_-]{22}$' then
        raise exception 'invalid receipt';
    end if;
    delete from mcp_private.consumed where consumed_at < now() - interval '30 minutes';
    insert into mcp_private.consumed(subject, nonce) values (auth.uid(), p_nonce) on conflict do nothing;
    return found;
end $$;
revoke all on function public.mcp_consume_confirmation(text) from public, anon;
grant execute on function public.mcp_consume_confirmation(text) to authenticated;

-- Restrictive policies intersect any existing permissive policies.
-- Leave the read policy from 005 unchanged.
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
notify pgrst, 'reload schema';
commit;
