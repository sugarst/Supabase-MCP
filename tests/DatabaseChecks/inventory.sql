select verify((select not exposed and not allow_write from public.mcp_exposed_tables where table_name='stock_items'),
    'activation requires approval');
insert into public.stock_items(user_id,tenant_id,sku,available,private_note) values
    ('11111111-1111-1111-1111-111111111111','a','mine',2,'hidden'),
    ('11111111-1111-1111-1111-111111111111','b','other tenant',3,'hidden'),
    ('22222222-2222-2222-2222-222222222222','a','other user',4,'hidden');
set role authenticated;
set request.jwt.claims='{"sub":"11111111-1111-1111-1111-111111111111","tenant_id":"a"}';
select verify((select count(id)=0 from public.stock_items), 'disabled registration hides rows');
reset role;
update public.mcp_exposed_tables set exposed=true where table_name='stock_items';
select verify(not has_column_privilege('authenticated','public.stock_items','private_note','select')
    and not has_column_privilege('mcp_readonly','public.stock_items','private_note','select')
    and not has_column_privilege('anon','public.stock_items','id','select')
    and not has_table_privilege('authenticated','public.stock_items','update'), 'least privilege');
set role authenticated;
set request.jwt.claims='{"sub":"11111111-1111-1111-1111-111111111111","tenant_id":"a"}';
select verify((select array_agg(sku)=array['mine'] from public.stock_items), 'owner and tenant only');
set request.jwt.claims='{"sub":"11111111-1111-1111-1111-111111111111"}';
select verify((select count(id)=0 from public.stock_items), 'missing tenant');
reset role;
select verify(to_regclass('public.orders') is null, 'stock only');
insert into public.stock_items(user_id,tenant_id,sku,available,private_note)
values ('11111111-1111-1111-1111-111111111111','a','mine-2',7,'hidden');
update public.stock_items set id='bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb' where sku='other tenant';
update public.stock_items set id='cccccccc-cccc-cccc-cccc-cccccccccccc' where sku='other user';
