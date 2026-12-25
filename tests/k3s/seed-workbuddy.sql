-- Development fixture only. Not a migration. Never alter or replace existing orders.
begin;
set local lock_timeout = '5s';
do $fixture$
declare
    owner_id uuid;
    added integer;
    n integer;
begin
    select id into strict owner_id from auth.users
     where lower(email) = 'mcp-test@example.com' and deleted_at is null
       and email_confirmed_at is not null and nullif(raw_app_meta_data->>'tenant_id', '') is null
     for share;
    if exists (select from mcp_private.tool_roles where subject = owner_id and role_name in ('writer','admin')) then
        raise exception 'The fixture requires the read-only test user';
    end if;
    insert into public.orders (id, user_id, tenant_id, status, amount, created_at)
    select ('dec02401-b001-4000-8000-' || lpad(i::text,12,'0'))::uuid, owner_id, null,
           (array['paid','created','cancelled','paid','created','paid'])[(i-1)%6+1],
           case i when 1 then 128.50 when 2 then 39.90 when 3 then 268.00
                  when 4 then 0.01 when 5 then 9999.99 else (i*7927%150000+100)/100.0 end::numeric(12,2),
           timestamptz '2026-12-23 09:30:00+08' - (i-1)*interval '19 hours'
      from generate_series(1,36) as g(i)
    on conflict (id) do nothing;
    get diagnostics added = row_count;
    select count(*) into n from public.orders o
      join generate_series(1,36) as g(i) on o.id = ('dec02401-b001-4000-8000-' || lpad(i::text,12,'0'))::uuid
     where user_id = owner_id and tenant_id is null;
    if n <> 36 then raise exception 'Test order ID collision'; end if;
    raise notice 'WorkBuddy orders inserted %, present %', added,n;
end
$fixture$;
commit;
