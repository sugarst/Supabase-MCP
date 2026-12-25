-- After 023. One identity store per environment. Never accept principal IDs from a public request.
begin;
create role mcp_identity_operator nologin;
grant usage on schema mcp_identity to mcp_identity_operator;

-- DBA-only activation after the last unguarded replica has drained.
create table mcp_identity.guard_policy (
    singleton boolean primary key default true check (singleton),
    required boolean not null default false
);
insert into mcp_identity.guard_policy default values;
revoke all on mcp_identity.guard_policy from public,anon,authenticated,mcp_delegation_runtime,mcp_identity_operator;

-- Keep the fence after unlink, re-verification and release of a temporary block.
create table mcp_identity.principal_access (
    principal text primary key check (principal ~ '^[0-9a-f]{64}$'),
    revision bigint not null default 0,
    cutoff_ms bigint not null default 0,
    blocked boolean not null default false
);
create table mcp_identity.access_events (
    principal text not null, revision bigint not null, cutoff_ms bigint not null,
    reason text not null check (reason in ('provider','block','release')),
    occurred_at timestamptz not null default clock_timestamp(),
    primary key(principal,revision)
);
create table mcp_identity.personal_authorizations (
    id uuid primary key,
    binding_id uuid not null references mcp_identity.bindings(id) on delete cascade,
    resource text not null check (length(resource) between 1 and 2048),
    expires timestamptz not null,
    keycloak_sealed text not null,
    supabase_sealed text not null,
    unique(binding_id,resource)
);
revoke all on mcp_identity.principal_access, mcp_identity.access_events, mcp_identity.personal_authorizations
    from public, anon, authenticated, mcp_delegation_runtime, mcp_identity_operator;

create index on mcp_identity.personal_authorizations(expires);
alter function mcp_identity.cleanup() rename to cleanup_v1;
revoke all on function mcp_identity.cleanup_v1() from public,anon,authenticated,mcp_delegation_maintenance;
create function mcp_identity.cleanup() returns void language plpgsql security definer
set search_path=pg_catalog,mcp_identity,pg_temp as $$
begin
    perform cleanup_v1();
    delete from personal_authorizations where id in (
        select id from personal_authorizations where expires<=now() limit 500 for update skip locked);
end $$;
revoke all on function mcp_identity.cleanup() from public,anon,authenticated;
grant execute on function mcp_identity.cleanup() to mcp_delegation_maintenance;

-- Both control paths take the same principal lock before the binding. Only a newer
-- provider event may advance the watermark. It cannot clear an operator block.
create function mcp_identity.fence(subject text, event_ms bigint, deny boolean, expected bigint)
returns bigint language plpgsql security definer set search_path=pg_catalog,mcp_identity,pg_temp as $$
declare
    a principal_access%rowtype;
    b uuid;
    observed bigint := floor(extract(epoch from clock_timestamp())*1000)::bigint;
begin
    if subject is null or subject !~ '^[0-9a-f]{64}$' then raise exception 'Invalid subject'; end if;
    perform pg_advisory_xact_lock(hashtextextended(subject, 24));
    insert into principal_access(principal) values(subject) on conflict do nothing;
    select * into strict a from principal_access where principal=subject for update;
    if deny is null then
        if event_ms is null or event_ms<=0 or event_ms>observed+30000 then raise exception 'Invalid event'; end if;
        if event_ms<=a.cutoff_ms then return a.revision; end if;
    else
        if expected is distinct from a.revision then raise exception 'Stale identity revision'; end if;
        if deny=a.blocked then return a.revision; end if;
        event_ms := greatest(a.cutoff_ms,observed);
    end if;
    update principal_access set revision=revision+1, cutoff_ms=event_ms, blocked=coalesce(deny,blocked)
        where principal=subject returning * into a;
    select id into b from bindings where principal=subject for update;
    if found then
        update bindings set suspended=true where id=b;
        delete from personal_authorizations where binding_id=b;
        delete from sessions where binding=b; -- cascading credentials and grants
    end if;
    insert into access_events(principal,revision,cutoff_ms,reason) values
        (subject,a.revision,a.cutoff_ms,case when deny is null then 'provider' when deny then 'block' else 'release' end);
    return a.revision;
end $$;
revoke all on function mcp_identity.fence(text,bigint,boolean,bigint) from public,anon,authenticated,mcp_delegation_runtime;

create function mcp_identity.set_principal_block(subject text, deny boolean, expected bigint)
returns bigint language sql strict security definer set search_path=pg_catalog,mcp_identity,pg_temp as $$
    select mcp_identity.fence(subject,null,deny,expected)
$$;
revoke all on function mcp_identity.set_principal_block(text,boolean,bigint) from public,anon,authenticated,mcp_delegation_runtime;
grant execute on function mcp_identity.set_principal_block(text,boolean,bigint) to mcp_identity_operator;
grant select on mcp_identity.access_events to mcp_identity_operator;

