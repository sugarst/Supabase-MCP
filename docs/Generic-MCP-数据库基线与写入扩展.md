# Generic MCP 数据库基线与写入扩展

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

第五阶段把新库初始化、业务表和确认写入分开。**只读环境无需安装订单表或写入 RPC。** 旧环境可以保留原有数据和工具名。写入需要独立审批，重启服务、授予角色或修改表白名单都不能单独开启写入。

## 1. 选择安装路径

| 起点 | 执行内容 | 检查结果 |
| --- | --- | --- |
| 具备 Supabase 身份函数的新库 | [平台安装入口](migrations/platform/install.sql) | 表白名单和业务审计登记为空，无订单表、订单操作流水或订单 RPC |
| 新库增加库存 | [库存表与列权限](../samples/InventoryMcp/database/stock-read.sql)，审批通过后再启用曝光 | 只读，缺少租户时无可见行，仅投影 `id,sku,available` |
| 新库增加订单 | [订单读取](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/samples/OrderExtension/database/order-read.sql)，按需申请写扩展 | 默认关闭曝光与写入，业务核对还需独立服务授权 |
| 已完成 020 和 021 的旧库 | 按顺序补齐 [022](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/022_platform_upgrade.sql)、[023](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/023_catalog_governance.sql)、[024](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/024_identity_guard.sql)、[025](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/025_personal_tokens.sql)、[026](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/026_portal_sessions.sql) 和 [027](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/027_delegation_reservations.sql)，各一次 | 保留原有数据、登记、会话、凭据、票据、撤销记录、在线与归档审计 |

旧安装请先备份并在副本演练，核对已执行的迁移和当前授权。落后版本按[原升级顺序](第二阶段增强-k3s隔离验证与交付.md)补齐到 021。不要在旧库执行新装入口，也不要在新基线上重放历史 001～021。平台安装入口按相对路径逐个执行事务，失败后先确认已提交的步骤。空库可以从干净副本重建。

### 027 与委托服务切换

已到 026 的环境只需执行 027 一次。先安装迁移，排空旧版签发实例和在途请求，再放行新版 Delegation 流量。新版就绪检查依赖 `mcp_identity.read_reservations`。旧版仍能调用原有接口，但不会登记在途读取，混用时无法保证刷新与签发互斥。回退应用时先排空新版，保留迁移和撤权记录，旧版仍有刷新竞态。

协调记录绑定会话和凭据代次。正常结束主动释放，异常退出最多保留 25 秒的刷新阻塞，后续登记或删除会话时清理。撤权无需等待该期限。运行账号只通过原有函数执行操作，不授予表访问权限。不得通过清空会话、开放私有函数或延长票据有效期处理竞争。

## 2. 从空库安装和验证库存

使用受控迁移账号和已有连接配置。供应方须提供 `auth.uid()`、`auth.jwt()`、`anon`、`authenticated`。脚本需要管理角色、权限、架构和函数的权限。仓库中的测试身份函数只适用于一次性数据库。

```sh
psql -X -v ON_ERROR_STOP=1 -f docs/migrations/platform/install.sql
psql -X -v ON_ERROR_STOP=1 -f samples/InventoryMcp/database/stock-read.sql
```

平台创建受限的元数据、网关、委托、审计角色，以及白名单、结构化查询、RBAC、确认流水、共享身份和审计对象。逐项检查数据库已有角色和继承权限。按部署需要单独配置登录、连接来源、TLS 和 Secret。专用 PostgREST 以 `mcp_gateway` 登录，须能切换到 `authenticated`，只发布 `public`。元数据连接使用 `mcp_readonly`，审计账号 `mcp_audit_login` 仅继承 `mcp_audit_writer`。委托登录仅使用 `mcp_delegation_runtime` 的执行权限。不要给运行账号授予表所有权或绕过 RLS 的权限。

仅在隔离生成库或未激活治理的独立测试库中，DBA 核对列授权、属主、租户和 RLS 后可执行以下变更，预期影响一行。受控目标库应保留关闭状态，随[发布计划](Generic-MCP-交付与治理.md)原子切换。

```sql
update public.mcp_exposed_tables set exposed=true
where schema_name='public' and table_name='stock_items' and not exposed and not allow_write;
```

停止暴露时将同一行的 `exposed` 改回 `false`，再核对目录与缓存调用。库存表的限制性策略会同时检查当前登记。不要把白名单开关等同于对其他业务表的数据库撤权。

## 3. 只构建平台和库存

