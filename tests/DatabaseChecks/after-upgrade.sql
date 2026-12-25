select verify((select count(*)=1 from mcp_private.tool_roles where role_name='writer'), 'role preserved');
select verify((select count(*)=1 from public.orders where amount=123), 'business records preserved');
select verify((select count(*)=1 from mcp_identity.bindings b join mcp_identity.sessions s on b.id=s.binding
    join mcp_identity.credentials c on c.session_id=s.id join mcp_identity.grants g on g.session_id=s.id
    where b.principal='p' and s.login='l' and c.generation=7 and c.sealed='sealed-fixture'
    and g.sealed='grant-fixture' and g.consumed_at is null), 'session, grant and credential preserved');
select verify(exists(select from mcp_identity.read_revocations where principal='blocked'), 'revocation retained');
select verify(exists(select from mcp_private.audit_events where service='order')
    and exists(select from mcp_private.audit_archive where service='order'), 'audit and archive retained');
select verify(exists(select from mcp_private.audit_workloads where service='order' and tool='check_order'),
    'active workload preserved');
select verify((select exposed and not allow_write from public.mcp_exposed_tables where table_name='orders'),
    'read-only registration preserved');