-- The public runtime may report a newer invalidation, never release a block.
alter function mcp_identity.apply(text,jsonb) rename to apply_v4;
revoke all on function mcp_identity.apply_v4(text,jsonb) from public,anon,authenticated,mcp_delegation_runtime;
create function mcp_identity.apply_guarded(op text,p jsonb) returns jsonb
language plpgsql security definer set search_path=pg_catalog,mcp_identity,pg_temp as $$
declare
    subject text := p->>'principal';
    a principal_access%rowtype;
    b uuid;
    result jsonb;
    observed bigint := (p->>'eventMs')::bigint;
begin
    if op='keys' then
        if jsonb_typeof(p->'ids') is distinct from 'array' then return 'false'; end if;
        if exists(select from personal_authorizations where expires>clock_timestamp() and
            (not (p->'ids' ? split_part(keycloak_sealed,'.',1)) or
             not (p->'ids' ? split_part(supabase_sealed,'.',1)))) then return 'false'; end if;
        return apply_v4(op,p);
    end if;
    if op in ('catalog','quota','peek') then return apply_v4(op,p); end if;
    if subject is null then return null; end if;
    if op='observe' and observed>0 and not exists(
        select from principal_access where principal=subject and cutoff_ms>=observed
    ) then
        perform mcp_identity.fence(subject,observed,null,null);
    else
        perform pg_advisory_xact_lock_shared(hashtextextended(subject, 24));
    end if;
    select * into a from principal_access where principal=subject;
    if coalesce(a.blocked,false) or (op not in ('logout','unlink','abandon','suspend','revoke_authorization')
        and exists(select from read_revocations where principal=subject)) then
        return null;
    end if;
    -- A successful empty/truncated upstream response cannot erase known history.
    if op='observe' and p ? 'authTime' and exists(select from access_events
        where principal=subject and reason='provider' and cutoff_ms>coalesce(observed,0))
        then return null; end if;
    if op in ('observe','link') and a.cutoff_ms>0 and
       coalesce((p->>'authTime')::bigint,0)<=a.cutoff_ms/1000 then return null; end if;
    if op='observe' then return to_jsonb(coalesce(a.revision,0)); end if;
    if op in ('authorize','authorization','revoke_authorization') then
        select x.id into b from bindings x join sessions y on y.binding=x.id
            where x.principal=subject and not x.suspended and x.actor=p->>'actor'
              and y.id=(p->>'session')::uuid and y.login=p->>'login'
              and least(y.expires,y.idle_until)>clock_timestamp() for update of x;
        if not found then return null; end if;
        if op='authorize' then
            if (p->>'until')::bigint not between extract(epoch from clock_timestamp())+1
                   and extract(epoch from clock_timestamp())+2592000 then return null; end if;
            delete from personal_authorizations where binding_id=b and resource=p->>'resource'
                and expires<=clock_timestamp();
            insert into personal_authorizations(id,binding_id,resource,expires,keycloak_sealed,supabase_sealed)
                values((p->>'id')::uuid,b,p->>'resource',to_timestamp((p->>'until')::bigint),
                    p->>'keycloak',p->>'supabase') on conflict do nothing;
            return to_jsonb(found);
        elsif op='authorization' then
            return (select jsonb_build_object('keycloak',keycloak_sealed,'supabase',supabase_sealed,
                        'until',floor(extract(epoch from expires))::bigint)
                from personal_authorizations where id=(p->>'id')::uuid and binding_id=b
                    and resource=p->>'resource' and expires>clock_timestamp());
        end if;
        delete from personal_authorizations where id=(p->>'id')::uuid and binding_id=b and resource=p->>'resource';
        return to_jsonb(found);
    end if;
    result := apply_v4(op,p);
    if op='suspend' and result='true' then
        delete from personal_authorizations where binding_id in (select id from bindings where principal=subject);
    end if;
    return result;
end $$;
-- Unguarded replicas use the old entry point. They cannot read a personal authorization
-- or become ready after cutover. The runtime must not be able to reset this policy.
create function mcp_identity.apply(op text,p jsonb) returns jsonb
language plpgsql security definer set search_path=pg_catalog,mcp_identity,pg_temp as $$
begin
    if not exists(select from guard_policy where not required) or
       op in ('observe','authorize','authorization','revoke_authorization') then return null; end if;
    return apply_guarded(op,p);
end $$;
revoke all on function mcp_identity.apply(text,jsonb),mcp_identity.apply_guarded(text,jsonb)
    from public,anon,authenticated;
grant execute on function mcp_identity.apply(text,jsonb),mcp_identity.apply_guarded(text,jsonb)
    to mcp_delegation_runtime;
commit;
