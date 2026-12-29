# Generic MCP 专项介绍

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

**一个基础设施型通用 MCP + N 个业务领域 MCP，每个业务领域 MCP 可以提供多个业务工具。**

N 表示接入网关的业务领域 MCP 数量。增加一个领域和给已有领域增加一个工具，是两种不同的变更。客户端始终通过 `/mcp` 访问获准使用的工具。

| 需求 | 由谁提供 | 如何接入 |
| --- | --- | --- |
| 读取订单 | Generic MCP | 基础路由中的通用查询工具 `generic__get_orders` |
| 核对金额和状态 | 订单 MCP | 已登记的业务工具 `order__check_order` 复用订单查询 |
| 判断订单是否满足发货条件 | 同一个订单 MCP | 扩展示例。新增工具契约、权限和审计登记，单独审批所需数据 |
| 判断库存是否充足 | 独立库存 MCP | 候选示例。登记新的服务身份、工具和受限读取权限 |

同一领域的工具可以共享服务和业务模型。每个工具仍需明确允许调用的人、可委托的操作和返回范围。参阅[交互式架构图](https://supabase-mcp-unified.neoncompass6.chatgpt.site/)与[项目介绍文章](https://supabase-mcp-story.neoncompass6.chatgpt.site/)。

**Generic MCP 是面向 AI 客户端和业务 MCP 的公共数据访问服务。** 它把 Supabase 中获准开放的表和视图转换为可发现、可授权、可审计的工具。AI 可以先了解表结构，再按用户身份查询、统计或导出数据。业务服务可以复用同一条数据访问路径，专注于判断订单是否匹配、库存是否充足等业务问题。

**当前开发 k3s 的统一入口只开放读取。** Generic MCP 提供 7 个工具，Order MCP 另外提供 1 个订单核对工具。具备订单核对权限的测试账号能看到全部 8 个工具。即使用户具有数据库写入角色，也不能通过当前入口增删改订单。

> 本文以 2026-12-24 的开发环境为准，覆盖 `main` 基线 `d2dc679` 及其后已部署的权限展示、只读标注和会话续期改动。首次使用请参阅 [MCP 登录与接入指南](access.md)。下文分别说明现有部署、可选能力和后续建议。

## 1. 哪些问题交给 Generic MCP

划分职责时，可以先考虑换成另一张表后，这个操作的含义是否仍然成立。

| 用户提出的问题 | 应由谁处理 | 原因 |
| --- | --- | --- |
| 我能看哪些表？订单金额是什么类型？ | Generic MCP | 读取获准公开的结构和注释 |
| 我有多少笔订单？请导出为 CSV | Generic MCP | 复用过滤、分页、统计、导出及行级权限 |
| 这笔订单的金额和付款状态与预期一致吗？ | Order MCP 调用 Generic MCP | Generic 取数，Order 定义匹配规则并解释差异 |
| 取消订单后怎样释放库存、处理退款？ | 未来的订单业务流程 | 需要检查状态、幂等性和事务边界，当前入口未提供此功能 |

以最后一项为例，如果让 AI 分别更新订单和库存，第二步失败时就可能留下不一致的数据。业务服务应对外提供一个可验证的业务动作，并由后端协调事务或补偿。通用查询仍可用于展示操作前后的状态。

## 2. 一次请求经过哪些服务

客户端只需连接一个逻辑入口 `/mcp`。身份委托服务按[选定的认证模式](MCP-统一认证-双模式接入.md)校验会话或企业绑定，网关根据授权选择工具，Generic MCP 在用户可见的数据范围内执行查询。

```mermaid
flowchart TB
    C["WorkBuddy 或其他 MCP 客户端"] -->|HTTPS 直连| E["统一入口 mcp-entry"]
    C -->|可选| L["本机连接工具"]
    L -->|自动换发上游令牌| E
    C -.->|默认登录| S["Supabase Auth service"]
    C -.->|企业登录| K["独立 Keycloak"]
    E -->|绑定与 MCP 请求| A["身份委托 · 入口校验"]
    A -.->|仅企业模式内省与换票| K
    A -->|登录及身份复核| S
    A -->|共享绑定与会话| I["PostgreSQL · 身份状态"]
    A --> G["独立网关 · Agent Router + Envoy"]
    G -->|generic__ 工具| D["身份委托 · 内部兑换"]
    G -->|order__ 工具| O["Order MCP"]
    O -->|仅限指定订单| D
    D -->|用户数据身份| M["Generic MCP"]
    M -->|结构与白名单| DB["PostgreSQL · 元数据与业务表"]
    M --> P["Supabase 底座专用 PostgREST"]
    P -->|按用户及租户执行 RLS| DB
    O -.->|业务审计| M
    M -.-> AU["PostgreSQL · 审计事件"]
```

图中的“入口校验”和“内部兑换”由同一套身份委托服务提供。身份状态、业务表和审计事件是逻辑分区，当前共用 PostgreSQL 基础设施。图中省略响应路径和内部代理。

| 所在位置 | 组件 | 职责 |
| --- | --- | --- |
| 用户电脑 | WorkBuddy、可选的本机连接工具 | 发起 MCP 请求，为固定 Bearer 客户端处理令牌轮换和重连 |
| `supabase` | Supabase Auth service、PostgREST、PostgreSQL | 默认登录、数据身份复核、业务数据与行级权限 |
| `keycloak`（可选） | 独立 Keycloak realm | 企业登录、内省、事件与令牌交换 |
| `supabase-mcp` | Entry、Delegation、Gateway | 统一入口、身份委托、目录授权及工具路由 |
| `supabase-mcp` | Generic MCP | 复用底座 REST 路由，独立进行元数据读取与审计 |
| `supabase-mcp` | 已登记的业务 MCP | 例如订单核对，通过短期票据申请受限读取 |

上述命名空间为示例。常规[部署计划](../deploy/k3s/overlays/README.md)只交付 MCP 侧资源。底座需预先就绪，业务服务只读取内部公钥并使用受限调用和审计通道。只有显式选择 `IsolatedLab` 才在同一命名空间自建底座并在 Generic Pod 内运行 PostgREST。

### 从零个业务到多个业务

1. 先验收独立 Supabase。默认使用 Supabase Auth service，企业模式另行验收独立 Keycloak。两种模式都复用相同的数据权限底座。
2. 平台维护唯一公开的 `/mcp`、内部网关、委托和受控数据访问。空平台可以独立运行。新增业务经过目录审批后，由网关按服务前缀和用户授权逐步开放。
3. 业务团队可用任意 AI 编程工具和[现有 SDK 与模板](../templates/README.md)开发规则。每个已登记服务有独立的 Deployment。改变业务规则只更新对应容器。共用宿主的多个工具会一起发布，需要分开发布时选择隔离模板。

[发布计划和业务回退](../deploy/k3s/overlays/README.md)说明了首次部署、目录变更和单业务镜像发布的区别。共享资源仍有容量上限，必须分别验证目标业务、其他业务和通用工具的可用性。

### 两条数据访问路径

- **发现结构**：Generic MCP 使用受限的数据库内省账号读取 `public` 下的元数据。基础表必须在 `mcp_exposed_tables` 中启用、对内省账号可见，并开启 PostgreSQL 行级安全策略（RLS）。视图使用单独的发现逻辑。
- **读取记录**：Generic MCP 使用所绑定的 Supabase 用户身份访问 PostgREST。数据库按当前用户和租户执行 RLS。筛选参数可以缩小查询范围，不能扩大访问权限。

因此，`list_tables` 能看到表、`tools/list` 能看到查询工具、`list_orders` 能返回记录，是三个不同的检查点。即使前两项成功，当前用户的查询结果也可能为空。

## 3. 订单示例的工具

网关对外使用 `服务名__工具名`。下表前 7 项属于 Generic MCP，最后一项属于 Order MCP。空平台只有三个发现工具。以下订单示例的 8 项工具均声明 `readOnlyHint: true`。

| 工具 | 用途 | 参数与行为 |
| --- | --- | --- |
| `generic__list_tables` | 发现可见表 | 返回 Schema、表名、注释和列数 |
| `generic__list_views` | 发现可见视图 | 当前测试账号返回空列表 |
| `generic__describe_table` | 查看结构与工具权限 | 必填 `tableName`，传 `orders`，不带 Schema 前缀。未暴露的表返回 `null` |
| `generic__get_orders` | 按主键读取单条订单 | 必填 UUID 格式的 `id`，记录不存在或不可见时返回 `null` |
| `generic__list_orders` | 分页和筛选订单 | `limit` 默认 20、最大 1000，`offset` 默认 0。支持 `id`、`userId`、`tenantId`、`status`、`amount`、`createdAt` |
| `generic__count_orders` | 统计可见订单总量 | 无参数。需要按状态分组时，客户端应取全可见数据后统计 |
| `generic__export_orders_csv` | 导出可见订单 | `limit` 默认 1000、最大 1000，返回 CSV 文本 |
| `order__check_order` | 核对金额和状态 | 必填 `orderId`，`expectedAmount` 与 `expectedStatus` 至少提供一项 |

**分页示例。** 测试用户有 36 笔订单。默认调用 `list_orders` 只能获得 20 笔，直接对第一页求和会漏掉 16 笔。应先调用 `count_orders`，再设置合适的 `limit` 或按 `offset` 分页。单次 CSV 导出也有上限。

## 4. 怎样判断用户能不能写

当前 `generic__describe_table` 对 `orders` 返回的权限片段如下。

```json
{
  "Permissions": {
    "TableAllowWrite": true,
    "CanRead": true,
    "CanInsert": false,
    "CanUpdate": false,
    "CanDelete": false
  }
}
```

`TableAllowWrite` 反映表白名单配置。其余四项反映当前身份在 Generic 服务中可以使用的表操作工具。`CanRead` 为真不保证每一行都可见。即使未来某项写入能力为真，实际请求仍需通过网关、委托、确认和数据库策略检查。

| 控制位置 | 当前开发环境 | 实际影响 |
| --- | --- | --- |
| 网关 | 默认拒绝，允许 `generic.read` 和 `order.check` 对应的工具 | 没有写入路由，手工构造写工具名同样无法放行 |
| 身份委托 | `ENABLE_MRTR=false` | 不为写操作签发有效委托 |
| Generic Host | 默认配置关闭扩展模式。[第二阶段模板](../deploy/k3s/phase2/generic.yaml) 设置 `Features__Extended=true`、`Features__Crud__Write=false` | 两种配置均不注册写工具。是否启用扩展模式与是否允许写入分别判断 |
| 数据库 | 表白名单与 RLS | 控制可暴露对象及实际可读行 |

`readOnlyHint` 帮助客户端展示工具行为。安全边界由服务端和数据库执行。这里的“只读”指业务数据操作，登录、会话续期、配额和审计仍会更新内部状态。

### 代码中已有的可选能力

Generic Host 支持按配置注册受控 SQL、通用导出、存储桶和文件列表、获批的只读函数、用户目录以及生成的写工具。扩展模式下，Reader、Analyst、Writer、Integrations 和 Admin 角色按工具授权。Writer 可在获批表上新增和修改，删除需要 Admin。功能开关、实际注册的方法和用户身份仍会限制这些能力。

写入链路还要求支持多轮确认（MRTR）的客户端。当前代码包含一次性确认、订单原子操作、版本冲突检查和操作回执。将原子写入、版本检查和回执机制用于其他业务时，需要逐项设计和验收。详见 [写操作确认流程](MRTR-写操作确认流程.md)、[订单原子写入迁移](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/optional/016_atomic_order_writes.sql) 和 [订单回执迁移](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/optional/019_order_receipt.sql)。

## 5. 用订单核对理解业务委托

假设用户提出“这笔订单是否已支付，金额是否为 128.50？”客户端调用 `order__check_order`，传入以下工具参数。

```json
{
  "orderId": "dec02401-b001-4000-8000-000000000001",
  "expectedAmount": "128.50",
  "expectedStatus": "paid"
}
```

1. **入口校验身份。** 原生模式复核 Supabase 会话，企业模式检查 Keycloak 令牌、身份事件和数据绑定。订单核对还需 `order.check`，以及原生 `mcp_pilot=true` 或企业 `pilot=enabled`。
2. **网关选择业务工具。** Order MCP 收到面向本服务的短期授权。它不需要取得用户的 Supabase 密码。
3. **限定此次读取。** Order MCP 通过内部双向 TLS（mTLS）连接提交工作负载证明。委托服务核对主体、规则、目标工具和订单 ID，消费一次性委托。当前[业务委托规则](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/phase2/rules.json)只允许这次核对使用指定 ID 调用 `get_orders`。
4. **Generic MCP 获取记录。** Generic 通过用户身份读取订单，RLS 决定该行是否可见。
5. **Order MCP 判断结果。** 它比较金额和状态，返回 `result`、`checked`、`differences` 及 `traceId`。排查问题时，按这次请求的 `traceId` 关联 Generic 与 Order 审计事件。

| 场景 | 预期结果 |
| --- | --- |
| 示例订单金额和状态均一致 | `match`，差异列表为空 |
| 仅将预期金额改为 `128.51` | `mismatch`，差异为 `["amount"]` |
| 订单不存在或当前用户不可见 | `not_found_or_not_visible`，避免泄露其他用户的订单是否存在 |

上述 ID 来自[开发环境模拟订单](../tests/k3s/seed-workbuddy.sql)。核对逻辑见 [OrderCheck.cs](../samples/OrderMcp/OrderMcp.Host/OrderCheck.cs)。业务规则集中在 Order 服务，Generic 的职责到返回授权数据为止。

## 6. 登录、续期与重连

客户端通过 Streamable HTTP 连接 `/mcp`。启动时调用 `initialize`，发送 `notifications/initialized`，再用 `tools/list` 发现当前身份的工具。切换身份后需要重新握手并刷新目录。

| 对象 | 有效范围与处理方式 |
| --- | --- |
| Supabase 用户令牌 | 默认模式由客户端取得并续期，首次调用自动建会话。两种模式均可按部署开关使用 PAT |
| Keycloak 访问令牌 | `desktop` 客户端通过授权码和 PKCE S256 获取，有效期以签发响应为准。直连客户端需要自行换发令牌 |
| 企业模式的数据绑定 | 首次通过 `POST /link` 建立。启用 `RENEW_SESSIONS=true` 后，同一主体、客户端、资源及登录 `sid` 可复用绑定。空闲上限 30 分钟，累计上限 8 小时，上游会话可能更早失效 |
| MCP 协议会话 | 用 `Mcp-Session-Id` 关联请求。会话失效时重新握手，不能跨账号复用 |
| 本机连接令牌 | 仅用于 `http://127.0.0.1:18764/mcp`，每次启动重新生成。不得把它填到远程 HTTPS 入口 |

WorkBuddy 固定 Bearer 可使用 PAT。企业模式可启用 OAuth 发现并配置 `-Origin` 和 `-Issuer`。收到请求时，若上游令牌剩余不超过 75 秒，[本机连接程序](../tools/GenericMcp.WorkBuddy/Bridge.cs)会刷新令牌并重建上游会话。对已登记的读取请求，遇到上游会话 404 时重连并重试一次。403 不自动重试。刷新结果不确定时停止使用旧刷新令牌，要求重新登录。

登录回调临时使用 `127.0.0.1:18763`，与本机 MCP 端口 `18764` 用途不同。具体操作和故障排查见[接入指南](access.md)。

## 7. 开发者如何扩展

### 代码分层

| 工程 | 主要职责 | 阅读入口 |
| --- | --- | --- |
| `GenericMcp.Core` | 可独立打包的 .NET 公共库，提供身份抽象、元数据、工具执行守卫、审计、限流和确认机制 | [Core 说明](../src/GenericMcp.Core/README.md)、[SchemaIntrospector](https://github.com/sugarst/Supabase-MCP/blob/ede01ed7c5d54e07ae2898f3a8309a352335f5c4/src/GenericMcp.Core/SchemaIntrospector.cs) |
| `GenericMcp.Tools` | 实现发现工具、表契约、导出及写入执行器，订单生成物由示例扩展编译 | [DiscoveryTools](../src/GenericMcp.Tools/DiscoveryTools.cs)、[OrdersTools](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/samples/OrderExtension/Host/Generated/OrdersTools.cs) |
| `GenericMcp.Host` | ASP.NET Core 服务宿主，注册和过滤工具，接入数据源、实时授权和审计 | [McpEndpoints](../src/GenericMcp.Host/McpEndpoints.cs)、[ToolCatalog](../src/GenericMcp.Host/ToolCatalog.cs)、[CatalogAuthorization](../src/GenericMcp.Host/CatalogAuthorization.cs) |
| `GenericMcp.Generator` | 开发期读取获批结构，生成强类型模型和表工具，产物随服务编译发布 | [生成器](../tools/GenericMcp.Generator)、[生成产物说明](../src/GenericMcp.Tools/Generated/README.md) |
| `GenericMcp.Delegation.Host` | 独立的 .NET 10 服务，处理登录绑定、委托签发、兑换与凭据刷新 | [Delegation](../src/GenericMcp.Delegation.Host/Delegation.cs)、[委托策略](../src/GenericMcp.Delegation.Host/Settings.cs) |

### 新增一张表

以未来的 `customers` 表为例，当前通用化依靠**强类型代码生成**。修改表白名单不会自动产生 `generic__list_customers`。

1. 审查所有者、租户字段、列授权和 RLS。先以只读方式加入表白名单。
2. 生成并审查数据模型及工具，重新编译 Generic MCP。视图发现不自动生成增删改查工具。
3. 同步委托服务允许列表、[网关路由](../deploy/k3s/phase2/route.yaml)和使用中的本机连接工具允许列表。
4. 用授权用户、未授权用户和不同租户分别验证目录、实际调用、撤权、导出及审计。按[新增暴露表 SOP](SOP-新增暴露表.md)执行部署与回退检查。

### 新增一个业务 MCP

若用户需要“根据现有库存和待发订单判断是否缺货”，应由独立库存服务定义判断规则。接入时登记工作负载身份、工具契约、授权范围、可委托的数据操作和审计事件，并验证服务退出后旧授权失效。

当前委托规则支持指定 UUID 的单条读取和获批的表结构查询。批量读取、聚合及跨表事务还需单独设计，不能假定新增配置就能获得这些权限。

### 下一步的架构重点

目前工具名分别出现在委托服务、网关和本机连接程序中。新增表时只更新其中一处，就可能出现“工具已生成，但网关不可见”或“目录可见，但调用被拒绝”。

第一步已建立 [8 项工具的统一登记清单](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/phase2-readonly.json)，通过 [离线差异检查](Generic-MCP-只读工具契约与差异检查.md) 比较 SDK 描述、调用样例、委托、网关和客户端配置。冻结清单用于验收。

第二步已在 Generic Host 统一目录、调用、表权限和内部能力查询。生成工具显式选择批准列，新表可通过[只读资源清单与列投影](Generic-MCP-统一授权与列投影.md)按操作限定读取范围。内部能力查询默认关闭。

第三步已实现[委托、网关和客户端联动](Generic-MCP-委托服务与网关联动.md)。可从冻结登记生成候选配置，先比对新旧结果，独立审批后再使用候选规则。现网尚未切换。

第四步已实现[独立业务服务接入与退出的候选方案](Generic-MCP-独立业务接入与退出.md)。库存表按需编译，库存核对服务独立发布。移除核对服务后，库存读取可继续使用。相关验证在本地完成，现网目录仍以当前令牌实际可见的工具为准。

第五步可单独构建[无订单平台并按需安装写入扩展](Generic-MCP-数据库基线与写入扩展.md)。默认兼容构建继续保留原有示例。通用执行器只接受编译时登记的适配器。严格只读清单不会出现写入和回执工具。

第六步的[交付与治理](Generic-MCP-交付与治理.md)把审批计划、工具与列权限变更、活动版本和紧急撤权关联起来。批准前只生成候选。激活后每次发布、禁用或恢复都会使对应环境的旧委托失效。本地和离线验收已完成，集群切换仍待验证。

具体设计见 [Generic MCP 业务解耦与统一工具登记授权技术方案](Generic-MCP-业务解耦与统一工具登记授权技术方案.md)。方案以库存表和库存核对服务为例，说明接入流程、订单特例迁移、权限撤销和验收标准。
