# SOP：新增暴露表

## 当前只读平台的操作路径

1. 先核对 Supabase 表结构、主键、列类型、租户策略、数据库权限及 RLS。创建表或新增数据库字段不会自动向 MCP 开放。
2. 参照[资源登记示例](../catalog/business/services.json)中的 `data.resources` 登记读与导出范围，在[表结构示例](../catalog/combined.example.json)对应的 `tables` 节点声明 `columns`、`shape`、`metadataScopes` 和 `operations`。由[目录编译器](../tools/GenericMcp.Catalog/Business.cs)校验表与资源一一对应，单独审核每个业务工具的最小消费范围。核对生成的工具契约、数据类型、配额、原活动版本和已登记业务的依赖。新增类型或执行语义需要单独评审平台改造。
3. 首次部署按[部署指南](../deploy/k3s/README.md)执行。已有动态运行时按[目录发布与恢复步骤](../deploy/k3s/overlays/README.md)走 G 类变更。只用获批补丁预备 `catalog-live` 内的 `generic.json` 和 `delegation.json`。核对全部共享副本后完成数据库激活、逐副本确认和对账。无需生成表专用 C#、重新构建镜像或滚动共享服务。
4. 在同一个公开 `/mcp` 入口验证授权用户的发现、调用、允许列和审计。向无权用户隐藏工具并拒绝缓存名称调用，检查跨租户读取和撤权效果。业务 SDK 只读获准的消费子集。激活后需修正时使用更高修订重新审批。

详见[架构收敛方案](通用MCP能力沉淀与业务SDK、工程模板及独立发布架构收敛技术方案.md)。以下为旧流程留档，不能把其中的脚本、直接开关和重新编译步骤用于当前发布。

## 历史生成器流程

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

> 目标读者：负责把业务表接入通用 MCP 的开发 / DBA。
> 前置：按[项目部署说明](../README.md)完成只读首发迁移；按表工具需重新生成（步骤 5）。
> 首发 Host 只注册已认证的发现和按表读工具。
> 写入边界、授权和回退见[统一部署说明](../deploy/k3s/README.md)。生成写工具建议在隔离库打开 `allow_write`，在目标库完成权限审查后再切换。
>
> 新装使用[独立平台基线](Generic-MCP-数据库基线与写入扩展.md)。生成写方法后仍需逐表编写、审核并编译写入适配器。未配置适配器时不能通过通用 DML 写入。

> [009](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/009_tool_rbac.sql) 的写策略只覆盖 `orders`。新表须单独定义属主、租户、运行时白名单和列授权，并为每种写操作添加限制性 RLS。通过 `mcp_private.permitted(array['writer'])` 限制新增和更新，删除使用 `mcp_private.permitted(array[]::text[])` 仅允许 admin。用默认用户、writer、admin 分别验证目录与调用，并确认共享 REST 无法直接写入。

新表如需限制列或按操作配置读取权限，请先阅读[统一授权与列投影](Generic-MCP-统一授权与列投影.md)。在步骤 5 生成时传入 `--catalog`，Host 通过 `Catalog__File` 加载同一份只读清单。使用独立目录预览，避免全量生成清理旧表。

受控发布还需按[交付与治理](Generic-MCP-交付与治理.md)登记表和 SDK 快照，检查新增列、权限和业务依赖。仅在隔离生成库开启暴露，目标库先保持关闭，随激活事务切换。下文的直接开关命令适用于隔离库和未启用治理的兼容场景。

