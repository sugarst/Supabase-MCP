-- Separate transactions model a committed write whose HTTP response was lost.
insert into mcp_private.tool_roles values
    ('fixture','11111111-1111-1111-1111-111111111111','writer'),
    ('fixture','22222222-2222-2222-2222-222222222222','writer') on conflict do nothing;
update public.mcp_exposed_tables set exposed=true,allow_write=true where table_name='orders';
grant authenticated to mcp_gateway;
set session authorization mcp_gateway;
set role authenticated;
set request.jwt.claims='{"sub":"11111111-1111-1111-1111-111111111111","iss":"fixture","tenant_id":"a"}';
begin;
select public.mcp_apply_order(repeat('x',22),'insert_orders',
    '{"id":"55555555-5555-5555-5555-555555555555","amount":13.50}', '');
commit;
select verify(public.mcp_order_receipt(upper(encode(sha256(convert_to(repeat('x',22),'UTF8')),'hex')))
    ->>'status'='committed','receipt after lost response');
do $$ begin
    perform public.mcp_apply_order(repeat('x',22),'insert_orders','{"amount":13.50}', '');
    raise exception 'replayed write';
exception when raise_exception then
    if sqlerrm <> 'confirmation already consumed' then raise; end if;
end $$;
set request.jwt.claims='{"sub":"22222222-2222-2222-2222-222222222222","iss":"fixture","tenant_id":"a"}';
select verify(public.mcp_order_receipt(upper(encode(sha256(convert_to(repeat('x',22),'UTF8')),'hex')))
    ->>'status'='unknown','another writer cannot see receipt');
set request.jwt.claims='{"sub":"11111111-1111-1111-1111-111111111111","iss":"fixture","tenant_id":"b"}';
select verify(public.mcp_order_receipt(upper(encode(sha256(convert_to(repeat('x',22),'UTF8')),'hex')))
    ->>'status'='unknown','another tenant cannot see receipt');
set request.jwt.claims='{"sub":"11111111-1111-1111-1111-111111111111","iss":"fixture","tenant_id":"a"}';
do $$ declare
    target uuid := '55555555-5555-5555-5555-555555555555';
    rev text := public.mcp_order_revision(target)->>'revision';
    args text := jsonb_build_object('id',target,'status','paid')::text;
begin
    perform public.mcp_apply_order(repeat('y',22),'update_orders',args,rev);
    begin
        perform public.mcp_apply_order(repeat('z',22),'update_orders',args,rev);
        raise exception 'stale revision accepted';
    exception when no_data_found then null; end;
    begin
        perform public.mcp_apply_order(repeat('d',22),'delete_orders',args,public.mcp_order_revision(target)->>'revision');
        raise exception 'writer deleted order';
    exception when no_data_found or insufficient_privilege then null; end;
end $$;
reset role;
reset session authorization;
select verify((select count(*)=2 from mcp_private.order_operations), 'only committed operations leave receipts');
select verify((select count(*)=2 from mcp_private.consumed), 'failed transactions rolled back');
select verify((select status='paid' from public.orders where id='55555555-5555-5555-5555-555555555555'),
    'update persisted');
insert into mcp_private.tool_roles values ('fixture','11111111-1111-1111-1111-111111111111','admin');
set session authorization mcp_gateway;
set role authenticated;
set request.jwt.claims='{"sub":"11111111-1111-1111-1111-111111111111","iss":"fixture","tenant_id":"a"}';
select verify(public.mcp_apply_order(repeat('d',22),'delete_orders',
    '{"id":"55555555-5555-5555-5555-555555555555"}',
    public.mcp_order_revision('55555555-5555-5555-5555-555555555555')->>'revision')
    ->>'deletedCount'='1','admin can confirm deletion after failed writer transaction');
select verify(public.mcp_order_receipt(upper(encode(sha256(convert_to(repeat('d',22),'UTF8')),'hex')))
    ->>'status'='committed','delete receipt survives its row');
reset role;
reset session authorization;
select verify((select count(*)=3 from mcp_private.order_operations), 'one receipt per committed operation');
select verify((select count(*)=3 from mcp_private.consumed), 'one nonce per committed operation');
select verify(not exists(select from public.orders where id='55555555-5555-5555-5555-555555555555'), 'row deleted');
update public.mcp_exposed_tables set allow_write=false where table_name='orders';
set session authorization mcp_gateway;
set role authenticated;
set request.jwt.claims='{"sub":"11111111-1111-1111-1111-111111111111","iss":"fixture","tenant_id":"a"}';
select verify(public.mcp_order_receipt(upper(encode(sha256(convert_to(repeat('x',22),'UTF8')),'hex')))
    ->>'status'='unknown','revoked receipt access');
reset role;
reset session authorization;
