-- Run with psql -v ON_ERROR_STOP=1 against an isolated database after the read-only orders fixture.
begin;

do $$
begin
    if to_regprocedure('public.mcp_run_sql(text)') is not null and (
        has_function_privilege('anon', 'public.mcp_run_sql(text)', 'EXECUTE')
        or has_function_privilege('authenticated', 'public.mcp_run_sql(text)', 'EXECUTE')
    ) then
        raise exception 'legacy RPC remains callable';
    end if;
    if has_table_privilege('anon', 'public.orders', 'SELECT') then
        raise exception 'anon can directly read orders';
    end if;
end
$$;

update public.mcp_exposed_tables set exposed=true where table_name='orders';
insert into public.orders (id, user_id, tenant_id, status)
values
    ('90000000-0000-0000-0000-000000000001', '90000000-0000-0000-0000-000000000010', 'test-a', 'paid'),
    ('90000000-0000-0000-0000-000000000002', '90000000-0000-0000-0000-000000000010', 'test-b', 'paid'),
    ('90000000-0000-0000-0000-000000000003', '90000000-0000-0000-0000-000000000020', 'test-a', 'paid');

set local role authenticated;
select set_config('request.jwt.claims',
    '{"sub":"90000000-0000-0000-0000-000000000010","tenant_id":"test-a"}', true);
do $$
begin
    if (select array_agg(id order by id) from public.orders) is distinct from
        array['90000000-0000-0000-0000-000000000001'::uuid] then
        raise exception 'caller can see rows outside its owner and tenant scope';
    end if;
end
$$;

select set_config('request.jwt.claims',
    '{"sub":"90000000-0000-0000-0000-000000000020","tenant_id":"test-a"}', true);
do $$
begin
    if (select array_agg(id order by id) from public.orders) is distinct from
        array['90000000-0000-0000-0000-000000000003'::uuid] then
        raise exception 'second caller did not get its own rows exclusively';
    end if;
end
$$;

select set_config('request.jwt.claims', '{"sub":"90000000-0000-0000-0000-000000000010"}', true);
do $$
begin
    if exists (select from public.orders) then
        raise exception 'missing tenant claim can see tenant orders';
    end if;
end
$$;

rollback;