[构建入口](../Directory.Build.targets)默认选择 `Compatibility` 以兼容旧命令。显式选择 `Platform` 可以排除[订单扩展](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/samples/OrderExtension/OrderExtension.targets)的表模型、工具、回执、写适配器和旧委托规则。只发布平台时省略 `IncludeStockExample`。对 Host 和委托服务都指定相同的构建模式，使用独立输出目录。

```sh
dotnet publish src/GenericMcp.Host -c Release -p:McpProfile=Platform -p:IncludeStockExample=true -o artifacts/platform/generic
dotnet publish src/GenericMcp.Delegation.Host -c Release -p:McpProfile=Platform -o artifacts/platform/delegation
```

按[准备与采集说明](Generic-MCP-只读工具契约与差异检查.md)还原三个解决方案和 Node 依赖。运行 `npm --prefix tools/GenericMcp.Catalog run verify`，检查打印目录下的 `inventory-only/r1` 到 `r3`。已有独立采集目录时，将 `MCP_CATALOG_OUTPUT` 指向仅含 `discovery.json`、`stock.json`、`inventory.json` 的新目录，执行 `node tools/GenericMcp.Catalog/business.mjs --inventory-only`。命令拒绝覆盖既有候选。

| 版本 | 获得全部相关权限的用户 | 必须验证 |
| --- | --- | --- |
| r1 | 3 个发现工具和 4 个库存读取工具 | 无订单和业务服务路由 |
| r2 | 上述 7 项及 `inventory__check_stock` | 独立身份、逐工具审计、单次按主键读取 |
| r3 | 恢复 7 项 | 先撤路由与授权，排空后撤销登记，保留历史审计 |

使用同一发布版本的 `generic.json`、`delegation.json`、证书与摘要配置。平台委托必须使用 `CATALOG_MODE=enforce`，拒绝旧 `RULES` 条目。候选包含示例地址和待填的部署参数，必须按[接入与退出指南](Generic-MCP-独立业务接入与退出.md)检查身份、镜像摘要、网络和回退条件后再部署。候选的离线渲染不能证明集群连通性。

## 4. 旧库升级与配置迁移

```sh
psql -X -v ON_ERROR_STOP=1 -f docs/migrations/022_platform_upgrade.sql
psql -X -v ON_ERROR_STOP=1 -f docs/migrations/023_catalog_governance.sql
psql -X -v ON_ERROR_STOP=1 -f docs/migrations/024_identity_guard.sql
psql -X -v ON_ERROR_STOP=1 -f docs/migrations/025_personal_tokens.sql
psql -X -v ON_ERROR_STOP=1 -f docs/migrations/026_portal_sessions.sql
```

只执行缺失的版本。新装入口已含 026。[M3 开发者门户](MCP-统一认证-M3-开发者门户.md)默认关闭。[M2 个人访问令牌](MCP-统一认证-M2-个人访问令牌.md)在数据库和应用两侧均默认关闭。[M1 身份状态与撤权](MCP-统一认证-M1-身份状态与撤权.md)要求先配置受信任的登录时间、管理事件和只读客户端，再由数据库管理员启用强制校验。安装治理对象不会自动激活策略，首次激活后禁止恢复无代次委托。

022 检查身份、逐工具登记主键和审计触发器，收回旧自由 SQL 入口权限，将新登记的 `exposed` 默认值改为 `false`。现有行保持原值。旧 002 可能留下对 public 表的批量 SELECT 和默认授权，022 不会替已有应用撤掉这些授权，DBA 应逐表核对并收紧。复核业务表、角色与 RLS、会话及票据代次、撤销记录、在线和归档审计，确认原 8 个工具契约无漂移。核实审计账户与分库部署方式，迁移脚本按身份与审计同库设计。

| 旧配置 | 推荐配置 | 约束 |
| --- | --- | --- |
| `Features__AtomicOrderWrites=true` | `Features__WriteAdapter=orders-v1` | 旧开关仅在兼容构建中转换。两种配置并存会阻止启动，旧值为 false 也须先移除 |
| 无写策略版本 | `Features__WritePolicyVersion=1` | 使用正整数。策略切换或回退均使用新的更大版本，所有副本同步更新 |
| `WORKLOAD_KEY` 与 `Audit__OrderIngressKey` | 逐服务证明及逐工具审计凭据 | 参见[业务登记](Generic-MCP-独立业务接入与退出.md)。不要同时注入新旧凭据 |

Core 的公开配置属性已调整。本地候选包版本为 `0.4.0`。直接引用旧属性的项目需改用新配置并重新编译。升级时先停写、排空两轮确认，再切换全部副本，明确清除旧格式。关闭写入时设置 `Features__Crud__Write=false`。默认兼容构建保留旧的只读工具名。严格只读清单不注册写入或回执。

