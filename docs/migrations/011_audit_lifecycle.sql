-- Optional after 010. No scheduled deletion. A DBA assigns these roles separately.
begin;
create role mcp_audit_reader nologin noinherit;
create role mcp_audit_archiver nologin noinherit;
grant usage on schema mcp_private to mcp_audit_reader,mcp_audit_archiver;
create table mcp_private.audit_archive (like mcp_private.audit_events including all);
revoke all on mcp_private.audit_archive from public,anon,authenticated,mcp_gateway,mcp_readonly,mcp_audit_writer;
grant select on mcp_private.audit_events,mcp_private.audit_archive to mcp_audit_reader;

create view mcp_private.open_intents as
select i.service,i.call_id,i.tool,i.received_at
from mcp_private.audit_events i
where i.phase='intent' and not exists (
    select 1 from mcp_private.audit_events r
    where (r.service,r.call_id)=(i.service,i.call_id) and r.phase='result'
);
revoke all on mcp_private.open_intents from public;
grant select on mcp_private.open_intents to mcp_audit_reader;

-- Move complete calls in one transaction. Never split an intent/result pair.
-- Keep incomplete or uncertain calls online until manual reconciliation.
create function mcp_private.archive_audit_batch() returns bigint
language sql security definer set search_path=pg_catalog as $$
    with eligible as (
        select r.service,r.call_id from mcp_private.audit_events r
        where r.phase='result' and r.outcome<>'outcome_unknown'
          and r.received_at < now()-interval '30 days'
          and not exists (
              select 1 from mcp_private.audit_events i
              where (i.service,i.call_id)=(r.service,r.call_id)
                and i.received_at >= now()-interval '30 days'
          )
        order by r.received_at limit 1000 for update skip locked
    ), moved as (
        delete from mcp_private.audit_events a using eligible e
        where (a.service,a.call_id)=(e.service,e.call_id) returning a.*
    ), saved as (
        insert into mcp_private.audit_archive select * from moved returning 1
    ) select count(*) from saved
$$;
revoke all on function mcp_private.archive_audit_batch() from public;
grant execute on function mcp_private.archive_audit_batch() to mcp_audit_archiver;
commit;
