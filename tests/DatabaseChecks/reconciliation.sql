begin;
-- Audit transport is simulated. The three actual receipts were created in writes.sql.
select verify((select count(*)=3 from mcp_private.order_reconciliation where status='missing_audit'),
    'orphan receipts visible');
select verify(not has_table_privilege('authenticated','mcp_private.order_reconciliation','select'),
    'reconciliation is private');
insert into mcp_private.audit_events(call_id,phase,occurred_at,service,tool,trace_id,actor_ref,confirmation_ref,outcome,duration_ms)
select substr(operation_id,1,32)::uuid,phase,now(),'generic',tool,lower(substr(operation_id,1,32)),repeat('C',64),operation_id,
       case when phase='intent' then 'intent' when tool='update_orders' then 'outcome_unknown' else 'ok' end,1
from mcp_private.order_operations cross join (values ('intent'),('result')) as p(phase)
where tool<>'delete_orders' or phase='intent';
select verify((select status='matched' and trace_id=lower(substr(operation_id,1,32))
    from mcp_private.order_reconciliation where tool='insert_orders'), 'matched call');
savepoint inconsistent;
update mcp_private.audit_events set actor_ref=repeat('B',64)
where service='generic' and tool='insert_orders' and phase='result';
select verify((select status='incomplete_audit' from mcp_private.order_reconciliation where tool='insert_orders'),
    'actor mismatch is not success');
update mcp_private.audit_events set actor_ref=repeat('C',64),trace_id=null
where service='generic' and tool='insert_orders' and phase='result';
select verify((select status='incomplete_audit' from mcp_private.order_reconciliation where tool='insert_orders'),
    'missing trace is not success');
rollback to inconsistent;
select verify((select status='review_result' from mcp_private.order_reconciliation where tool='update_orders'),
    'lost response has receipt but unresolved result');
select verify((select status='incomplete_audit' from mcp_private.order_reconciliation where tool='delete_orders'),
    'missing result distinguished from success');
insert into mcp_private.audit_events(call_id,phase,occurred_at,service,tool,confirmation_ref,outcome,duration_ms)
select gen_random_uuid(),'result',now(),'generic','insert_orders',operation_id,'ok',1
from mcp_private.order_operations where tool='insert_orders';
select verify((select count(*)=2 from mcp_private.order_reconciliation where status='multiple_calls'),
    'two calls sharing a receipt never reconcile');
insert into mcp_private.audit_events(call_id,phase,occurred_at,service,tool,confirmation_ref,outcome,duration_ms)
values (gen_random_uuid(),'result',now(),'generic','insert_orders',repeat('F',64),'ok',1);
select verify((select status='missing_receipt' from mcp_private.order_reconciliation where operation_id=repeat('F',64)),
    'reported success without receipt');
commit;
