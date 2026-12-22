-- One-time upgrade after 006 + 007, before opening the write allowlist.
-- The dedicated PostgREST session login is mcp_gateway. JWT role stays authenticated.
begin;

create table mcp_private.tool_roles (
    issuer text not null check (issuer <> ''),
    subject uuid not null,
    role_name text not null check (role_name in ('analyst','writer','integrations','admin')),
    primary key(issuer, subject, role_name)
);
revoke all on mcp_private.tool_roles from public, anon, authenticated, mcp_readonly;
grant usage on schema mcp_private to mcp_readonly;
grant select on mcp_private.tool_roles to mcp_readonly;

create function mcp_private.permitted(allowed text[])
returns boolean language sql stable security definer set search_path = pg_catalog as $$
    select session_user = 'mcp_gateway'
        and lower(coalesce(auth.jwt()->>'read_only','false')) = 'false'
        and exists (
            select from mcp_private.tool_roles
             where issuer = auth.jwt()->>'iss' and subject = auth.uid()
               and (role_name = 'admin' or role_name = any(allowed))
        )
$$;
revoke all on function mcp_private.permitted(text[]) from public, anon;
grant execute on function mcp_private.permitted(text[]) to authenticated;

-- Keep 005 and 007 owner, tenant, RLS and live allowlist checks in force.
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
alter function public.mcp_select_rows(jsonb) set schema mcp_private;
create function public.mcp_select_rows(p_spec jsonb)
returns jsonb language plpgsql stable security invoker
set search_path = pg_catalog set statement_timeout = '5s' as $$
begin
    if not mcp_private.permitted(array['analyst']) then
        raise exception 'query role required' using errcode = '42501';
    end if;
    return mcp_private.mcp_select_rows(p_spec);
end $$;

alter function public.mcp_consume_confirmation(text) set schema mcp_private;
create function public.mcp_consume_confirmation(p_nonce text)
returns boolean language plpgsql volatile security invoker set search_path = pg_catalog as $$
begin
    if not mcp_private.permitted(array['writer']) then
        raise exception 'write role required' using errcode = '42501';
    end if;
    return mcp_private.mcp_consume_confirmation(p_nonce);
end $$;
revoke all on function public.mcp_select_rows(jsonb), public.mcp_consume_confirmation(text) from public, anon;
grant execute on function public.mcp_select_rows(jsonb), public.mcp_consume_confirmation(text) to authenticated;
notify pgrst, 'reload schema';
commit;
