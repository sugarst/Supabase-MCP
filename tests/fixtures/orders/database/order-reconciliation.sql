-- Optional after the receipt RPC and the platform audit lifecycle. DBA access only.
-- Keep both orphan receipts and orphan audit references, including archived calls.
begin;
create or replace view mcp_private.order_reconciliation as
with events as (
    select call_id,phase,tool,trace_id,actor_ref,confirmation_ref,outcome from mcp_private.audit_events
    where service='generic' and confirmation_ref is not null
    union all
    select call_id,phase,tool,trace_id,actor_ref,confirmation_ref,outcome from mcp_private.audit_archive
    where service='generic' and confirmation_ref is not null
), calls as (
    select confirmation_ref,tool,call_id,
           count(*) filter (where phase='intent') as intents,
           count(*) filter (where phase='result') as results,
           min(outcome) filter (where phase='result') as result,
           min(trace_id) as trace_id, count(distinct trace_id) as traces,
           count(trace_id) as traced, count(distinct actor_ref) as actors, count(actor_ref) as identified
    from events where tool in ('insert_orders','update_orders','delete_orders')
    group by confirmation_ref,tool,call_id
)
select coalesce(o.operation_id,c.confirmation_ref) as operation_id,
       coalesce(o.tool,c.tool) as tool,c.call_id,c.trace_id,o.committed_at,c.result,
       case when o.operation_id is null then 'missing_receipt'
            when c.call_id is null then 'missing_audit'
            when count(*) over (partition by o.operation_id)>1 then 'multiple_calls'
            when c.intents<>1 or c.results<>1 or c.traces<>1 or c.traced<>2
                 or c.actors<>1 or c.identified<>2 then 'incomplete_audit'
            when c.result<>'ok' then 'review_result'
            else 'matched' end as status
from mcp_private.order_operations o full join calls c
    on (o.operation_id,o.tool)=(c.confirmation_ref,c.tool);
revoke all on mcp_private.order_reconciliation from public,anon,authenticated,mcp_gateway,mcp_readonly,
    mcp_audit_writer,mcp_audit_reader;
commit;
