begin;
select verify(not has_function_privilege('authenticated','mcp_identity.portal(text,jsonb)','execute')
    and not has_table_privilege('mcp_delegation_runtime','mcp_identity.portal_sessions','select')
    and not has_function_privilege('mcp_delegation_maintenance','mcp_identity.expire_tokens()','execute'),
    'portal roles');
update mcp_identity.guard_policy set required=true,pat_enabled=true;
set local role mcp_delegation_runtime;
do $$
declare
    key jsonb := jsonb_build_object('digest',repeat('f',64));
begin
    perform public.verify(mcp_identity.portal('portal_begin',key||'{"sealed":"test.pkce"}')='true','login start');
    perform public.verify(mcp_identity.portal('portal_read',key) is null,'challenge cannot authenticate');
    perform public.verify(mcp_identity.portal('portal_take',key)='"test.pkce"','single consumption');
    perform public.verify(mcp_identity.portal('portal_take',key) is null,'reject replay');
    perform public.verify(mcp_identity.portal('portal_open',key||jsonb_build_object('sealed','test.access',
        'until',floor(extract(epoch from now()))+90))='true','login');
    perform public.verify(mcp_identity.portal('portal_take',key) is null,'cannot consume session as state');
    perform public.verify(mcp_identity.portal('portal_keys','{"ids":["new"]}')='false','retained seal key');
    perform public.verify(mcp_identity.portal('portal_keys','{"ids":["test"]}')='true','known key');
    perform public.verify(mcp_identity.portal('portal_callback',key) is null,'no binding');
    perform public.verify(mcp_identity.portal('portal_close',key)='true','logout');
    perform public.verify(mcp_identity.portal('portal_read',key) is null,'cookie no longer valid');
end $$;
rollback;
