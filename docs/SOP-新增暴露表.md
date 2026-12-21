# SOP：新增暴露表

> 目标读者：负责把业务表接入通用 MCP 的开发 / DBA。
> 前置：`docs/migrations/001`–`004` 已执行完毕；按表工具需 `tools/GenericMcp.Generator` 重新生成（步骤 5）；
> 写工具另需写权限与 MRTR 客户端（见步骤 2、步骤 3 与 `docs/MRTR-写操作确认流程.md`）。

通用 MCP **不会**自动暴露数据库里的所有表。一张表要被 Agent 看见，必须同时满足三件事：

| # | 条件 | 落地位置 | 不满足的后果 |
| --- | --- | --- | --- |
| 1 | 登记进白名单 | `public.mcp_exposed_tables.exposed = true` | `list_tables` / `describe_table` / `export_table_csv` 全部看不到这张表 |
| 2 | 开启 RLS 且有策略 | 表上 `enable row level security` + `policy` | 用户态查询返回 0 行（不报错），**这是最常见的"表是空的"误判** |
| 3 | 授予 `authenticated` 读权限 | `grant select on ... to authenticated` | PostgREST 报 `permission denied for table` |

只做 1 不做 2/3，Agent 会"看得见表、查不出数"，排查成本很高。请按顺序做完三步。

---

## 步骤 1：确认表已开启 RLS

```sql
-- 查看 RLS 状态与现有策略
select relname, relrowsecurity
from pg_class
where relname = 'orders';

select policyname, cmd, roles, qual
from pg_policies
where tablename = 'orders';
```

若 `relrowsecurity = false`，必须先开启并补策略。**没有策略的 RLS 会让所有用户看到 0 行。**

```sql
alter table public.orders enable row level security;

create policy orders_owner_select
    on public.orders
    for select
    to authenticated
    using (auth.uid() = user_id);
```

多租户表需要同时按 `tenant_id` 收窄：

```sql
create policy orders_tenant_select
    on public.orders
    for select
    to authenticated
    using (
        auth.uid() = user_id
        and tenant_id = (auth.jwt() ->> 'tenant_id')
    );
```

> ⚠️ **Keycloak 模式**：`auth.uid()` / `auth.jwt()` 取的是 PostgREST 透传的 JWT claims。
> 必须先完成：① Supabase 侧信任 Keycloak JWKS；② Keycloak protocol mapper 注入
> `role=authenticated`、`sub`、`tenant_id`。否则 RLS 永远返回 0 行。
> 详见方案文档 5.x 鉴权章节。

---

## 步骤 2：授予 `authenticated` 读权限

RLS 策略只决定"能看哪些行"，表级 `GRANT` 决定"能不能碰这张表"。两者都要有。

```sql
grant usage on schema public to authenticated;
grant select on public.orders to authenticated;

-- 显式拒绝未认证访问
revoke all on public.orders from anon;
```

若需要开放写工具（`insert_` / `update_` / `delete_`），还要额外满足：

```sql
grant insert, update, delete on public.orders to authenticated;

-- 写策略需按业务自行设计（例如只允许改自己的订单）；以下仅为示例
create policy orders_owner_update on public.orders
    for update to authenticated
    using (auth.uid() = user_id) with check (auth.uid() = user_id);

create policy orders_owner_delete on public.orders
    for delete to authenticated
    using (auth.uid() = user_id);
```

并且：① `mcp_exposed_tables.allow_write = true`；② 重新运行生成器产出写工具；
③ `Features:Crud:Write = true`；④ 客户端支持 MCP `2026-07-28` 的 MRTR 确认（每次写操作仍需用户确认）。
读工具不需要这些额外步骤。

---

## 步骤 3：登记白名单

```sql
insert into public.mcp_exposed_tables (schema_name, table_name, exposed, allow_write)
values ('public', 'orders', true, false)
on conflict (schema_name, table_name) do update
set exposed = excluded.exposed,
    allow_write = excluded.allow_write;
```

字段含义：

| 列 | 说明 |
| --- | --- |
| `exposed` | `false` = 紧急下线这张表，工具侧立即不可见（无需重启、无需改代码） |
| `allow_write` | 是否允许生成写工具（`insert_` / `update_` / `delete_`）。为 `false` 时生成器不产出写工具，运行期写工具也会拒绝；为 `true` 时仍需 `Features:Crud:Write=true` + 每次 MRTR 用户确认 |

**下线一张表**：

```sql
update public.mcp_exposed_tables set exposed = false
where schema_name = 'public' and table_name = 'orders';
```

---

## 步骤 4：补齐表与列注释（决定工具好不好用）

通用 MCP 的工具描述直接取自数据库注释。**没有注释的表，Agent 只能靠表名猜语义，准确率会明显下降。**

```sql
comment on table public.orders is '订单表：记录客户下单信息';
comment on column public.orders.id is '订单主键';
comment on column public.orders.user_id is '下单用户 ID，对应 auth.uid()';
comment on column public.orders.status is '订单状态：created / paid / cancelled';
comment on column public.orders.amount is '订单金额（元）';
```

写注释的三条要求：

1. **说明枚举取值**：`status` 这类字段必须列出全部合法值，否则 Agent 会瞎猜。
2. **说明单位与时区**：金额写清币种，时间写清是否 UTC。
3. **说明敏感级别**：含 PII 的列应在注释中标明，便于审计与后续收窄。

---

## 步骤 5：重新生成按表工具

白名单里的表会被 `tools/GenericMcp.Generator` 生成对应的强类型模型与工具：
`list_{table}` / `get_{table}` / `count_{table}` / `export_{table}_csv`；
`allow_write = true` 时额外生成 `insert_{table}` / `update_{table}` / `delete_{table}`（需用户确认，`update`/`delete` 仅单列主键表）。
新增或改表后必须重新生成并提交产物：