先区分三个检查点。`list_tables` 和 `describe_table` 读取元数据，`tools/list` 列出已编译且有权使用的工具，实际行数据由 PostgREST 以用户身份查询。前两者成功，仍可能没有业务行权限。[SchemaIntrospector](https://github.com/sugarst/Supabase-MCP/blob/ede01ed7c5d54e07ae2898f3a8309a352335f5c4/src/GenericMcp.Core/SchemaIntrospector.cs) 固定读取 `public`，基础表需要在白名单中、开启 RLS 且对内省账号可见。`list_views` 只列白名单视图名，生成器不为视图生成 CRUD。

## 步骤 1：确认表已开启 RLS

示例以 `orders` 为参照。已经安装 [005](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/005_read_only_launch.sql) 的订单表无需重复建策略。接入其他表时替换表名、策略名、属主和租户列。先审查所有 SELECT 和 ALL 策略。

```sql
select relrowsecurity from pg_class where oid = 'public.orders'::regclass;
select policyname, permissive, cmd, roles, qual, with_check
from pg_policies where schemaname = 'public' and tablename = 'orders';
```

以下仅适用于尚无这些策略、属主为 UUID 且 `tenant_id` 为 text 的示例表。像 005 一样，给属主一条允许策略，再用限制性策略同时约束属主和租户。仅并列两条允许策略会使属主条件单独满足时也能读取其他租户的数据。

```sql
alter table public.orders enable row level security;
create policy orders_owner_select on public.orders
    for select to authenticated using ((select auth.uid()) = user_id);
create policy orders_mcp_read_scope on public.orders as restrictive
    for select to authenticated using (
        (select auth.uid()) = user_id
        and tenant_id is not distinct from nullif((select auth.jwt()) ->> 'tenant_id', '')
    );
```

仅在行与令牌均无租户时允许无租户属主读取。若业务要求租户必填，应改为缺失即拒绝，并验证列类型。直接使用 Keycloak JWT 时，PostgREST 必须信任相应签发方、公钥和受众，数据库角色为 `authenticated`，`sub` 可解析为 UUID。第二阶段网关则使用绑定的 Supabase 身份读取数据。

## 步骤 2：授予 `authenticated` 读权限

RLS 策略只决定"能看哪些行"，表级 `GRANT` 决定"能不能碰这张表"。两者都要有。

```sql
grant usage on schema public to authenticated;
grant select on public.orders to authenticated;
grant select on public.orders to mcp_readonly;

-- 显式拒绝未认证访问
revoke all on public.orders from public, anon;
```

只读接入不需要写权限。注意 [002](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/002_readonly_role.sql) 包含整个 public 的 SELECT 和默认授权，现有环境应先审查范围。目标环境的 [bootstrap.sql](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/bootstrap.sql) 采用显式表授权。

---

## 步骤 3：登记白名单

新表先按只读登记。冲突时保留既有配置，核对后再决定是否重新开放，避免意外恢复已撤下的表或关闭既有写入。

```sql
insert into public.mcp_exposed_tables (schema_name, table_name, exposed, allow_write)
values ('public', 'orders', true, false)
on conflict (schema_name, table_name) do nothing;

select exposed, allow_write from public.mcp_exposed_tables
where schema_name='public' and table_name='orders';
```

字段含义：

| 列 | 说明 |
| --- | --- |
| `exposed` | `false` = 紧急下线这张表，工具侧立即不可见（无需重启、无需改代码） |
| `allow_write` | 生成时决定是否产出写方法，运行时也用于过滤目录和校验调用。只读接入设为 `false`。 |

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
新增或改表后必须重新生成并提交产物：

在本机安全注入 `MCP_SCHEMA_CONNECTION_STRING`。先在隔离库修改元数据，按表生成，避免全量运行清理其他表的产物。

```bash
dotnet run --project tools/GenericMcp.Generator -- --table orders --output src/GenericMcp.Tools/Generated
```

生成后 `dotnet build GenericMcp.slnx` 并提交 `src/GenericMcp.Tools/Generated/` 的变化（产物纳入代码评审）。
`get_{table}` 要求单列主键。写生成另需 `allow_write=true`，此时总会生成 insert，单列主键才生成 delete，另有非主键列才生成 update。目标库可保持只读直至发布审核通过。使用只读库重新生成 orders 会移除现有写方法，请检查差异。

> 发现工具实时读 Schema，无需重新生成或重启；
> 按表工具需要重新部署才能新增。撤白即时生效，全量生成时会清理已撤表的旧产物。

---

## 步骤 6：验证

通用工具无需重启服务（Schema 内省是实时查询）；按表工具在重新生成并重启后生效。用 MCP 客户端或 curl 依次确认：

```bash
# 1) 表已可见
curl -s -X POST http://localhost:5180/mcp \
  -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  -H "Authorization: Bearer $TOKEN" \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"list_tables","arguments":{}}}'

# 2) 字段与注释正确
# ... "name":"describe_table","arguments":{"tableName":"orders"}

# 3) 数据能查出来且 RLS 生效（用两个不同用户的 token 对比行数）
# ... "name":"export_orders_csv","arguments":{"limit":100}
```

判定标准：

| 检查项 | 期望结果 |
| --- | --- |
| `list_tables` | 出现新表，且 `comment` 非空 |
| `describe_table` | 列顺序、类型、注释与数据库一致 |
| `export_{table}_csv` | 有 CSV 表头；行数受用户可见行、请求 limit 和服务端上限共同约束 |
| `list_{table}` 等按表工具 | `tools/list` 出现 4 个按表工具（有单列主键且启用 CSV 时），查询同样受 RLS 约束（需 `Authorization: Bearer`） |
| 换另一个用户 token | 分别准备同租户不同属主、不同租户和无租户记录。用固定 ID 验证本人可读、他人返回 null，再核对列表、计数和 CSV，不能只比较行数 |

> `mcp_readonly` 只用于元数据内省，不能代表登录用户。空结果时用同一用户令牌检查身份、授权、RLS 和过滤条件。启用第二阶段聚合还要单独审查路由的精确工具清单、授权规则及委托适配器，默认不会自动添加新表。

---

## 常见问题

| 现象 | 原因 | 处理 |
| --- | --- | --- |
| 表在 `list_tables` 里不出现 | 未登记白名单、`exposed = false` 或 RLS 关闭 | 核对步骤 1 和步骤 3 |
| `permission denied for table` | 缺 `grant select ... to authenticated` | 执行步骤 2 |
| 表头有、数据 0 行 | RLS 未开启策略，或 JWT claims 不全 | 执行步骤 1；Keycloak 模式查 JWKS 信任与 mapper |
| `export_{table}_csv` 报"不在暴露白名单内" | 白名单未登记 | 执行步骤 3 |
| 敏感表误暴露 | — | `update mcp_exposed_tables set exposed = false`，即时生效 |
| 白名单已登记但 `tools/list` 无按表工具 | 未编译部署、读取开关关闭，或被网关过滤 | 执行步骤 5；生成时必须用能读到 `pg_index` 的连接（只读角色可用） |
| 按表工具报 `缺少有效的 Authorization: Bearer 令牌` | 请求未带用户 JWT | 加 `Authorization: Bearer <用户 JWT>`；按表工具以用户身份走 PostgREST，不支持匿名 |

---

## 不要做的事

- ❌ 不要为了"让 Agent 查到数据"而 `alter table ... disable row level security`。
  这会让所有用户看到全表数据，是数据泄露事故的标准成因。
- ❌ 不要把 `public.mcp_exposed_tables` 自身登记进白名单（会泄露表清单）。
- ❌ 不要给 `anon` 授予任何业务表的权限。未认证调用没有 RLS 上下文。
- ❌ 不要在注释里写密码、密钥、内部主机名。注释会原样进入工具描述并被 Agent 读取。
