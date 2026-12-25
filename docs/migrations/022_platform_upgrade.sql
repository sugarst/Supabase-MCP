-- Shared forward step. Existing installs must have completed 020 and 021.
-- No business table, grant, audit event or identity state is copied or deleted.
begin;
do $$ begin
    if to_regclass('mcp_identity.read_revocations') is null
        or to_regprocedure('mcp_identity.apply(text,jsonb)') is null
        or not exists (
            select from pg_constraint c where c.conrelid='mcp_private.audit_workloads'::regclass
            and c.contype='p' and pg_get_constraintdef(c.oid)='PRIMARY KEY (service, tool)'
        ) or not exists (
            select from pg_trigger where tgrelid='mcp_private.audit_events'::regclass
            and tgfoid='mcp_private.check_workload_audit()'::regprocedure and tgenabled in ('O','A')
        ) then
        raise exception 'Incomplete identity or audit migrations';
    end if;
    if to_regprocedure('public.mcp_run_sql(text)') is not null then
        revoke execute on function public.mcp_run_sql(text) from public, anon, authenticated;
        if has_function_privilege('authenticated','public.mcp_run_sql(text)','execute') or
           has_function_privilege('anon','public.mcp_run_sql(text)','execute') then
            raise exception 'Inherited legacy SQL permission';
        end if;
    end if;
end $$;

-- New entries must opt in. Do not re-enable or change existing registrations.
alter table public.mcp_exposed_tables alter column exposed set default false;
revoke all on public.mcp_exposed_tables from public,anon,authenticated,mcp_gateway;
revoke all on mcp_private.audit_workloads from public,anon,authenticated,mcp_readonly,mcp_gateway,mcp_audit_writer;

-- An intent and a result may be written by different replicas. Only the same
-- service, call, tool and confirmation can complete an intent.
create or replace view mcp_private.open_intents as
select i.service,i.call_id,i.tool,i.received_at
from mcp_private.audit_events i
where i.phase='intent' and not exists (
    select from mcp_private.audit_events r
    where (r.service,r.call_id,r.tool,r.confirmation_ref)=(i.service,i.call_id,i.tool,i.confirmation_ref)
      and r.actor_ref is not distinct from i.actor_ref and r.trace_id is not distinct from i.trace_id
      and r.phase='result' and r.outcome <> 'outcome_unknown'
);
revoke all on mcp_private.open_intents from public,anon,authenticated;
grant select on mcp_private.open_intents to mcp_audit_reader;

-- Move complete calls in one transaction. Never split an intent/result pair.
-- Keep incomplete or uncertain calls online until manual reconciliation.
create or replace function mcp_private.archive_audit_batch() returns bigint
language sql security definer set search_path=pg_catalog as $$
    with eligible as (
        select r.service,r.call_id from mcp_private.audit_events r
        where r.phase='result' and r.outcome<>'outcome_unknown'
          and not exists (
              select from mcp_private.open_intents i
              where (i.service,i.call_id)=(r.service,r.call_id)
          )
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
