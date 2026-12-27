# GenericMcp — Supabase 通用 MCP

[English](README.en.md) · [Apache-2.0](LICENSE) · [参与贡献](CONTRIBUTING.md) · [安全报告](SECURITY.md) · [第三方许可](THIRD_PARTY_NOTICES.md) · [发布检查](docs/发布检查.md)

**[连接现有 MCP 服务 · 登录、WorkBuddy 自动续期与模拟订单验收](docs/access.md)**

试点环境另见 [PAT 自助管理](docs/MCP-统一认证-M3-开发者门户.md)与 [OAuth 自动发现及客户端接入](docs/MCP-统一认证-M4-OAuth自动发现与客户端接入.md)。两项功能默认关闭。

**一个基础设施型通用 MCP + N 个业务领域 MCP，每个业务领域 MCP 可以提供多个业务工具。**

通用 MCP 统一提供受控的数据访问能力。各领域团队独立维护业务规则，通过网关逐步开放工具，AI 客户端始终连接同一个 `/mcp` 入口。N 表示业务领域 MCP 的数量，工具数量由各领域按需决定。

- **Supabase** 负责数据和权限底座。
- **Generic MCP** 负责可复用的通用数据能力。
- **业务 MCP** 负责独立演进的业务规则。
- **Agent Router** 负责统一入口、工具聚合和渐进式接入。
- **OpenTelemetry** 作为可选的观测能力，按需启用。

例如，订单 MCP 调用 Generic MCP 查询订单，再核对金额和状态。日后若要检查发货条件，可以在同一个订单 MCP 中新增工具，为它单独登记权限和数据依赖。当前基础路由只开放订单核对这一项业务工具。Generic MCP 基于 .NET 10，默认只读，通过表白名单和用户身份限制访问。

