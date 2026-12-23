begin;
insert into mcp_private.audit_events(call_id,phase,occurred_at,received_at,service,tool,confirmation_ref,outcome,duration_ms)
select id,phase,now(),now()-interval '31 days','generic','insert_orders',repeat('A',64),outcome,1
from (values
    ('00000000-0000-0000-0000-000000000001'::uuid,'intent','intent'),
    ('00000000-0000-0000-0000-000000000001'::uuid,'result','ok'),
    ('00000000-0000-0000-0000-000000000002'::uuid,'intent','intent'),
    ('00000000-0000-0000-0000-000000000003'::uuid,'result','outcome_unknown')
) as v(id,phase,outcome);
set local role mcp_audit_archiver;
select mcp_private.archive_audit_batch();
select mcp_private.archive_audit_batch();
reset role;
set local role mcp_audit_reader;
select count(*) from mcp_private.audit_archive;
select count(*) from mcp_private.open_intents where received_at < now()-interval '5 minutes';
select count(*) from mcp_private.audit_events where outcome='outcome_unknown';
select has_function_privilege('mcp_audit_writer','mcp_private.archive_audit_batch()','EXECUTE')
    or has_function_privilege('authenticated','mcp_private.archive_audit_batch()','EXECUTE')
    or has_table_privilege('mcp_audit_archiver','mcp_private.audit_events','DELETE')
    or has_table_privilege('mcp_audit_reader','mcp_private.audit_archive','INSERT,DELETE');
rollback;
