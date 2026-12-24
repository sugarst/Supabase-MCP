-- After 017. Stop older writers before upgrading. Never reuse an ambiguous refresh token.
begin;
lock table mcp_identity.sessions in share row exclusive mode;
with stale as (
    delete from mcp_identity.sessions
    where refreshing is not null and refresh_started is null
    returning binding
)
insert into mcp_identity.binding_events(binding,event)
select binding,'refresh_abandoned' from stale;

-- 017 assigns the timestamp after claim. Check the final state at commit.
create function mcp_identity.check_refresh_owner() returns trigger
language plpgsql security definer set search_path=pg_catalog as $$
begin
    if exists (select from mcp_identity.sessions where id=new.id
        and (refreshing is null) <> (refresh_started is null)) then
        raise exception 'inconsistent refresh lease';
    end if;
    return null;
end $$;
revoke all on function mcp_identity.check_refresh_owner() from public;
create constraint trigger consistent_refresh after insert or update of refreshing,refresh_started
on mcp_identity.sessions deferrable initially deferred
for each row execute function mcp_identity.check_refresh_owner();

-- generic.read is implicit on the gateway. A local suspension must override a still-valid token.
create table mcp_identity.read_revocations (
    principal text primary key,
    revoked_at timestamptz not null default clock_timestamp()
);
revoke all on mcp_identity.read_revocations from public,anon,authenticated,mcp_delegation_runtime;
alter function mcp_identity.apply(text,jsonb) rename to apply_v2;
revoke all on function mcp_identity.apply_v2(text,jsonb) from mcp_delegation_runtime;
create function mcp_identity.apply(op text,p jsonb) returns jsonb
language plpgsql security definer set search_path=pg_catalog,mcp_identity,pg_temp as $$
begin
    if op in ('authorized_session','issue','live') and exists(
        select from read_revocations where principal=p->>'principal'
    ) then return null; end if;
    return apply_v2(case when op='authorized_session' then 'session' else op end,p);
end $$;
revoke all on function mcp_identity.apply(text,jsonb) from public,anon,authenticated;
grant execute on function mcp_identity.apply(text,jsonb) to mcp_delegation_runtime;

grant usage on schema mcp_identity to mcp_audit_reader;
create index binding_events_retention on mcp_identity.binding_events(at_time,id);
create index binding_events_history on mcp_identity.binding_events(binding,at_time);
-- Manual, privileged batches. No automatic expiration or deletion of active bindings.
create function mcp_identity.purge_binding_events() returns bigint
language sql security definer set search_path=pg_catalog as $$
    with deleted as (
        delete from mcp_identity.binding_events where id in (
            select id from mcp_identity.binding_events
            where at_time < now()-interval '180 days'
            order by at_time,id limit 500 for update skip locked
        ) returning id
    ) select count(*) from deleted
$$;
revoke all on function mcp_identity.purge_binding_events() from public,anon,authenticated;
grant usage on schema mcp_identity to mcp_audit_archiver;
grant execute on function mcp_identity.purge_binding_events() to mcp_audit_archiver;
commit;
