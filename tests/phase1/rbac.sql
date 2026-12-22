-- Transaction-local fixtures. Two issuers share the same subject on purpose.
begin;
insert into mcp_private.tool_roles(issuer,subject,role_name)
values ('issuer-a','11111111-1111-1111-1111-111111111111','writer');
set local request.jwt.claims = '{"iss":"issuer-a","sub":"11111111-1111-1111-1111-111111111111","tenant_id":"tenant-a"}';
set local role authenticated;
do $$ begin
    if has_table_privilege('authenticated','mcp_private.tool_roles','SELECT,INSERT,UPDATE,DELETE')
        or has_table_privilege('mcp_readonly','mcp_private.tool_roles','INSERT,UPDATE,DELETE') then
        raise exception 'role assignment exposed';
    end if;
    begin
        insert into public.orders(status) values ('direct');
        raise exception 'non-gateway write';
    exception when insufficient_privilege then null; end;
end $$;
reset role;
set local session authorization mcp_gateway;
set local role authenticated;
do $$ begin
    insert into public.orders(status) values ('writer-test');
    update public.orders set amount=15 where status='writer-test';
    if not found then raise exception 'writer update denied'; end if;
    delete from public.orders where status='writer-test';
    if found then raise exception 'writer deleted rows'; end if;
    begin
        perform public.mcp_select_rows('{"table":"orders","columns":["id"],"limit":1}');
        raise exception 'writer accessed analyst RPC';
    exception when insufficient_privilege then null; end;
end $$;
set local request.jwt.claims = '{"iss":"issuer-b","sub":"11111111-1111-1111-1111-111111111111","tenant_id":"tenant-a"}';
do $$ begin
    update public.orders set amount=16 where status='writer-test';
    if found then raise exception 'cross-issuer grant'; end if;
    begin
        perform public.mcp_consume_confirmation('abcdefghijklmnopqrstuv');
        raise exception 'reader consumed receipt';
    exception when insufficient_privilege then null; end;
end $$;
rollback;