[阅读项目文章《给 AI 加一个业务工具，为什么不用再接一次数据库？》](https://supabase-mcp-story.neoncompass6.chatgpt.site/) · [查看交互式架构图](https://supabase-mcp-unified.neoncompass6.chatgpt.site/)

## 快速开始

使用支持 .NET 10 的 SDK 和 Git。在仓库根目录运行下面的命令即可验证主解决方案，无需连接业务数据库。

```bash
dotnet restore GenericMcp.slnx --locked-mode
dotnet test GenericMcp.slnx -c Release --no-restore
```

第二阶段已在开发 k3s 使用 .NET 10 身份委托和 PostgreSQL 共享状态。见[现网接入与架构](docs/access.md)、[隔离部署步骤](docs/第二阶段增强-k3s隔离验证与交付.md)和[功能闭环验收](docs/第二阶段增强-功能闭环验收.md)。只读与可选写入分开验收，当前入口仅开放只读。[30 分钟压测](docs/第二阶段增强-30分钟压测报告.md)仅作历史参考。

目标 k3s 只通过 `/mcp` 提供第二阶段聚合服务。客户端需要 Keycloak 登录和 Supabase 账号绑定。使用 `mcp-pilot` 业务用户登录，绑定后用同一访问令牌连接。第一阶段的直连部署和下方角色表保留为历史参考。

| 想做什么 | 阅读入口 |
| --- | --- |
| 运行默认只读 Host | [数据库基础配置](#数据库基础配置) · [配置与启动](#配置与启动) |
| 准备候选、比较权限、撤权与回退 | [第六阶段交付与治理](docs/Generic-MCP-交付与治理.md) · [治理迁移 023](docs/migrations/023_catalog_governance.sql) |
| 新装无订单平台或升级旧库 | [第五阶段指南](docs/Generic-MCP-数据库基线与写入扩展.md) · [平台基线](docs/migrations/platform/install.sql) · [旧库升级](docs/migrations/022_platform_upgrade.sql) |
| 独立业务 MCP 接入与退出 | [第四阶段指南](docs/Generic-MCP-独立业务接入与退出.md) · [业务服务登记](catalog/business/services.json) · [库存样例](samples/InventoryMcp/InventoryMcp.slnx) |
| 核对委托、网关和客户端联动 | [影子比对与切换指南](docs/Generic-MCP-委托服务与网关联动.md) · [候选发布清单](catalog/releases/phase2-readonly-v1/manifest.json) |
| 配置 Generic 统一授权与可见列 | [运行规则及库存接入示例](docs/Generic-MCP-统一授权与列投影.md) · [只读资源清单](catalog/stock-items.example.json) |
| 核对统一入口的 8 个只读工具 | [登记清单](catalog/phase2-readonly.json) · [契约冻结与差异检查](docs/Generic-MCP-只读工具契约与差异检查.md) |
| 启用第一阶段扩展或接入业务表 | [角色与开关](docs/第一阶段-配置与验收.md#配置统一服务) · [新增表](docs/SOP-新增暴露表.md) · [写入确认](docs/MRTR-写操作确认流程.md) |
| 理解两阶段边界与待办 | [总体方案](docs/通用MCP与定开MCP系统化落地方案.md) · [架构与分步计划](docs/第二阶段-架构设计与分步实施方案.md) |
| 复现双用户网关测试 | [两套解决方案构建与独立联调](docs/第二阶段-隔离原型与验收.md#4-在本机复现) · [k3s、MRTR 与压力测试](docs/第二阶段-P1工程治理与隔离验收.md#全量回归与复现) |

`GenericMcp.Host` 提供无状态 HTTP `/mcp`，每个实例从 Supabase Auth 与 Keycloak OIDC 中选择一个身份源。默认 Supabase JWKS 模式可切换为 AuthServer 校验 HS256。直连 Host 时，数据面使用用户原始令牌。第二阶段入口令牌只用于网关授权和委托，数据面使用绑定的 Supabase 用户令牌。

## 默认只读工具

| 工具 | 用途 |
| --- | --- |
| `list_tables`、`describe_table`、`list_views` | 读取已登记的 Schema 元数据 |
| `list_orders`、`get_orders`、`count_orders` | 可见行的分页列表、主键查询和计数 |
| `export_orders_csv` | 以同一用户身份读取订单，并将结果转换为 CSV。上限 1,000 行，输出会中和常见的电子表格公式前缀 |

`Features:Crud:Read` 控制按表读工具，`Features:ExportCsv` 进一步控制按表导出。工具目录和按表调用实时检查白名单和基础表的 RLS 状态。撤下表后，旧客户端即使缓存了工具目录也会被拒绝。发现、目录和按表读取均受限流，每个用户默认每分钟 60 次，每个 Host 默认最多 8 个受限调用并发。

## 统一入口与工具权限

历史验收使用单一 `/mcp` 入口、`/healthz` 健康检查和 Supabase HS256 + AuthServer。已下线的旧扩展路径返回 404。文中的 `example.invalid` 域名与 `192.0.2.0/24` 地址仅作示例。

同一 Deployment 运行 MCP Host 和只监听回环地址的 PostgREST，Pod 为 2/2。两条 PostgreSQL 连接均验证 TLS，订单和角色统一在原 `postgres` 数据库。项目公共 REST 不能直接增删改这些订单。见 [k3s 部署、授权与回退](deploy/k3s/README.md)。

默认配置 `Features:Extended=false` 只提供上面的首发工具。集群开启扩展功能后，每次列目录和调用都会按已验证的 `iss`、`sub` 检查数据库授权。未分配额外角色的用户保留只读权限。角色可叠加，`read_only=true` 只保留基础工具。

| 角色 | 额外工具 | 第一阶段部署单独授权后的总数 |
| --- | --- | ---: |
| 默认只读 | 无 | 7 |
| `writer` | `insert_orders`、`update_orders`，逐次确认 | 9 |
| `analyst` | 受限单表 `run_sql`、`export_table_csv` | 9 |
| `integrations` | 私有桶和文件列表、白名单只读函数 | 10 |
| `admin` | 以上全部和 `delete_orders`，仍受 RLS 与写入确认约束 | 15 |

第一阶段部署清单未启用用户目录。若另行启用，还需管理员角色和主体白名单。表授权、功能开关与工具角色同时生效，工具数量会随生成的表和配置变化。

## 第一阶段验收（历史基线）

- MCP SDK 2.5.0，Release 全量测试 **219 项通过**。隔离环境验证 Supabase ES256、Keycloak RS256、跨副本确认与角色边界。
- WorkBuddy 5.13.2 在同一入口识别出只读用户的 7 个工具与读写用户的 9 个工具。原生旧协议写入被拒绝。由 WorkBuddy 发起、独立 MRTR 测试客户端确认的一笔合成订单成功写入。两端复查及导出分别为 1 行和 2 行。
- 测试用户、授权、订单及确认记录已清理。实际使用写工具仍需支持 MRTR 的客户端。详见[权限与验收记录](docs/第一阶段-配置与验收.md)。

## 第二阶段统一入口

2026-12-24 开发 k3s 的 `/mcp` 已切至独立部署的委托、网关、Generic 和 Order，旧六容器服务下线，`/pilot/mcp` 返回 404。网关按权限提供 7 个通用读工具和 1 个订单核对工具。Order 通过内部委托调用 Generic，未开放独立订单入口。

委托服务统一使用 .NET 10。参阅[功能闭环验收](docs/第二阶段增强-功能闭环验收.md)和[k3s 部署步骤](docs/第二阶段增强-k3s隔离验证与交付.md)。

## 第二阶段 P1 隔离验收（历史基线）

Gateway API Standard 已收敛为 **v1.6.3**。本轮在临时 k3s 验证 Secret 加密与换票密钥轮换、边界 mTLS、NetworkPolicy、OTLP 和审计归档。只读网关仍是默认配置。显式启用 `-Mrtr` 后，带会话的网关新增、修改、删除、拒绝与重放测试通过。无会话写入仍受 Agent Router 1.3.0 限制。

- 通用 223 项、订单 28 项、断网边界 3 组全部通过。两名合成用户使用真实登录凭据完成 SDK 验收。按本轮范围跳过 WorkBuddy。
- 468 次短时计时调用全部通过。网关列表 P95 最大增量 229 ms，订单核对 P95 最高 465 ms。停用适配器后客户端改连预置只读实例耗时 4.743 秒。
- 目标环境的原 `/mcp` 与 HS256 配置保持不变。详见 [P1 证据、限制与复现步骤](docs/第二阶段-P1工程治理与隔离验收.md)、[审计迁移 011](docs/migrations/011_audit_lifecycle.sql) 和 [隔离集群脚本](tests/k3s/lab.py)。

## 第二阶段 P0 隔离验收（历史基线）

2026-12-23 已在独立 k3s v1.36.7+k3s1 节点验证 Traefik 3.7.19、Envoy Gateway 1.10.0、Agent Router 1.3.0 与 Envoy 1.40.2。Standard 1.5.1 → 1.6.1 → 1.6.3 的模拟路由升级通过，后两个版本均跑通真实 Keycloak 授权码、PKCE、标准换票和 Supabase HS256 双用户读取。

- [历史验收与复现命令](docs/第二阶段-P0控制面与身份委托验收.md) · [委托契约测试](tests/GenericMcp.Delegation.Tests) · [当前 .NET 委托服务](src/GenericMcp.Delegation.Host)
- .NET 主项目 222 项、订单项目 28 项、Node 断网边界测试 2 组均通过。非 Development 的 Order 服务需要交换客户端和独立工作负载凭据。原 Standalone 脚本保留用于回归。
- 现有目标环境 k3s、HS256 和原 /mcp 均未变更。测试集群使用独立网络与模拟旁路，网关仍限只读。

## 第二阶段首批隔离原型（历史基线）

2026-12-23 本地验证通过。主解决方案 222 项、订单解决方案 23 项测试均通过。两个临时 Supabase 用户通过 Agent Router 验证了 7 项通用读取工具及 1 项订单核对工具。未授予试点权限时仅能使用 7 项。现有 k3s 服务、HS256 和原始工具名保持不变。

- [架构与分步计划](docs/第二阶段-架构设计与分步实施方案.md) · [复现步骤、验收证据与剩余风险](docs/第二阶段-隔离原型与验收.md)
- [订单服务](samples/OrderMcp) 使用本地打包的 Core 0.4.0 和独立锁文件。主解决方案不包含订单项目，两套测试都要运行。
- [审计迁移 010](docs/migrations/010_audit_events.sql) 在 009 后独立执行，仅用于本次隔离验收。默认仍使用脱敏日志。网关只开放读取，写操作及故障注入在临时 Generic 直连通道测试。

## 数据库基础配置

第一阶段目标环境部署使用[统一迁移入口](deploy/k3s/README.md#数据库)。以下为通用只读环境的基础步骤。

- **新部署**依次执行 `001_exposed_tables.sql`、`002_readonly_role.sql`、`003_rls_policies.sql` 和 `005_read_only_launch.sql`。先创建实际业务表，按实际数据模型调整示例 `orders` 迁移。生产环境跳过本地种子 `000` 和旧自由 SQL 函数 `004`。
- **已有部署**如果安装了 `004`，执行 `005` 撤销 `PUBLIC`、`anon` 和 `authenticated` 的旧 RPC 执行权。迁移检查调用者是否仍通过继承取得执行权。
- **第二阶段持久审计**在 009 后执行 [010](docs/migrations/010_audit_events.sql)，需要归档和开放意图视图时再执行 [011](docs/migrations/011_audit_lifecycle.sql)。两者都不在 `deploy/k3s/unified.sql` 内。参见[权限与对账](docs/第二阶段-隔离原型与验收.md#3-审计与迁移)。
- 示例 `orders` 的读权限同时匹配用户 ID 和租户。对于带租户的行，JWT 必须带可信的 `tenant_id` 且值相符。无租户的行要求调用者没有租户，并匹配行属主。每张新增业务表都需要配置自己的授权与 RLS。其 Schema 元数据需要对 `mcp_readonly` 可见。 [迁移目录](docs/migrations) · [新增暴露表 SOP](docs/SOP-新增暴露表.md)

## 构建与依赖管理

主解决方案的七个项目从 [Directory.Build.props](Directory.Build.props) 继承 .NET 10、可空检查、隐式 using 和依赖锁文件配置。Host 通过 Tools 引用 Core，Generator 直接引用 Core。通用 Tests 引用 Host 与 Generator，Delegation.Host 有独立测试项目。独立的 [OrderMcp.slnx](samples/OrderMcp/OrderMcp.slnx) 另有 Host 与 Tests 两个项目。订单 Host 通过本地 NuGet 源消费 Core 0.4.0。`dotnet test GenericMcp.slnx` 不含订单测试或 Node 回归。

- [Directory.Packages.props](Directory.Packages.props) 统一维护直接包版本。各项目仅声明所需包名。Core 保留独立的打包版本，不全局提升传递依赖。
- [NuGet.Config](NuGet.Config) 在主解决方案仅启用 nuget.org。订单原型另用[专属配置](samples/OrderMcp/NuGet.Config)将 GenericMcp.Core 映射到本地候选包源。凭据留在开发机或 CI。
- 日常验证和发布使用 `dotnet restore GenericMcp.slnx --locked-mode`。有意变更依赖时，更新中央版本或项目引用后执行 `dotnet restore GenericMcp.slnx --force-evaluate`，评审并提交受影响的 `packages.lock.json`，再做锁定还原和回归。
- 定开 MCP 可通过发布的 Core 包复用公共能力。见[独立消费与隔离联调](docs/第一阶段-配置与验收.md#独立验证-core-包)。

## 配置与启动

构建目标为 .NET 10。缺失配置和仓库占位值会导致启动失败，实际值通过环境变量或部署的配置系统注入。

| 配置 | 用途 |
| --- | --- |
| `Auth__Mode` | `Supabase` 或 `Keycloak`，每个实例选择一种 |
| `Auth__Supabase__Issuer`、`Auth__Supabase__Audience` | Supabase 用户 JWT 的实际签发方和受众。受众默认是 `authenticated` |
| `Auth__Supabase__TokenValidation` | 默认 `Jwks`，使用 `Auth__Supabase__JwksUrl` 指定裸 JWKS HTTPS 地址。旧式 HS256 用户令牌配置为 `AuthServer` |
| `Auth__Keycloak__Authority`、`Auth__Keycloak__JwksUrl`、`Auth__Keycloak__Audience` | Keycloak realm 签发方、证书地址和预期受众 |
| `Supabase__Url`、`Supabase__AnonKey` | Supabase HTTPS 项目地址、publishable key 或 `role=anon` 的旧式 JWT |
| `Database__ReadOnlyConnectionString` | Schema 元数据连接。生产使用 `mcp_readonly` 和 TLS，推荐验证服务器证书 |
| `Mcp__PathBase` | 可选单段路径前缀。统一部署留空，保留 `/mcp` 和 `/healthz` |
| `Supabase__UsePostgrestSidecar` | 默认关闭。仅在 Pod 内已部署独立 PostgREST 时开启，数据请求使用 `127.0.0.1:3000` |

可选的 `SecretsDirectory` 指向已挂载的密钥目录，文件名用双下划线分层，例如 `Confirmation__Secret`。文件配置在默认配置源之后加载，启动后不自动重读。

### 可选的 OpenTelemetry

Generic 和 Order 默认均为 `Telemetry__Enabled=false`，不注册 OTLP 追踪和指标导出器，无需部署采集器。接入已有平台时，给两个服务设置 `Telemetry__Enabled=true` 和 `OTEL_EXPORTER_OTLP_ENDPOINT`，例如 `http://collector:4317`。开关在进程启动时读取。数据库审计和应用日志独立配置。

当前开发 k3s 需分别管理 Generic 和 Order 的部署配置。[旧开关脚本](deploy/k3s/Set-McpTelemetry.ps1)面向已退役的六容器工作负载，仅供[历史查阅](docs/第二阶段-k3s灰度验收.md#可选的-opentelemetry)。

`/mcp` 的调用者必须持有有效的用户 JWT，且数据库角色为 `authenticated`。Keycloak 模式须在目标 Supabase 环境验证同一枚令牌能够被 PostgREST 接受，且示例策略使用的 `sub` 能映射到 UUID 用户 ID。独立的 `/healthz` 端点报告进程状态和当前启用功能。

### 自托管 Supabase 的 HS256 用户令牌

为旧式 HS256 实例设置 `Auth__Mode=Supabase` 和 `Auth__Supabase__TokenValidation=AuthServer`。签发方按实际用户令牌的 `iss` 配置；自托管实例的签发方可能就是项目根地址。此模式不要求 `JwksUrl`。Host 将项目公开 API key 和用户 access token 发给配置项目的 `GET /auth/v1/user`，确认返回的用户 ID 与签发令牌的 `sub` 一致。

每次 MCP HTTP 请求会验证一次。Auth 拒绝令牌时 Host 返回 `401`，验证端点超时或不可用时返回 `503`。此模式需要 Host 能通过受信任的 HTTPS 连接到 Supabase Auth。MCP 进程无需配置 `JWT_SECRET` 或 `service_role`。

```bash
dotnet restore GenericMcp.slnx --locked-mode
dotnet test GenericMcp.slnx -c Release --no-restore
dotnet run --project src/GenericMcp.Host --no-restore --no-launch-profile --urls http://localhost:5180
```

包括 `initialize` 和 `tools/list` 在内的 MCP HTTP 请求都要携带 `Authorization: Bearer <用户 JWT>`。容器镜像使用 .NET 10 多阶段构建，非 root 用户运行，监听 8080。 [Dockerfile](Dockerfile)

## 生成与验证

只在已核对的开发或验证库上执行全量生成。若 `public.mcp_exposed_tables` 中的 `orders` 记录设置了 `allow_write=false`，重新生成会移除现有订单写方法。建议先用 `--output artifacts/generator-review` 查看预期产物，接入新表参考[新增表 SOP](docs/SOP-新增暴露表.md)。

```bash
dotnet run --project tools/GenericMcp.Generator -- --table orders --output samples/OrderExtension/Host/Generated
```

订单样例的编译目录已移至独立扩展。其他表使用单独的输出目录，避免将同一张表重复编译进多个程序集。生成器读取 `MCP_SCHEMA_CONNECTION_STRING` 或 `--connection`。全量生成会清除输出目录内带本生成器标识的旧工具和模型文件。`--table a,b` 只更新指定表。重新构建并部署后，新工具才加入目录。 [生成器产物说明](src/GenericMcp.Tools/Generated/README.md)

仅在一次性 PostgreSQL 测试库执行 `000` 至 `005` 后，运行下面的 SQL 回归。它覆盖旧 RPC 撤权、匿名读权限、两个用户的订单隔离和租户 claim 缺失的情况。

```bash
psql -v ON_ERROR_STOP=1 -f tests/GenericMcp.Tests/read_only_migration_regression.sql
```

部署到预发后，分别用真实 JWT 验证两名用户的查询和导出，核对工具列表和实际数据库权限，再开放公网入口。

[总体架构和分期方案](docs/通用MCP与定开MCP系统化落地方案.md)

## 本地文档站

使用 Node.js 22.23.4 或更高版本，在仓库根目录运行以下命令。文档站独立于 .NET 服务，无需启动数据库或配置凭据。

```bash
npm --prefix site ci
npm --prefix site start
```

打开终端显示的本地地址（默认 `http://localhost:4321/`），按 `Ctrl+K` 或 `⌘K` 搜索。左侧目录自动收录 `docs/**/*.md` 和项目、k3s、Core、生成工具的 README。新文档放在 `docs/` 下，以 `# 标题` 开头，用二、三级标题生成页内目录。源码和迁移文件链接指向 GitHub 的 `main` 分支。

- 写作时运行 `npm --prefix site run dev` 实时预览。全文搜索依赖构建生成的 Pagefind 索引，修改后重新运行 `npm --prefix site start` 验证。
- 运行 `npm --prefix site run build` 生成 `site/dist/`，可通过静态 HTTP 服务在站点根路径提供访问。发布前同时复核正文、静态资源和搜索索引。

## 在自己的网关发布文档

站点位于 `/docs/`，与 MCP 共用域名。页面和搜索索引可能向所有可达用户开放。只发布已脱敏的内容。提交或推送 Git 不触发部署。

.NET 10 迁移期间，可在独立检出目录执行 `dotnet run --file deploy/docs/Release.cs -- prepare`，使用 `inspect` 复核本地 OCI 候选。它与下列流程共用产物目录，不能并行准备。真实发布仍按已批准的单一流程操作，出现部分写入先核实现场。详见[迁移验收记录](docs/Python和Node.js技术栈统一迁移到.NET10技术方案.md)。

1. 使用 Node 24、Docker、Python 3.11+。运行 `npm --prefix site ci`。设置 `MCP_DOCS_ORIGIN` 为 HTTPS 源地址（仅域名及可选端口），`MCP_REGISTRY` 为 Harbor 主机及可选端口。准备可发布版本前还须设置 `MCP_EXPECTED_API`，未设置时只可本地构建。按需在 [清单](deploy/docs/resources.yaml) 调整命名空间、Gateway、镜像拉取 Secret，Harbor 项目为 `infra`。
2. 运行 `python deploy/docs/release.py prepare`。它检查本地工作区、站点、索引和 Nginx 镜像，输出候选版本。使用 `npm --prefix site run preview -- --base /docs --outDir dist-gateway` 预览。`watch` 只准备本地候选。
3. 仅在部署机上设置 `MCP_KUBECONFIG`、`MCP_EXPECTED_API`（完整 Kubernetes HTTPS API 地址）、`MCP_HARBOR_USER`、`MCP_HARBOR_PASSWORD_FILE`、`MCP_HARBOR_CA` 和 `MCP_GATEWAY_CA`。文件放在仓库外，使用最小权限。确保域名能解析。每次明确批准目标和版本后才运行 `python deploy/docs/release.py publish <版本号>`。脚本检查目标、预检清单、按摘要部署并验证 HTTPS。改变目标需重新准备。
4. 回退前核对上下文和历史版本。经批准后执行 `kubectl --kubeconfig <配置路径> -n supabase rollout undo deployment/generic-mcp-docs`，只回退文档工作负载。
