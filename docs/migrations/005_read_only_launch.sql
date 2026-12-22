-- Apply to existing and new read-only deployments.
begin;

do $$
begin
    if to_regprocedure('public.mcp_run_sql(text)') is not null then
        revoke execute on function public.mcp_run_sql(text) from public, anon, authenticated;
        if has_function_privilege('anon', 'public.mcp_run_sql(text)', 'EXECUTE')
            or has_function_privilege('authenticated', 'public.mcp_run_sql(text)', 'EXECUTE') then
            raise exception 'mcp_run_sql still has an inherited EXECUTE grant';
        end if;
    end if;
end
$$;

alter table public.orders enable row level security;
grant select on public.orders to authenticated;
revoke select on public.orders from public, anon;

-- A permissive policy grants access to the owner. The restrictive policy also
-- applies when this deployment already has other permissive SELECT policies.
drop policy if exists orders_owner_select on public.orders;
create policy orders_owner_select on public.orders
    for select to authenticated
    using ((select auth.uid()) = user_id);

drop policy if exists orders_mcp_read_scope on public.orders;
create policy orders_mcp_read_scope on public.orders as restrictive
    for select to authenticated
    using (
        (select auth.uid()) = user_id
        and tenant_id is not distinct from nullif((select auth.jwt()) ->> 'tenant_id', '')
    );

commit;
