-- Run once after 025. Short-lived, opaque, single-origin management sessions.
begin;
create table mcp_identity.portal_sessions (
    digest text primary key check (digest ~ '^[0-9a-f]{64}$'),
    pending boolean not null, sealed text not null, expires timestamptz not null,
    callback text, callback_until timestamptz,
    check ((callback is null)=(callback_until is null))
);
create index on mcp_identity.portal_sessions(expires);
revoke all on mcp_identity.portal_sessions from public,anon,authenticated,mcp_delegation_runtime,mcp_identity_operator;

create function mcp_identity.portal(op text,p jsonb) returns jsonb
language plpgsql security definer set search_path=pg_catalog,mcp_identity,pg_temp as $$
declare
    key text := p->>'digest';
    subject text := p->>'principal';
    result jsonb;
    b bindings%rowtype;
    a personal_authorizations%rowtype;
    sid uuid;
    moment timestamptz := clock_timestamp();
begin
    if not exists(select from guard_policy where required) then return null; end if;
    if op='portal_keys' then
        return to_jsonb(not exists(select from portal_sessions where expires>moment and
            (not (p->'ids' ? split_part(sealed,'.',1)) or
                (callback_until>moment and not (p->'ids' ? split_part(callback,'.',1))))));
    elsif op in ('portal_begin','portal_open') then
        insert into portal_sessions(digest,pending,sealed,expires) values
            (key,op='portal_begin',p->>'sealed',case when op='portal_begin' then moment+interval '3 minutes'
             else least(moment+interval '10 minutes',to_timestamp((p->>'until')::bigint)) end);
        return 'true';
    elsif op='portal_take' then
        delete from portal_sessions where digest=key and pending and expires>moment returning to_jsonb(sealed) into result;
        return result;
    elsif op='portal_read' then
        return (select jsonb_build_object('sealed',sealed,'ready',coalesce(callback_until>moment,false))
            from portal_sessions where digest=key and not pending and expires>moment);
    elsif op='portal_close' then
        delete from portal_sessions where digest=key;
        return 'true';
    elsif op='portal_take_code' then
        select to_jsonb(callback) into result from portal_sessions
            where digest=key and not pending and least(expires,callback_until)>moment and callback is not null for update;
        if found then update portal_sessions set callback=null,callback_until=null where digest=key; end if;
        return result;
    end if;

    if subject is null or subject !~ '^[0-9a-f]{64}$' then return null; end if;
    perform pg_advisory_xact_lock(hashtextextended(subject,24));
    if exists(select from principal_access where principal=subject and blocked)
        or exists(select from read_revocations where principal=subject) then return null; end if;
    moment := clock_timestamp();
    select * into b from bindings where principal=subject for update;
    select id into sid from sessions where binding=b.id and not b.suspended and login=p->>'login'
        and least(expires,idle_until)>moment for update;
    select * into a from personal_authorizations where binding_id=b.id and environment=p->>'patEnvironment'
        and resource=p->>'resource' and expires>moment for update;
    if op='portal_info' then
        return jsonb_build_object('bound',b.id is not null and not b.suspended,'verified',sid is not null,
            'until',a.expires,'paused',a.interrupted,'enabled',(select pat_enabled from guard_policy),
            'events',(select coalesce(jsonb_agg(e),'[]') from
               (select action,occurred_at as at from personal_events where principal=subject order by seq desc limit 8) e));
    end if;
    if sid is null or not exists(select from guard_policy where required and pat_enabled for share) then return null; end if;
    if op='portal_callback' then
        update portal_sessions set callback=p->>'callback',callback_until=moment+interval '90 seconds'
            where digest=key and not pending and expires>moment and (callback is null or callback_until<=moment)
            and exists(select from personal_challenges where session_id=sid and digest=p->>'state' and expires>moment);
        return to_jsonb(found);
    end if;
    if sid is distinct from (p->>'session')::uuid then return null; end if;
    if op='portal_current' then return to_jsonb(a.id); end if;
    if op<>'portal_renew' or a.id is null or a.id is distinct from (p->>'id')::uuid
        or b.actor is distinct from p->>'actor' or a.policy is distinct from p->>'policy'
        or not coalesce(jsonb_array_length(p->'permitted')>0,false)
        or not coalesce((p->>'until')::bigint between extract(epoch from moment)+1 and extract(epoch from moment)+2592000,false)
        or exists(select from personal_refresh where authorization_id=a.id and started>moment-interval '30 seconds')
        or exists(select from personal_tokens where authorization_id=a.id and expires>moment
                  and not (p->'permitted' @> rights)) then return null; end if;
    -- Never recreate a retired token or extend its deadline. A stale provider reply has no matching lease.
    delete from sessions where id in (select session_id from personal_sessions s
        join personal_tokens t on t.id=s.token_id where t.authorization_id=a.id);
    delete from transport_links where token_id in (select id from personal_tokens where authorization_id=a.id);
    update personal_refresh set generation=0,lease=null,started=null where authorization_id=a.id;
    update personal_authorizations set keycloak_sealed=p->>'keycloak',supabase_sealed=p->>'supabase',
        interrupted=false,permitted=p->'permitted',expires=to_timestamp((p->>'until')::bigint) where id=a.id;
    insert into personal_events(principal,authorization_id,action) values(subject,a.id,'renew');
    return 'true';
end $$;
revoke all on function mcp_identity.portal(text,jsonb) from public,anon,authenticated;
grant execute on function mcp_identity.portal(text,jsonb) to mcp_delegation_runtime;

alter function mcp_identity.cleanup() rename to cleanup_v3;
revoke all on function mcp_identity.cleanup_v3() from public,anon,authenticated,mcp_delegation_maintenance;
create function mcp_identity.cleanup() returns void language plpgsql security definer
set search_path=pg_catalog,mcp_identity,pg_temp as $$
begin
    perform cleanup_v3();
    delete from portal_sessions where digest in
        (select digest from portal_sessions where expires<=now() limit 500 for update skip locked);
    update portal_sessions set callback=null,callback_until=null where callback_until<=now();
end $$;
revoke all on function mcp_identity.cleanup() from public,anon,authenticated;
grant execute on function mcp_identity.cleanup() to mcp_delegation_maintenance;
commit;
