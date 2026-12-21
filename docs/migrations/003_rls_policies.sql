-- 003_rls_policies.sql
-- RLS 策略示例：数据权限的最终兜底。
-- 通用 MCP 不写任何 per-tool 授权代码，权限完全由 RLS 决定。

alter table public.orders enable row level security;

-- 用户只能看到自己的订单
drop policy if exists orders_owner_select on public.orders;
create policy orders_owner_select
    on public.orders
    for select
    to authenticated
    using (auth.uid() = user_id);

-- 写操作策略（默认不开放；由 Features:Crud:Write 与白名单 allow_write 双重控制）
-- drop policy if exists orders_owner_write on public.orders;
-- create policy orders_owner_write
--     on public.orders
--     for all
--     to authenticated
--     using (auth.uid() = user_id)
--     with check (auth.uid() = user_id);

-- 多租户场景：按 tenant_id 收窄（示例）
-- using (
--     auth.uid() = user_id
--     and tenant_id = (auth.jwt() ->> 'tenant_id')::uuid
-- );

-- Keycloak 模式前置条件：
--   1) 在 Supabase 侧配置信任 Keycloak JWKS（外部 JWT 签发方）；
--   2) 由 Keycloak protocol mapper 注入 role=authenticated、sub、tenant_id 等 claims，
--      使 auth.uid() 与 auth.jwt() 能取到正确值。
--   否则 PostgREST 无法验证 Keycloak 令牌，RLS 不会生效。
