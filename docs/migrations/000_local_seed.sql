-- 000_local_seed.sql
-- ============================================================================
-- 仅本地验证用（Docker PostgreSQL），生产环境（真实 Supabase）请跳过本文件。
--
-- 作用：
--   1) 提供 Supabase 兼容垫片：authenticated / anon 角色、auth schema、auth.uid()/auth.jwt()；
--      纯 PostgreSQL 没有这些对象，会导致 003_rls_policies.sql 与 004_run_sql_function.sql 无法执行。
--   2) 创建示例业务表 orders（含完整中文注释，即工具 docstring 来源）。
--   3) 写入两个不同用户的种子数据，用于验证 RLS 隔离。
-- ============================================================================

-- ---------------------------------------------------------------------------
-- 1. Supabase 兼容垫片
-- ---------------------------------------------------------------------------
do
$$
begin
    if not exists (select 1 from pg_roles where rolname = 'authenticated') then
        create role authenticated nologin;
    end if;

    if not exists (select 1 from pg_roles where rolname = 'anon') then
        create role anon nologin;
    end if;

    if not exists (select 1 from pg_roles where rolname = 'mcp_readonly') then
        create role mcp_readonly login;
    end if;
end
$$;

create schema if not exists auth;

-- PostgREST 通过 request.jwt.claims 传递用户上下文；此处提供等价实现，便于本地验证 RLS。
create or replace function auth.uid()
returns uuid
language sql
stable
as
$$
    select nullif(current_setting('request.jwt.claims', true)::jsonb ->> 'sub', '')::uuid;
$$;

create or replace function auth.jwt()
returns jsonb
language sql
stable
as
$$
    select coalesce(current_setting('request.jwt.claims', true)::jsonb, '{}'::jsonb);
$$;

-- ---------------------------------------------------------------------------
-- 2. 示例业务表
-- ---------------------------------------------------------------------------
create extension if not exists pgcrypto;

create table if not exists public.orders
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

-- ---------------------------------------------------------------------------
-- 3. 种子数据（两个用户，用于验证 RLS 隔离）
-- ---------------------------------------------------------------------------
insert into public.orders (user_id, tenant_id, status, amount)
select *
from (values ('11111111-1111-1111-1111-111111111111'::uuid, 'tenant-a', 'paid', 199.00),
             ('11111111-1111-1111-1111-111111111111'::uuid, 'tenant-a', 'created', 59.90),
             ('22222222-2222-2222-2222-222222222222'::uuid, 'tenant-b', 'paid', 1280.50),
             ('22222222-2222-2222-2222-222222222222'::uuid, 'tenant-b', 'cancelled', 9.99))
         as v(user_id, tenant_id, status, amount)
where not exists (select 1 from public.orders);

-- ---------------------------------------------------------------------------
-- 4. 本地权限垫片
--    Supabase 默认给 authenticated / anon 授予 public schema 读取权限，
--    纯 PostgreSQL 需显式授权，否则 003 的 RLS 策略无从验证。
-- ---------------------------------------------------------------------------
grant usage on schema public to authenticated, anon;
grant usage on schema auth to authenticated;
grant select on all tables in schema public to authenticated, anon;
alter default privileges in schema public grant select on tables to authenticated, anon;

-- 本地验证用：给只读角色设置登录密码（生产由运维单独管理）
alter role mcp_readonly with password 'mcp_readonly';
