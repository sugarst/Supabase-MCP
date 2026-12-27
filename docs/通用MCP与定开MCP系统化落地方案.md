# 通用 MCP 与定开 MCP 系统化落地方案

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

| 项 | 内容 |
| --- | --- |
| 文档基线 | 以当前源代码为准 |
| 适用范围 | 通用 MCP、订单定开服务、隔离网关和后续发布计划 |
| 技术基线 | .NET 10、MCP SDK 2.5.0、Supabase 8.19.0、OpenTelemetry 1.21.0 |

## 0. 实施状态

目标仍是一个通用 MCP、一个聚合入口和多个可独立交付的定开 MCP。当前已实现一个定开服务，负责核对订单。**当前开发 k3s 已使用第二阶段只读入口。** 下表同时列出早期验证环境。

| 环境 | 身份与入口 | 已验证的能力 | 证据 |
| --- | --- | --- | --- |
| 当前开发 k3s | `/mcp`。Keycloak 业务授权及 Supabase 绑定 | .NET 10 委托、PostgreSQL 共享会话、7 项通用读取和按权限开放的订单核对 | [接入指南](access.md) |
| 第一阶段统一部署（已下线） | 原 `/mcp`。Supabase HS256，Host 通过 AuthServer 校验 | 默认 7 项，writer 9 项，admin 15 项。WorkBuddy 双用户读取通过，写入由测试适配器辅助确认 | [配置与验收](第一阶段-配置与验收.md) · [部署清单](../deploy/k3s/README.md) |
| 第二阶段 Standalone | 已退役的预绑定夹具，`aigw run` 聚合 | 双用户 7/8 项目录，直连写入与审计故障注入 | [原型与复现步骤](第二阶段-隔离原型与验收.md) |
| 第二阶段临时 k3s | `/pilot/link` 绑定账号，`/pilot/mcp` 调用。真实 Keycloak 授权码、PKCE、换票与 Supabase 用户会话 | 默认聚合只读。显式开启写验证后，带网关会话的 MRTR 通过。未做第二阶段 WorkBuddy 验收 | [P0 委托](第二阶段-P0控制面与身份委托验收.md) · [P1 治理与验收](第二阶段-P1工程治理与隔离验收.md) |

[架构与分步计划](第二阶段-架构设计与分步实施方案.md)中的 P0–P8 是工作步骤。已有入口的[灰度记录](第二阶段-k3s灰度验收.md)与 [.NET 委托候选版隔离验收](第二阶段增强-功能闭环验收.md)分开记录。六容器灰度工作负载已下线。

## 1. 职责和工程边界

| 模块 | 已实现的职责 | 关键代码 |
| --- | --- | --- |
| GenericMcp.Core | 鉴权抽象、Schema 内省、受限 SELECT、CSV、确认令牌、限流和审计契约 | [包说明](../src/GenericMcp.Core/README.md) |
| GenericMcp.Tools | 通用工具、生成的按表工具、写入确认执行器 | [工具目录](../src/GenericMcp.Tools) · [写入执行器](../src/GenericMcp.Tools/WriteToolExecutor.cs) |
| GenericMcp.Host | 入口认证、目录过滤、调用授权、Supabase 官方客户端、持久审计实现 | [服务注册](../src/GenericMcp.Host/Program.cs) · [MCP 过滤器](../src/GenericMcp.Host/McpEndpoints.cs) |
| GenericMcp.Generator | 从允许暴露的基础表生成 PostgREST 模型和工具 | [生成器](../tools/GenericMcp.Generator/Program.cs) |
| GenericMcp.Delegation.Host | .NET 10 负责绑定、内省、换票与单次委托，PostgreSQL 共享状态 | [服务](../src/GenericMcp.Delegation.Host) · [.NET 10 委托测试](../tests/GenericMcp.Delegation.Tests) |
| OrderMcp.Host | 校验专用受众与委托，只调用受限的 `get_orders` 并进行领域核对 | [独立解决方案](../samples/OrderMcp/OrderMcp.slnx) · [下游客户端](../sdk/GenericMcp.Business.Client/SingleReadClient.cs) |

通用服务不承担库存、支付、退款或审批规则。订单服务不直接连接业务数据库，不依赖通用 Host 或 Tools 的工程内部类型。网关负责聚合和限定工具范围，数据访问权限由通用 Host、PostgREST 和 PostgreSQL 共同执行。

## 2. 两条调用链路