## 5. 独立放行订单写入

1. 新基线先安装订单读取脚本，再安装[写权限与限制性策略](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/samples/OrderExtension/database/order-permissions.sql)。已应用旧版 007、009 的库不要重装该扩展。两条路径都需要先核对用户、租户、专用网关和写角色。
2. 仅对尚未安装的步骤依次应用 [016 原子写入](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/optional/016_atomic_order_writes.sql)、[019 本人回执](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/optional/019_order_receipt.sql)和[订单对账视图](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/samples/OrderExtension/database/order-reconciliation.sql)。确认可用性后单独审批表的 `exposed`、`allow_write` 和身份角色。删除需要 admin。
3. 在兼容构建上配置 `Features__Extended=true`、`Features__Crud__Write=true`、适配器标识和版本，配置共享确认密钥、持久审计连接和独立关联密钥。经网关调用还需写入试点、MRTR 客户端和委托授权。请勿将写工具混入只读清单。
4. [写入执行器](../src/GenericMcp.Tools/WriteToolExecutor.cs)在两轮检查权限，绑定身份、租户、工具、参数、表、适配器、策略版本和可选行版本。[订单适配器](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/samples/OrderExtension/Host/OrderWriteAdapter.cs)只调用编译时批准的 RPC。确认消费、订单变更和回执在同一事务内提交。持久化意图失败会阻止执行。异常不回退到普通 DML，不自动重试。
5. 新业务写入须提供独立的 [IWriteAdapter](../src/GenericMcp.Tools/IWriteAdapter.cs) 实现、注册与专用数据库事务，另行验证行版本、幂等、权限和回执。生成方法本身不能获得写权限。重新生成订单样例请定向使用 `--table orders --output samples/OrderExtension/Host/Generated`，避免重复注册。

## 6. 丢失响应、对账与回退

保留[确认表单中的操作号](MRTR-写操作确认流程.md)。丢失响应后优先由原身份查询 `get_order_operation`。返回 `unknown` 时禁止重新提交。由受权 DBA 使用绑定参数在同一数据库核对以下视图。它读取在线和归档审计，不向业务角色提供查询权限。

```sql
select operation_id, tool, call_id, trace_id, committed_at, result, status
from mcp_private.order_reconciliation
where operation_id = $1;
```

`matched` 表示存在回执、同工具同调用的意图与成功结果，且两条审计记录的主体摘要与追踪号完整并各自一致。还应按本次追踪号核对请求。缺回执、缺审计、同一操作号多次调用、结果未知或查询无记录均须人工处理。公共视图 `mcp_private.open_intents` 保留缺结果、确认号或工具不匹配、主体摘要或追踪号不一致、结果未知的意图，归档不会带走这些记录。两次独立用户确认仍是两个操作，业务幂等由接入方定义。

回退先关闭写入入口及表的 `allow_write`，排空并核对操作，再切回上版只读制品和对应配置。保留 022、023、业务数据、回执与历史审计。重新开写须换新策略版本，重新确认。不要通过恢复旧会话库来回退应用版本。

## 7. 本地验收与限制

使用 .NET 10、可运行 `initdb`、`pg_ctl`、`postgres` 的本机 PostgreSQL，设置 `MCP_PG_BIN` 指向其可执行目录，使用非管理员账户执行。验收程序自行初始化三个临时实例，每次使用随机口令和回环端口，不读取部署连接串。

```sh
dotnet restore tests/DatabaseChecks/DatabaseChecks.csproj --locked-mode -p:McpProfile=Platform -p:IncludeStockExample=true
dotnet run --project tests/DatabaseChecks -c Release --no-restore -p:McpProfile=Platform -p:IncludeStockExample=true
```

如需同时验证三版生成的配置，把 `MCP_CATALOG_OUTPUT` 设置为本次完整采集的目录，须包含 `inventory-only` 和本次唯一的 `rehearsal-*` 报告目录。未设置时，本地 HTTP 验收使用仓库里的库存示例清单。

[数据库验收程序](../tests/DatabaseChecks/Program.cs)覆盖库存空装、订单扩展、旧库升级。库存使用本机 HTTP、测试身份和真实元数据连接。订单使用实际 PostgreSQL 函数和审计登录，模拟提交后响应丢失，按操作号、调用号、追踪号核验结果。另有权限、重放、版本冲突、回执隔离、异常对账和归档反例。实际 Keycloak、PostgREST、集群证书、路由和整体回退需在隔离环境另行验证。
