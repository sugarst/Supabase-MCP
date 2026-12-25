insert into mcp_private.audit_workloads values ('inventory','check_stock');
insert into mcp_private.audit_events(call_id,phase,occurred_at,service,tool,outcome,duration_ms)
values (gen_random_uuid(),'result',now(),'inventory','check_stock','ok',1);
delete from mcp_private.audit_workloads where service='inventory' and tool='check_stock';
do $$ begin
    insert into mcp_private.audit_events(call_id,phase,occurred_at,service,tool,outcome,duration_ms)
    values (gen_random_uuid(),'result',now(),'inventory','check_stock','ok',1);
    raise exception 'retired service was accepted';
exception when insufficient_privilege then null; end $$;
select verify((select count(*)=1 from mcp_private.audit_events where service='inventory'), 'history preserved');
insert into mcp_private.audit_events(call_id,phase,occurred_at,service,tool,confirmation_ref,outcome,duration_ms)
values ('44444444-4444-4444-4444-444444444444','intent',now(),'generic','example',repeat('A',64),'intent',1),
       ('44444444-4444-4444-4444-444444444444','result',now(),'generic','example',repeat('A',64),'outcome_unknown',1);
select verify(exists(select from mcp_private.open_intents where call_id='44444444-4444-4444-4444-444444444444'),
    'unknown results still need reconciliation');

-- Reusing a call id with the wrong tool or confirmation must not hide an unresolved intent.
insert into mcp_private.audit_events(call_id,phase,occurred_at,received_at,service,tool,confirmation_ref,outcome,duration_ms)
select id,phase,now()-interval '31 days',now()-interval '31 days','generic',
    case when phase='result' and n=1 then 'wrong' else 'example' end,
    repeat(case when phase='result' and n=2 then 'B' else 'A' end,64),
    case when phase='intent' then 'intent' else 'ok' end,1
from (values (1,'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'::uuid),
             (2,'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'::uuid),
             (3,'cccccccc-cccc-cccc-cccc-cccccccccccc'::uuid)) as calls(n,id)
cross join (values ('intent'),('result')) as p(phase);
select verify(mcp_private.archive_audit_batch()=2, 'archive only matching pair');
select verify((select count(*)=2 from mcp_private.open_intents where received_at<now()-interval '30 days'),
    'keep mismatched calls for reconciliation');