```mermaid
flowchart TB
    subgraph A["第一阶段 · 目标环境部署记录"]
        AC["用户 JWT"] --> AT["Traefik /mcp"] --> AH["Generic Host"]
        AH --> AA["Supabase Auth /user"]
        AH --> AP["回环 PostgREST"] --> AD["PostgreSQL · RLS"]
    end
    subgraph B["第二阶段 · 临时 k3s 与相邻隔离容器"]
        BC["测试客户端"] --> BE["HTTPS /pilot/mcp"]
        BE --> BA["委托适配器 · 入口"]
        BA --> BK["Keycloak 内省与换票"]
        BA --> BG["mTLS 中继 → Traefik → Envoy / Agent Router"]
        BG --> BR["中继 → 适配器兑换"]
        BG --> BO["中继 → Order"]
        BO -->|"仅 get_orders"| BR
        BR --> BH["Generic Host"]
        BH --> BS["Supabase Auth / PostgREST / RLS"]
        BO --> BI["Generic 内部审计入口"]
        BH --> BD["私有审计表"]
        BI --> BD
    end
```

图中两套 Generic 分属不同环境。第一阶段的独立扩展实例已下线。第二阶段故障演练使用的临时只读回退容器没有部署到目标环境。Generic 和 Order 的 HTTP 传输为无状态模式，网关客户端会话、内存中的账号绑定和跨副本确认流水各有独立生命周期。

## 3. 通用工具与权限

[默认配置](../src/GenericMcp.Host/appsettings.json) 开启 `Crud.Read` 与 `ExportCsv`，关闭 `Extended`。第一阶段 [工作负载](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/workload.yaml) 显式开启扩展。下表的开关均位于 `Features` 下。所有 MCP 请求都需要有效身份，扩展能力还要求 `Extended=true`。

| 能力 | 实际工具 | 额外要求 |
| --- | --- | --- |
| 发现 | `list_tables`、`describe_table`、`list_views` | 白名单与内省可见性，基础表必须启用 RLS |
| 按表读 | `list_orders`、`get_orders`、`count_orders` | Crud.Read。列表默认 20 行，上限 1000 |
| 按表 CSV | `export_orders_csv` | Crud.Read 与 ExportCsv。最多 1000 行 |
| 单表查询和通用导出 | `run_sql`、`export_table_csv` | analyst 或 admin，RunSql。导出另需 ExportCsv |
| 写入 | `insert_orders`、`update_orders`、`delete_orders` | Crud.Write、allow_write、角色、确认和数据库策略。writer 仅新增和更新，admin 可删除 |
| 集成 | `list_buckets`、`list_files`、`invoke_function` | integrations 或 admin，分别配置 StorageBuckets、ReadOnlyFunctions |
| 用户目录 | `auth_list_users` | admin、AdminTools、DirectorySubjects 与独立管理凭据。目标环境清单关闭 |

`read_only=true` 限制为基础能力。角色取自 `mcp_private.tool_roles`，按可信 `iss` 和 UUID `sub` 查找，支持叠加。每次列目录和调用分别检查，不信任客户端缓存。Realtime 和 OpsTools 虽有配置字段，当前 Host 没有注册对应工具。

`run_sql` 使用 [PostgrestRpcSqlExecutor](../src/GenericMcp.Core/SqlExecutor.cs) 解析单表 SELECT 子集，校验白名单、列和上限，通过 `mcp_select_rows` 发送结构化参数。旧自由 SQL RPC 已撤权。用户态查询不使用运维直连执行器。只读函数白名单限制名称，业务方仍需审查函数是否有副作用。

## 4. 工程与生成器

[主解决方案](../GenericMcp.slnx) 有五个项目。Host → Tools → Core，Generator → Core，Tests 引用 Host 和 Generator。订单解决方案另含两个项目，通过本地候选源消费 `GenericMcp.Core 0.4.0`。依赖版本以[中央配置](../Directory.Packages.props)、[订单版本配置](../samples/OrderMcp/Directory.Packages.props)和各项目锁文件为准。只运行主解决方案不会测试订单项目。

- 生成器只处理 public 中登记、可内省且开启 RLS 的基础表。数据库注释既可用于发现，也会进入生成代码。视图只能通过 `list_views` 枚举。
- 使用 `MCP_SCHEMA_CONNECTION_STRING` 注入内省连接。`--table orders` 为增量更新，省略筛选时会清理不再生成的旧文件。生成读写代码请用独立的审核库，避免为了生成而开放目标库写入。
- 当前订单产物含四个读取、三个写入方法。生成、编译、注册、角色授权和网关聚合分别生效。新增表需逐步验证，不能只更新一张白名单。
- 详见[新增表 SOP](SOP-新增暴露表.md)、[生成器评估](外挂生成器评估.md)、[产物说明](../src/GenericMcp.Tools/Generated/README.md)。