```bash
dotnet run --project tools/GenericMcp.Generator -- \
  --connection "Host=localhost;Database=postgres;Username=mcp_readonly;Password=<pwd>" \
  --output src/GenericMcp.Tools/Generated
```

生成后 `dotnet build GenericMcp.slnx` 并提交 `src/GenericMcp.Tools/Generated/` 的变化（产物纳入代码评审）。
`get_{table}` 只在表有**单列主键**时生成；复合主键或无主键表只生成 `list_` / `count_` / `export_..._csv`。

> 通用工具（`list_tables` / `describe_table` / `run_sql` / `export_table_csv`）实时读 schema，无需重新生成或重启；
> 只有按表工具需要这一步。

---

## 步骤 6：验证

通用工具无需重启服务（Schema 内省是实时查询）；按表工具在重新生成并重启后生效。用 MCP 客户端或 curl 依次确认：用 MCP 客户端或 curl 依次确认：

```bash
# 1) 表已可见
curl -s -X POST http://localhost:5180/mcp \
  -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  -H "Authorization: Bearer $TOKEN" \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"list_tables","arguments":{}}}'

# 2) 字段与注释正确
# ... "name":"describe_table","arguments":{"tableName":"orders"}

# 3) 数据能查出来且 RLS 生效（用两个不同用户的 token 对比行数）
# ... "name":"export_table_csv","arguments":{"tableName":"orders","columns":"status,amount"}
```

判定标准：

| 检查项 | 期望结果 |
| --- | --- |
| `list_tables` | 出现新表，且 `comment` 非空 |
| `describe_table` | 列顺序、类型、注释与数据库一致 |
| `export_table_csv` | 有 CSV 表头；行数与该用户 RLS 可见行数一致 |
| `list_{table}` 等按表工具 | `tools/list` 出现 4 个按表工具（`allow_write=true` 时另加 `insert_` / `update_` / `delete_`），查询同样受 RLS 约束（需 `Authorization: Bearer`） |
| 写工具 | 首轮调用返回 `input_required` 确认表单；用户确认后重试才真正执行，审计带 `ConfirmationId`（见 `docs/MRTR-写操作确认流程.md`） |
| 换另一个用户 token | 行数不同 / 数据不同 → RLS 生效 |

> 若 `export_table_csv` 只输出表头、没有任何数据行，**先查 RLS 策略**，不要怀疑导出工具。
> 用 `mcp_readonly` 直连查到数据、但用户态查不到，就是 RLS 或 `GRANT` 的问题。

---

## 常见问题

| 现象 | 原因 | 处理 |
| --- | --- | --- |
| 表在 `list_tables` 里不出现 | 未登记白名单，或 `exposed = false` | 执行步骤 3 |
| `permission denied for table` | 缺 `grant select ... to authenticated` | 执行步骤 2 |
| 表头有、数据 0 行 | RLS 未开启策略，或 JWT claims 不全 | 执行步骤 1；Keycloak 模式查 JWKS 信任与 mapper |
| 表头有、数据 0 行且用 `mcp_readonly` 直连有数据 | 同上，确认为 RLS 问题 | 同上 |
| `export_table_csv` 报"不在暴露白名单内" | 白名单未登记 | 执行步骤 3 |
| `run_sql` 报 `only SELECT / WITH queries are allowed` | 迁移 `004` 未重新应用（早期版本正则用了 `\b`） | 重新执行 `docs/migrations/004_run_sql_function.sql` |
| 敏感表误暴露 | — | `update mcp_exposed_tables set exposed = false`，即时生效 |
| 白名单已登记但 `tools/list` 无按表工具 | 未重新运行生成器，或工具未提交 | 执行步骤 5；生成时必须用能读到 `pg_index` 的连接（只读角色可用） |
| 按表工具报 `缺少有效的 Authorization: Bearer 令牌` | 请求未带用户 JWT | 加 `Authorization: Bearer <用户 JWT>`；按表工具以用户身份走 PostgREST，不支持匿名 |
| 写工具报 `写工具已关闭（Features:Crud:Write=false）` | 功能组未开启 | 配置 `Features:Crud:Write=true`（仍需逐次确认） |
| 写工具报 `allow_write=false` 或 `不在白名单内` | 表未开启写权限 / 已下线 | 步骤 3 设 `allow_write = true` 并重新生成（关闭写权限即时生效） |
| 写工具报 `需要用户确认（MRTR），当前客户端/协议版本不支持` | 客户端/协议低于 2026-07-28 | 升级客户端；该协议下每次请求需带 `_meta`（版本 + elicitation 能力），见 MRTR 文档 |
| 写工具报 `确认令牌与当前操作参数不匹配` / `已被使用` / `已过期` | 参数被改、令牌重放或用户确认超时 | 重新发起调用并让用户重新确认（令牌 TTL 由 `Confirmation:TtlSeconds` 控制） |
| 写工具报 `permission denied`（数据库侧） | 缺 `grant insert, update, delete ... to authenticated` 或写 RLS 策略 | 步骤 2 补授权与写策略 |

---

## 不要做的事

- ❌ 不要为了"让 Agent 查到数据"而 `alter table ... disable row level security`。
  这会让所有用户看到全表数据，是数据泄露事故的标准成因。
- ❌ 不要把 `public.mcp_exposed_tables` 自身登记进白名单（会泄露表清单）。
- ❌ 不要给 `anon` 授予任何业务表的权限。未认证调用没有 RLS 上下文。
- ❌ 不要在注释里写密码、密钥、内部主机名。注释会原样进入工具描述并被 Agent 读取。
