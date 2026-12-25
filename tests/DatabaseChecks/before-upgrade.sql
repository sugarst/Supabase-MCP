insert into mcp_private.tool_roles values ('fixture','11111111-1111-1111-1111-111111111111','writer');
insert into public.orders(user_id,tenant_id,status,amount)
values ('11111111-1111-1111-1111-111111111111','a','created',123);
insert into mcp_identity.bindings(id,principal,account,actor)
values ('22222222-2222-2222-2222-222222222222','p','u','a');
insert into mcp_identity.sessions(id,binding,login,expires,idle_until,idle_seconds)
values ('33333333-3333-3333-3333-333333333333','22222222-2222-2222-2222-222222222222','l',
        now()+interval '1 hour',now()+interval '20 minutes',1200);
insert into mcp_identity.credentials(session_id,sealed,generation)
values ('33333333-3333-3333-3333-333333333333','sealed-fixture',7);
insert into mcp_identity.grants(digest,session_id,expires,sealed)
values ('ticket','33333333-3333-3333-3333-333333333333',now()+interval '1 minute','grant-fixture');
insert into mcp_identity.read_revocations(principal) values ('blocked');
insert into mcp_private.audit_events(call_id,phase,occurred_at,service,tool,outcome,duration_ms)
values (gen_random_uuid(),'result',now(),'order','check_order','ok',1);
insert into mcp_private.audit_archive select * from mcp_private.audit_events;
