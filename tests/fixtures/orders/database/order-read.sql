-- Optional example for a new platform installation. No seed users, write grants or implicit activation.
begin;
create table public.orders
(
    id         uuid primary key default gen_random_uuid(),
    user_id    uuid           not null,
    tenant_id  text,
    status     text           not null default 'created',
    amount     numeric(12, 2) not null default 0,
    created_at timestamptz    not null default now()
);

comment on table public.orders is '订单表：记录客户下单信息';
comment on column public.orders.id is '订单主键';
comment on column public.orders.user_id is '下单用户 ID，对应 auth.uid()';
comment on column public.orders.tenant_id is '租户 ID，用于多租户隔离';
comment on column public.orders.status is '订单状态：created / paid / cancelled';
comment on column public.orders.amount is '订单金额（元）';
comment on column public.orders.created_at is '下单时间';
revoke all on public.orders from public,anon,authenticated,mcp_readonly,mcp_gateway;
grant select on public.orders to mcp_readonly;
insert into public.mcp_exposed_tables(schema_name,table_name,exposed,allow_write)
values ('public','orders',false,false);
alter table public.orders enable row level security;
grant select on public.orders to authenticated;
revoke select on public.orders from public, anon;

-- A permissive policy grants access to the owner. The restrictive policy also
-- applies when this deployment already has other permissive SELECT policies.
drop policy if exists orders_owner_select on public.orders;
create policy orders_owner_select on public.orders
    for select to authenticated
    using ((select auth.uid()) = user_id);

drop policy if exists orders_mcp_read_scope on public.orders;
create policy orders_mcp_read_scope on public.orders as restrictive
    for select to authenticated
    using (
        (select mcp_private.exposed('orders',false))
        and (select auth.uid()) = user_id
        and tenant_id is not distinct from nullif((select auth.jwt()) ->> 'tenant_id', '')
    );

commit;
