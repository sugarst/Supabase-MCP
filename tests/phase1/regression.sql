begin;
set local role authenticated;
set local request.jwt.claims = '{"sub":"11111111-1111-1111-1111-111111111111","role":"authenticated","tenant_id":"tenant-a"}';
do $$
declare
    spec jsonb := '{"table":"orders","columns":["id","amount"],"filters":[{"column":"status","op":"=","value":"paid"}],"limit":2}';
begin
    if jsonb_array_length(public.mcp_select_rows(spec)) <> 1
       or public.mcp_select_rows(spec)->0->>'amount' <> '199.00'
       or public.mcp_select_rows(spec)->0 ? 'status' then raise exception 'query isolation'; end if;
    if has_function_privilege('anon','public.mcp_select_rows(jsonb)','execute')
       or has_function_privilege('authenticated','public.mcp_run_sql(text)','execute')
       or has_table_privilege('authenticated','public.mcp_exposed_tables','select')
       then raise exception 'unexpected grant'; end if;
    begin
        perform public.mcp_select_rows(spec || '{"table":"mcp_exposed_tables"}');
        raise exception 'registry exposed';
    exception when insufficient_privilege then null; end;
    begin
        insert into public.orders(user_id,tenant_id) values (auth.uid(),'tenant-a');
        raise exception 'allow_write=false ignored';
    exception when insufficient_privilege then null; end;
    if not public.mcp_consume_confirmation('abcdefghijklmnopqrstuv')
       then raise exception 'new receipt rejected'; end if;
    if public.mcp_consume_confirmation('abcdefghijklmnopqrstuv')
       then raise exception 'receipt reused'; end if;
end $$;
reset role;
update public.mcp_exposed_tables set allow_write=true where table_name='orders';
set local role authenticated;
do $$ begin
    insert into public.orders(user_id,tenant_id,status) values (auth.uid(),'tenant-a','test');
    begin
        update public.orders set tenant_id = 'tenant-b' where status = 'test';
        raise exception 'tenant changed';
    exception when insufficient_privilege then null; end;
    begin
        insert into public.orders(user_id,tenant_id) values ('22222222-2222-2222-2222-222222222222','tenant-a');
        raise exception 'wrong owner accepted';
    exception when insufficient_privilege then null; end;
    delete from public.orders where user_id <> auth.uid();
    if found then raise exception 'cross-user delete'; end if;
end $$;
set local request.jwt.claims = '{"sub":"11111111-1111-1111-1111-111111111111","tenant_id":"tenant-a","read_only":true}';
do $$ begin
    delete from public.orders;
    if found then raise exception 'read_only ignored'; end if;
end $$;
rollback;
