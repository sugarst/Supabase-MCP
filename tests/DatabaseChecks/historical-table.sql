create role mcp_gateway nologin noinherit;
grant authenticated to mcp_gateway;
create table if not exists public.orders
(
    id         uuid primary key default gen_random_uuid(),
    user_id    uuid           not null,
    tenant_id  text,
    status     text           not null default 'created',
    amount     numeric(12, 2) not null default 0,
    created_at timestamptz    not null default now()
);
