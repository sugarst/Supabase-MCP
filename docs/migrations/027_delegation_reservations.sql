-- Apply once after 026. Drain old issuers before enabling traffic on the new build.
-- A reservation protects availability only. It never authorizes a read.
begin;
create table mcp_identity.read_reservations (
    reservation uuid primary key,
    session_id uuid not null references mcp_identity.sessions(id) on delete cascade,
    generation bigint not null,
    waiting_since timestamptz,
    expires timestamptz not null
);
create index on mcp_identity.read_reservations(session_id,expires);
revoke all on mcp_identity.read_reservations from public,anon,authenticated,
    mcp_delegation_runtime,mcp_identity_operator;

alter function mcp_identity.apply_guarded(text,jsonb) rename to guarded_before_reservations;
alter function mcp_identity.apply(text,jsonb) rename to legacy_before_reservations;
revoke all on function mcp_identity.guarded_before_reservations(text,jsonb),
    mcp_identity.legacy_before_reservations(text,jsonb) from public,anon,authenticated,mcp_delegation_runtime;

create function mcp_identity.coordinated(op text,p jsonb,guarded boolean) returns jsonb
language plpgsql security definer set search_path=pg_catalog,mcp_identity,pg_temp as $$
declare
    v jsonb;
    action text := case when op='reserve' then 'authorized_session' else op end;
    pin uuid := (p->>'reservation')::uuid;
    sid uuid;
    held uuid;
begin
    if op='finish' then
        delete from read_reservations where reservation=pin and session_id=(p->>'id')::uuid;
        return to_jsonb(found);
    end if;
    -- Serialize only admission and refresh claims. No database connection or
    -- transaction is held across external calls. Revocation never waits for a pin.
    if op in ('claim','pat_claim','reserve','pat_open') then
        if p->>'principal' is null then return null; end if;
        perform pg_advisory_xact_lock(hashtextextended(p->>'principal',27));
        if op='claim' then
            select reservation into held from read_reservations
                where session_id=(p->>'id')::uuid and expires>clock_timestamp() limit 1;
        -- Both providers and all tokens under one consent share the same refresh boundary.
        elsif op='pat_claim' then
            select r.reservation into held from personal_tokens t join personal_tokens sibling using(authorization_id)
            join personal_sessions s on s.token_id=sibling.id
            join read_reservations r on r.session_id=s.session_id
            where t.id=(p->>'pat')::uuid and r.expires>clock_timestamp() limit 1;
        end if;
        if held is not null then
            -- Record the first contention only, without retaining any request history.
            update read_reservations set waiting_since=clock_timestamp()
                where reservation=held and waiting_since is null;
            return null;
        end if;
    end if;
    if op='issue' and pin is not null and not exists(
        select from read_reservations r join credentials c using(session_id)
        where r.reservation=pin and r.session_id=(p->>'id')::uuid
            and r.generation=(p->>'generation')::bigint and c.generation=r.generation
            and r.expires>clock_timestamp()
    ) then return null; end if;

    -- Retain the original guarded/legacy dispatch, including PAT, epoch,
    -- principal, binding, one-use and final live checks.
    v := case when guarded then guarded_before_reservations(action,p)
              else legacy_before_reservations(action,p) end;
    if op='reserve' or (op='pat_open' and pin is not null) then
        if v is null or pin is null then return null; end if;
        sid := (v->>'id')::uuid;
        if op='reserve' then
            if sid is distinct from (p->>'id')::uuid then return null; end if;
            if (v->>'busy')::boolean or (v->>'generation')::bigint is distinct from
                (p->>'generation')::bigint then return 'false'; end if;
            -- Logout may have removed the session since the authorization read.
            perform 1 from sessions where id=sid for key share;
            if not found then return null; end if;
        end if;
        delete from read_reservations where session_id=sid and expires<=clock_timestamp();
        -- The ingress deadline is 20s. A lost finish is harmless after this bound.
        insert into read_reservations(reservation,session_id,generation,expires)
            values(pin,sid,(v->>'generation')::bigint,clock_timestamp()+interval '25 seconds');
        if op='reserve' then return 'true'; end if;
    end if;
    return v;
end $$;
revoke all on function mcp_identity.coordinated(text,jsonb,boolean) from public,anon,authenticated,mcp_delegation_runtime;
create function mcp_identity.apply_guarded(op text,p jsonb) returns jsonb
language sql security definer set search_path=pg_catalog,mcp_identity,pg_temp
as $$select mcp_identity.coordinated(op,p,true)$$;
create function mcp_identity.apply(op text,p jsonb) returns jsonb
language sql security definer set search_path=pg_catalog,mcp_identity,pg_temp
as $$select mcp_identity.coordinated(op,p,false)$$;
revoke all on function mcp_identity.apply_guarded(text,jsonb),mcp_identity.apply(text,jsonb) from public,anon,authenticated;
grant execute on function mcp_identity.apply_guarded(text,jsonb),mcp_identity.apply(text,jsonb) to mcp_delegation_runtime;
commit;
