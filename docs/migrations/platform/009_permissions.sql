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

-- Public wrappers require the dedicated gateway and live role membership.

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
