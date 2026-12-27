select verify(to_regclass('public.orders') is null and to_regclass('mcp_private.order_operations') is null,
    'no business table');
select verify(to_regprocedure('public.mcp_order_revision(uuid)') is null
    and to_regprocedure('public.mcp_apply_order(text,text,text,text)') is null
    and to_regprocedure('public.mcp_order_receipt(text)') is null, 'no extension RPCs');
select verify(not exists (select from mcp_private.audit_workloads)
    and not exists (select from public.mcp_exposed_tables), 'empty registries');
select verify(has_table_privilege('mcp_readonly','public.mcp_exposed_tables','select')
    and not has_table_privilege('authenticated','public.mcp_exposed_tables','select'), 'metadata permissions');
select verify(to_regprocedure('mcp_identity.apply(text,jsonb)') is null
    and has_function_privilege('mcp_delegation_runtime','mcp_identity.apply_guarded(text,jsonb)','execute')
    and not has_table_privilege('mcp_delegation_runtime','mcp_identity.sessions','select'), 'identity separation');
