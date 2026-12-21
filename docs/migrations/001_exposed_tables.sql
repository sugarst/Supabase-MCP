-- 001_exposed_tables.sql
-- 暴露白名单：决定哪些表/列可被通用 MCP 暴露为工具。
-- Schema 内省（SchemaIntrospector）只返回 exposed = true 的表。

create table if not exists public.mcp_exposed_tables (
    schema_name  text    not null,
    table_name   text    not null,
    exposed      boolean not null default true,
    allow_write  boolean not null default false,
    created_at   timestamptz not null default now(),
    primary key (schema_name, table_name)
);

comment on table public.mcp_exposed_tables is
    '通用 MCP 暴露白名单：exposed 控制是否可被发现，allow_write 控制是否生成写工具';
comment on column public.mcp_exposed_tables.exposed is '是否对该 MCP 暴露';
comment on column public.mcp_exposed_tables.allow_write is '是否允许生成 insert/update/delete 工具（默认关闭）';

-- 白名单表自身不得经 PostgREST 暴露，避免泄露表清单
revoke all on public.mcp_exposed_tables from anon, authenticated;

-- 示例：登记一张业务表（只读）
insert into public.mcp_exposed_tables (schema_name, table_name, exposed, allow_write)
values ('public', 'orders', true, false)
on conflict (schema_name, table_name) do nothing;

-- 工具描述来源：COMMENT ON TABLE/COLUMN 即工具 docstring
comment on table public.orders is '订单表：记录客户下单信息';
comment on column public.orders.id is '订单主键';