## 5. 身份、数据与写入

每个 Generic Host 的 `Auth:Mode` 只能选择 Supabase 或 Keycloak。Supabase 默认用 JWKS，兼容 HS256 时设置 `TokenValidation=AuthServer`。直接用 Keycloak 登录 Generic 时，PostgREST 必须能验证同一用户令牌，映射正确的受众、数据库角色、主体和租户。旧版 HS256 环境无需为接入网关而更换 Supabase 签名配置。

第二阶段入口使用 Keycloak 令牌。委托服务在线内省并关联独立的 Supabase 账号，数据面仍使用该账号的用户令牌。`order.check` 换票得到面向 `order-mcp` 的短期令牌。订单服务用工作负载身份证明、主体和限时引用兑换一次受限调用。.NET 候选版默认登录最多 300 秒，单次委托最多 60 秒，持久绑定与有效会话可跨副本恢复。从已退役的内存版本迁移时须重新登录并绑定。

写操作使用 [MRTR 确认流程](MRTR-写操作确认流程.md)。两次 tools/call 之间由用户明确确认，绑定主体、租户、工具和参数。启用持久审计时，写意图必须先持久化，之后才能在数据库消费共享 nonce 并执行 DML。若结果未知，先对账再决定下一步。订单扩展在同一事务中消费确认、写入业务数据与回执，写意图和结果审计独立提交。

## 6. 订单定开 MCP 契约

唯一业务工具为 `check_order`。聚合入口名称为 `order__check_order`。传入非空 UUID `orderId`，至少提供 `expectedAmount` 或 `expectedStatus`，不得指定其他用户、下游 URL 或访问凭据。

```json
{
  "name": "order__check_order",
  "arguments": {
    "orderId": "11111111-1111-4111-8111-111111111111",
    "expectedAmount": "62.40",
    "expectedStatus": "paid"
  }
}
```

服务只查一笔可见订单，返回 `result`、`checked`、`differences` 和 `traceId`。无记录或不可见统一返回 `not_found_or_not_visible`。核对结果不代表支付结算。字段限制与异常语义见[订单契约](第二阶段-隔离原型与验收.md#2-订单契约)。

## 7. 网关路由与工具选择

当前隔离基线为 Gateway API Standard 1.6.3、Traefik 3.7.19、Envoy Gateway 1.10.0、Agent Router 1.3.0 和 Envoy 1.40.2。外层 HTTPRoute 归 Traefik，内层 Gateway 使用独立 GatewayClass。`MCPRoute` 使用 `aigateway.envoyproxy.io/v1beta1`，授权放在 `spec.securityPolicy`，不另建 `MCPRouteSecurityPolicy` 资源。

- [基础模板](../deploy/k3s/phase2/route.yaml) 使用后端原名精确筛选。generic 指向 `/generic`，order 指向 `/mcp`。对客户端再加 `generic__`、`order__` 前缀。模板中的测试 JWKS 不可直接用于部署。
- [集群路由](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/p0/routes.py) 注入当前公钥、签发方和中继 Service 的 ClusterIP。[网络边界](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/p0/boundary.py) 将集群内访问限制到特定来源。
- 仅有基础读权限时可见 7 项，订单试点为 8 项。显式开启 `-Mrtr` 后还需 `generic.write`、pilot 和 writer 声明以及实际数据库授权。包含订单核对时，writer 可见 10 项，临时 admin 可见 11 项。通用 SQL、集成与用户目录不在聚合白名单内。
- 网关写验收使用带会话请求。无会话请求实测返回 400。第二阶段尚未完成桌面客户端验证。

## 8. 分期落地路线图

| 阶段 | 已交付 | 后续工作 |
| --- | --- | --- |
| 第一阶段 | 单入口、双模式认证、生成器、角色与 RLS、跨副本确认、受限查询、集成及 CSV | 新增业务表和函数按 SOP 独立审查。桌面原生写入需另验确认 UI |
| 第二阶段 | 独立网关、.NET 身份委托、订单核对、工作负载审计、网络隔离、故障回退和可选写入验收 | 正式镜像、桌面客户端、长稳及正式 PKI、监控、共享网络策略需独立验证，切流与写入分别审批 |
| 第三阶段（规划） | 尚未实施 | 动态客户端注册、授权同意、按客户端分级、多租户产品化、定开服务独立发版与灰度策略 |

第二阶段使用合成订单。第一阶段 WorkBuddy 读取和辅助确认结果不能替代第二阶段聚合入口的验证。分步验收项目与停写条件见[第二阶段设计与发布计划](第二阶段-架构设计与分步实施方案.md)。

## 9. 迁移与运维

| 使用场景 | 脚本与边界 |
| --- | --- |
| 新建默认只读环境 | 先准备业务表与 Supabase 身份函数，审查后执行 001、002、003、005。000 仅用于临时库，004 仅用于旧版撤权回归 |
| 目标环境第一阶段统一部署 | 见[部署指南](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/README.md#数据库)。受控 bootstrap 与 005 后使用 provision.py 展开 006、007、009。009 依赖专用 mcp_gateway 登录。升级不可重放。008 仅为 Storage 示例 |
| 第二阶段审计 | 009 后另行安装 [010](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/010_audit_events.sql)，只授予专用登录追加权限。[011](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/011_audit_lifecycle.sql) 分离读取与归档权限。归档需显式调用，保留未闭合或结果不确定的写入 |

默认使用脱敏日志。启用数据库审计、跟踪与指标的条件分别配置。隔离环境验证了 Secret 加密、换票密钥轮换、边界 mTLS、策略拒绝、双服务 trace 与停采恢复。仍需评审代理内部明文段、长期凭据托管、告警送达和共享集群策略。具体配置、数据及限制见 [P1 工程治理与隔离验收](第二阶段-P1工程治理与隔离验收.md)。

## 10. 历史规划与修订记录

以下记录按当时状态保留，迁移、配置与复现请使用上文引用的现行脚本。

| 版本 | 日期 | 变更 |
| --- | --- | --- |
| v1.0 | 2026-12-21 | 初稿：整理讨论记录为完整落地方案 |
| v1.1 | 2026-12-21 | ① 解决方案改用 `.slnx`；② 底座全面复用 Supabase 官方 .NET NuGet 包 8.19.0；③ 第一阶段工具生成外包 |
| v1.2 | 2026-12-21 | ④ 鉴权改为 JSON 配置化，支持 **Supabase Auth / Keycloak OIDC 双模式且互斥**（引入 `Keycloak.Admin.Sdk.Platform` 26.8.1.2 及配套包）；⑤ 网关选型定为 **Envoy AI Gateway v1.x**（`MCPRoute` / `MCPRouteSecurityPolicy` 稳定 API） |
| v1.3 | 2026-12-21 | ⑥ 外挂生成器实测不满足 C#/白名单/RLS 三约束（含 crates.io mcpify `-l csharp` 实测），按表工具改为 **自研生成器 `tools/GenericMcp.Generator`**，数据通道 **`Supabase.Postgrest` 强类型**；当前只生成只读工具 |
| v1.4 | 2026-12-22 | ⑦ 落地 **MRTR 写操作确认流**（协议 2026-07-28、`InputRequiredException` + HMAC 一次令牌）与按表写工具 `insert_/update_/delete_`（`allow_write=true` 生成、`Features:Crud:Write` 开启且每次确认）；详见 `docs/MRTR-写操作确认流程.md` |
| v1.5 | 2026-12-22 | ⑧ 收口 Supabase 官方包使用：`auth_list_users` 的 Supabase 模式改用 `Supabase.Gotrue.AdminClient.ListUsersAsync`；移除未使用的 `Supabase.Extensions.DependencyInjection`，改由 ASP.NET Core `IHttpClientFactory` 命名客户端（`mcp-supabase` / `mcp-admin`）注入 SDK `HttpClient` 选项实现连接池化（按用户 JWT 每请求构造客户端，不适用 `AddSupabase` 的 scoped 固定 Key 注册） |
| v1.6 | 2026-12-22 | ⑨ Keycloak 管理侧收口：`auth_list_users` 的 Keycloak 模式改用 `Keycloak.Admin.Sdk`（`ClientCredentialsTokenProvider` + `KeycloakAdminClient.Users.GetUsersAsync`），删除未使用的 `IKeycloakAdminGateway`；新增 `Dockerfile` + `.dockerignore`（sdk:10.0 → aspnet:10.0 多阶段、非 root `app` 用户、端口 8080） |
| v1.7 | 2026-12-22 | 双鉴权与 RLS、结构化查询、私有 Storage、只读函数和用户目录通过隔离验收。写工具使用跨副本确认流水。 |
| v1.8 | 2026-12-22 | MCP SDK 升级至 2.5.0。目标环境 k3s 增加独立扩展入口与独立订单库，保留原只读实例和 HS256 签名配置。WorkBuddy 5.13.2 完成 W5 双用户验收，服务端审计核对通过。 |
| v1.9 | 2026-12-23 | 原库统一授权，Host 和数据库同时校验角色。WorkBuddy 分别验证只读和读写用户，临时适配器验证写入确认。扩展实例已下线。 |
