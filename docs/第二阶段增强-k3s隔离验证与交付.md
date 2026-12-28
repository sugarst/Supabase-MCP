# 第二阶段增强 · k3s 隔离验证与交付

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

**.NET 候选版已在隔离环境分开验证只读与可选写入。** 本轮证据见[功能闭环验收](第二阶段增强-功能闭环验收.md)。下方保留前次[性能基线](第二阶段增强-30分钟压测报告.md)，本轮未开展性能或长稳测试。另见[增强方案](第二阶段增强-轻量化微服务架构与生产化治理方案.md)和[现网接入方式](access.md)。

## 实际运行边界

| 工作负载 | 运行职责 | 网络边界 |
| --- | --- | --- |
| [Delegation](../src/GenericMcp.Delegation.Host/Program.cs) | .NET 10，两个副本。内省、绑定、按需换票、一次性兑换、共享配额、封装 Supabase 用户凭据 | 8081 HTTPS 接收可信入口。8080 mTLS 只接收网关的 `/generic` 与登记业务的 `/mcp` |
| [Gateway](../deploy/k3s/phase2/route.yaml) | 独立的 Agent Router 及 Envoy，工具前缀、目录、JWT 和授权。模板默认单副本 | 8443 仅委托可调用。回环端口 1980、1981 代理到兑换端与订单服务 |
| [Generic](../deploy/k3s/phase2/generic.yaml) | 两个副本。AuthServer、工具 RBAC、白名单、RLS、审计及仅监听回环的 PostgREST | 8443 仅接收委托数据调用。8444 默认仅允许 Order 上报，新增业务须显式配置证书、路径和审计登记 |
| [Order](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/phase2/order.yaml) | 单独部署，只验证业务令牌、调用获准工具和核对订单 | 网关访问 8443。通过 8444 的本服务代理以独立证书调用委托与审计。无数据库登录或 Supabase 用户凭据 |

Supabase 继续负责 Auth、数据和行权限。委托只使用 Auth API 和私有身份状态。独立使用 Generic 的项目无需引入聚合网关、身份表或业务 MCP。本轮不需要 Dapr、消息总线、Redis 或新增常驻调度服务。

### 身份、会话和操作语义

- 可信入口保留 `/mcp`，将 `/pilot/link` 转给 `/link`。新增的 `DELETE /session` 是候选内部路径，接入时需显式映射。只允许固定路径，不转发查询串和外部 `X-*` 头。请求体最多 64 KiB。禁止记录请求头、绑定正文和令牌。
- `POST /link` 需要内省通过的 Bearer 和用户自己提交的 Supabase 邮箱、密码。通过 Auth 校验账号与租户。同一登录重复绑定返回 409。发现租户变更时停用绑定并清除原登录。原外部主体用原账号重新认证，显式传 `reverify: true` 才能更新归属。若仍有同一登录，先调用 `DELETE /session`。详见[恢复与审计](第二阶段增强-功能闭环验收.md)。
- `DELETE /session` 结束当前委托登录。`DELETE /link` 在当前登录已关联且有效时删除整个绑定，级联清除该绑定的所有登录、凭据及委托。两个接口均幂等。它们不会退出上游 IdP。客户端应在退出上游前操作，并明确提示全端解绑的影响。
- 模板启用 `RENEW_SESSIONS=true`。切换模式会改变登录会话的索引方式。升级和回退时应让所有委托副本使用一致的开关，切换完成后重新登录并绑定。关闭续期时，会话最多持续 300 秒且受两端令牌寿命限制。开启续期时，同一签发者、主体、sid、客户端及资源才可继续，最长 8 小时、空闲 30 分钟，新 sid 重新登录。凭据临近到期时领取独占刷新权，按版本写回。刷新权悬挂超过 30 秒后再次访问会清除该登录，需要重新认证，禁止重复提交旧刷新令牌。
- 内省要求活动状态、签发者、客户端、有效期、资源与交换客户端受众、`generic.read`。业务调用还需试点标志和独立 scope。调用阶段只为目标服务换票，初始化和发现保留目录所需授权。按请求保存最长 60 秒的加密委托，外部令牌随委托密文保存。数据库只用摘要查找。实际工具调用先原子消费，提交后复核内省、用户、会话、凭据版本与过期时间。失败后不重放。每个主体默认每分钟 60 次工具调用，实验为 300 次，429 单列。
- [接入规则](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/phase2/rules.json)按完整工具名唯一登记。同一服务可登记多个工具，使用同一工作负载密钥。目录发现每个服务只发一个票据，调用时按工具精确选取 scope 和策略。兑换时核对工作负载、用户、授权内的策略版本、指定目标和唯一参数。策略变更后旧授权失效。

### 增加独立业务工具

以下示例为隔离验收的第二个工作负载。正式模板默认只开放订单。新接入方需要自己的服务、证书、受众与权限配置，不能使用 Order 的证书或密钥。

```json
[
  {"service":"review","audience":"review-mcp","tool":"review__visible","scope":"review.read","from":"item","target":"get_orders"},
  {"service":"review","audience":"review-mcp","tool":"review__schema","scope":"review.read","from":"resource","target":"describe_table","table":"lab_inventory"}
]
```

1. 把获批规则追加到 `RULES`，保留原有规则。`get_<表名>` 只接收原请求对应的非空 UUID 主键 `id`，明确拒绝 `get_order_operation`。`describe_table` 必须指定单一 `table`，原始参数和实际 `tableName` 均须一致。Generic 仍执行自己的目录、表列白名单和 RLS。新表的按主键查询还需要 Generic 已生成并部署对应的只读工具。仅配置规则不会生成工具。
2. 在 IdP 配置 `review-mcp` 和 `review.read`，为委托配置独立 `REVIEW_WORKLOAD_KEY`。在网关按服务配置后端、目录、试点条件和 scope，仅把 `X-Review-Token` 作为该后端的 Authorization。网络策略仅放行网关到业务端、业务端到 IdP、委托兑换端和 Generic 审计端。检查 TLS 两端身份。
3. 先运行 021，由受信迁移账户登记 `insert into mcp_private.audit_workloads(service,tool) values ('review','visible'),('review','schema');`。配置 `Audit__Workloads__review__Tool=visible` 与独立 `Audit__Workloads__review__Key` 对应 `/internal/review-audit`。其他工具使用 `Audit__Workloads__review__Tools__schema__Key` 对应 `/internal/review-audit/schema`，每个工具单独生成 32 字节密钥，使用 64 位十六进制字符串。旧 `Audit__OrderIngressKey` 保留。代理仅放行获批路径，逐条校验客户端证书 `CN=review`，按原路径转给 HTTPS 8082。凭据从 Secret 挂载。
4. 业务侧按 [ReadAuditResult](../src/GenericMcp.Core/Auditing/AuditSink.cs) 上报 JSON。接收端通过已登记路径和凭据确定服务及工具。禁止在事件中提交服务名、工具名、令牌、参数或原始主体。按本次 trace 核对两侧结果，分别核验调用号与主体。
5. 撤下工具时先阻断新授权和入口，等待受影响的委托和网关副本全部切换，核实旧副本不再就绪且 EndpointSlice 仅含新副本。用未过期票据确认明确拒绝，连接错误不能计作通过。再移除审计登记、代理放行、专用密钥与网络权限。整个服务下线时一并移除信任根及受众。保留历史审计，复测旧授权拒绝、原有工具可用。回退应用时保留 021，不能在同一服务仍有多条登记时恢复单列主键。

## 迁移与发布准备

已有基础权限和 009、010、011 的环境，由受信迁移账户按顺序执行 [012](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/012_identity_bindings.sql)、[013](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/013_delegation_sessions.sql)、[014](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/014_delegation_grants.sql)、[015](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/015_delegation_lifecycle.sql)、[017](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/017_binding_recovery.sql)、[018](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/018_workload_audit.sql)、[020](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/020_identity_upgrade.sql)、[021](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/021_workload_tools.sql)、[022](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/022_platform_upgrade.sql)、[023](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/023_catalog_governance.sql)、[024](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/024_identity_guard.sql)、[025](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/025_personal_tokens.sql)、[026](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/026_portal_sessions.sql) 和 [027](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/027_delegation_reservations.sql)，各一次。027 协调跨副本签发与刷新。先安装迁移，排空旧签发实例，再启用新版。026 安装短期登录态与单次回调存储，启用前请核对 [M3 试点步骤](MCP-统一认证-M3-开发者门户.md)。025 安装个人令牌对象，默认关闭接入，详见 [M2 部署与验证](MCP-统一认证-M2-个人访问令牌.md)。024 安装身份撤权对象，强制切换步骤见 [M1 身份状态与撤权](MCP-统一认证-M1-身份状态与撤权.md)。023 安装发布与撤权治理，在首次受控切换前保留未激活状态。激活会拒绝旧版无代次委托，请先按[交付指南](Generic-MCP-交付与治理.md)完成预检。022 关闭新增登记的默认暴露并收紧审计对账，旧登记保持原值。全新空库改用[平台基线](Generic-MCP-数据库基线与写入扩展.md)。021 将业务登记主键改为服务与工具的组合，沿用 018 的逐对登记检查，并移除 010 在活动表与归档表上的订单专用约束。已有 015 的环境从 017 开始。只读不需要 016 和 019。需要写入的项目另行核对[可选迁移与回执](MRTR-写操作确认流程.md)，按 016、019 的顺序执行尚未应用的版本。真实 Supabase 禁止执行实验种子、创建合成角色或覆盖已有用户。

升级到使用 `authorized_session` 的版本前，先停止受影响的委托写入，备份身份库，确认没有运行中的刷新，再执行 020。仅 017/018 无法处理新会话查询，新版就绪探针会拒绝流量。020 保留有效会话，清除旧版无开始时间的刷新会话及其凭据、委托，记录 `refresh_abandoned`。在无有效会话的隔离库中，以运行时身份执行 `select mcp_identity.apply('keys','{"ids":[]}');` 应为真，`select to_regclass('mcp_identity.read_revocations');` 应非空。带存量会话时用已预载密钥的副本检查 `/healthz` 返回 204，并用真实登录复查目录、撤销及恢复。

本地暂停读取由受信管理员按外部主体的 `principal` 登记到 `mcp_identity.read_revocations`。新请求、签发和兑换末次检查均拒绝，退出与解绑仍可用。删除该主体的暂停记录允许尚有效的会话恢复。不要给运行时账号直接读写表权限。审计归档角色可手动调用 `mcp_identity.purge_binding_events()`，每批最多清理 500 条超过 180 天的事件。应用回退保留增量表，旧版不检查 `authorized_session`，存在暂停记录时须先阻断入口，禁止直接还原旧版流量。

1. `mcp_identity` 不加入 PostgREST 暴露列表。分别给独立登录授予 `mcp_delegation_runtime` 和 `mcp_delegation_maintenance`，前者仅执行 `apply`，后者仅执行 `cleanup`。身份登录不需要业务数据权限。应用连接强制 `SSL Mode=VerifyFull`，连接池每副本最多 8。维护函数分批清除过期会话、委托和旧计数，持久绑定保留。
2. [Kustomize 基础清单](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/phase2/kustomization.yaml)不创建公网路由。使用环境 overlay 替换占位镜像为可用的非 root 固定摘要，更新 `route.yaml` 的 issuer、resource 和公有 JWKS。该文件给独立路由器读取，禁止作为集群 CRD 应用。补充当前命名空间可信 `app=entry` 入口和到指定数据库、IdP、Auth、可选 OTLP 的最小出站规则。模板只放行内部依赖及 DNS，缺少 overlay 时外部依赖不可达。
3. 每个工作负载提供独立 `<服务名>-tls`，含 `tls.crt`、`tls.key`、`ca.crt`。使用工作负载专用信任根，客户端和服务端用途匹配，证书 CN 与 DNS SAN 为短服务名。按依赖补足出站信任链。限制写入 Secret 和工作负载标签的权限。
4. [维护 CronJob](../deploy/k3s/phase2/cleanup.yaml)默认暂停，需准备 `maintenance-env` 的 libpq 连接变量、`identity-db-ca` 的 `ca.crt`、受限网络策略和 psql 镜像，再启用每两分钟清理。过期拒绝不依赖清理任务。
5. 通过密钥托管系统提供下表配置。先让所有副本识别新旧两把密钥，再切换写入密钥，等旧会话、委托过期并清理后退役旧密钥。配置随进程启动加载。`/healthz` 检查状态库权限和有效会话凭据的密钥标识，不能证明所有密文可解密或上游可用。发布前另用加密样本验证。

| 名称 | 必要项 |
| --- | --- |
| `adapter-env` | `ISSUER`、`RESOURCE`、`WEB_CLIENT`、`EXCHANGE_CLIENT`、`EXCHANGE_SECRET`、`AUTH_URL`（截至 `/auth/v1`）、`ANON_KEY`、`IDENTITY_DB`、`SEAL_KEY`、`WORKLOAD_KEY`。可选 `PREVIOUS_SEAL_KEY`，其他服务用大写服务名加 `_WORKLOAD_KEY`。封装密钥与各工作负载密钥独立生成，每个 32 字节，编码成 64 位小写十六进制 |
| `router-env` | 跨副本共享且彼此独立的 `AIGW_MCP_SESSION_ENCRYPTION_SEED` 和 `AIGW_FILE_ID_ENCRYPTION_SEED` |
| `generic-env` | `Supabase__Url`、`Supabase__AnonKey`、`Auth__Supabase__Issuer`、`Database__ReadOnlyConnectionString`、`Audit__ConnectionString`、`Audit__CorrelationKey`、`Audit__OrderIngressKey` |
| `rest-env` | `PGRST_DB_URI`、`PGRST_JWT_SECRET`。只给 PostgREST，沿用底座 HS256 |
| `order-env` | `Delegation__Issuer`、`Delegation__JwksUrl`、`Delegation__ExchangeClient`、`Delegation__WorkloadKey` 与 `Audit__OrderIngressKey` |

## 隔离环境复现

在仓库根目录使用 .NET 10、Node 24、Python 3.12 或 3.13（PyYAML、cryptography）、kubectl 及单文件 `KUBECONFIG`。确保目标集群执行 NetworkPolicy、有独立命名空间和临时配额，能调度 950m CPU 请求与 3300 MiB 内存请求。脚本限制 19 个 Pod，内存上限合计 5800 MiB。禁止以 Python 优化模式运行，以免跳过断言。

[实验脚本](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/k3s/lab.py)使用现有批准的镜像，无本地 Docker、宿主机挂载、对外监听或镜像推送。先在被忽略的 `artifacts/p2lab/images.json` 准备下列键到镜像引用的 JSON 字典，不得包含密码。实际部署时优先固定摘要。

| 键 | 镜像要求 |
| --- | --- |
| `db`、`auth`、`postgrest` | Supabase PostgreSQL 17（含 initdb 和 psql，默认 UID 100，可用 `LAB_POSTGRES_UID` 覆盖）、Supabase Auth service、PostgREST |
| `kc`、`edge`、`router` | 支持标准交换的 Keycloak 26.8、Nginx、含 sh、`/bin-aigw` 和 `/bin-envoy` 的 Agent Router（Envoy 1.40.2） |
| `generic`、`order`、`adapter` | 带 sh、tar、sha256sum 的 ASP.NET 10 基础运行时，兼容 OrderMcp.Host 的 ASP.NET 10 运行时，及仅用作客户端和合成业务夹具的 Node 24 镜像 |

`generic` 镜像仅提供运行时。脚本从以下三个 publish 目录选取 DLL、deps 和 runtimeconfig，通过分片 ConfigMap 和校验摘要传入空卷。镜像构建、签名和发布流水线仍需另外验证。脚本实验实例的配额、临时凭据、探针和网络策略与部署模板分开维护。

```powershell
dotnet restore GenericMcp.slnx --locked-mode
dotnet publish src/GenericMcp.Host -c Release --no-restore -p:UseAppHost=false -o artifacts/p2lab/generic
dotnet publish src/GenericMcp.Delegation.Host -c Release --no-restore -p:UseAppHost=false -o artifacts/p2lab/adapter
dotnet pack src/GenericMcp.Core -c Release --no-restore -o artifacts/phase2/feed
./tests/phase2/Restore-Order.ps1
dotnet publish samples/OrderMcp/OrderMcp.Host -c Release --no-restore -p:UseAppHost=false -o artifacts/p2lab/order
dotnet test tests/GenericMcp.Delegation.Tests -c Release --no-restore -warnaserror
python tests/k3s/lab.py prepare
```

委托运行时只支持 .NET 10。`contracts` 与本地 Kestrel 测试共同读取[公共入口契约](../tests/GenericMcp.Delegation.Tests/entry-contract.json)。集群内 Node 进程仅承担客户端、合成业务和故障模拟等测试任务。Order 在 Development 也必须配置 `Delegation__ExchangeClient` 和独立 `Delegation__WorkloadKey`。外部令牌携带 `order_grant` 时拒绝访问。回退使用配套的 .NET 10 版本，旧内存登录须重新绑定。

记录输出的临时命名空间名。私有仓库需要运维在此命名空间预置获批的只读拉取 Secret，将 `LAB_PULL_SECRET` 设置为其名称。脚本只引用 `imagePullSecrets`，不会查找其他命名空间的凭据。后续操作根据本地 `owner.json` 校验命名空间 UID。每步确认成功后继续。

| 顺序 | `python tests/k3s/lab.py <动作>` | 验证内容 |
| --- | --- | --- |
| 1 | `provision`，`status` | 创建临时数据库、测试 realm 和客户端，等数据库初始化完成、Keycloak 就绪。PG 使用 emptyDir，Keycloak 使用开发模式，不能用于生产 |
| 2 | `migration-test`，`database`，`probe` | 先在无 Service 的临时 PostgreSQL Pod 演练迁移、权限和归档并清理。仅在新库执行一次基础迁移和身份迁移，启动 HS256 Auth。等两个探测地址均返回 200 |
| 3 | `apps`，`status`，`restrict`，`boundaries`，`preview` | 等各容器就绪，限制网络，验证端口拒绝、共享计数、清理权限与 Kustomize 服务端 dry-run |
| 4 | `contracts`，`exercise`，`cross`，`recover`，`handoff`，`order-rollout` | 共享 HTTP 契约、合成双用户 PKCE、跨副本、重启、网关定向切换、订单独立滚动及回退 |
| 5 | `refresh`，`tenants`，`recovery`，`identity-upgrade`，`reader`，`parity`，`canary`，`interrupt`，`live-auth`，`sessions`，`quota`，`withdraw`，`order-errors`，`faults`，`auth-timeout`，`auth-down`，`order-down`，`maintenance` | 先解除前序绑定。覆盖续期、身份恢复、撤权、租户隔离、跨副本配额、撤表、状态库及依赖故障、隔离告警和清理 |
| 6 | `write-suite` | 独立写入验收。依次执行开关、三种写操作、两轮间失败、跨副本丢响应，在 finally 恢复只读并核对确认密钥已移除，随后复查目录与调用。执行机意外中断时单独执行 `readonly` 和 `exercise` |
| 7 | `inspector` | 先按下节安装客户端。验证精确目录、本人订单、CSV 和试点核对。功能验收无需执行压测 |
| 8 | `review-realm`，`probe`，`review-on`，`review`，`review-revoke`，`review`，`review-retire`，`review-off`，`exercise` | 重建临时 realm 后等待探测均为 200，再接入第二个合成 MCP。移除服务和策略后复测原有目录 |
| 9 | `keys`，`preview`，`cold-release`，`release`，`defaults`，`destroy <本次命名空间名>` | 密钥预载与回退、模板预检、隔离覆盖配置下部署并整栈回退、恢复短会话只读默认值并复测。确认名称和 UID 后清理 |

仅在可中断的实验命名空间执行 `cold-release`。它记录四个应用的副本数，缩到零并确认旧 Pod 全部退出，随后从渲染产物新建四个临时 Deployment。保留原 Service、数据库、Auth、Keycloak、网络策略、证书与测试镜像。验证双用户、跨副本和网络后，删除本次创建的临时 Deployment，恢复原副本数，重建客户端会话并验证非预期路径。若执行机中断，先核实命名空间 UID，检查带 `trial=cold` 的四个临时对象，清理本次对象后按演练前记录恢复副本。常规 `release` 逐个替换原 Deployment 并按逆序还原。两者均禁止在真实业务命名空间执行。

已有实验库已运行 020 且未运行 021 时，先执行 `upgrade-audit`，再重新发布三个 DLL 目录并运行 `upgrade`、`upgrade-generic`、`upgrade-order`。不要在存量库重复执行 `database`。已有 review realm 且已撤下服务时，用 `review-certs` 重新签发测试凭据，随后运行 `review-on`。每次 `review` 用同一票据、两个副本和 100 条完成 TLS 握手的连接同步发送请求，只验证一次消费。再次运行可以检查旧日志不会满足本次断言。执行 `review-revoke` 时保持实验库仅有本次测试登录，确保没有其他用例改动授权或 Auth 夹具。`review-retire` 在保留工作负载证书的情况下撤下规则，使用仍有效的旧授权与缓存工具名复测拒绝，再删除审计登记并用原密钥验证拒绝。无论结果如何，都应执行 `review-off` 清理信任和测试资源。

`parity` 使用临时回环客户端对照七项读取，结束后移除客户端。该步骤不运行基准。`interrupt` 通过仅监听 Pod 回环地址的 Auth 转发夹具模拟丢响应及刷新副本退出，恢复有效期后继续。故障夹具、合成业务和测试密钥均不得进入正式模板。

验收脚本将订单核对、第二业务服务和写入对账的本轮关联编号与事件分类追加到忽略目录 `artifacts/p2lab/functional-audit.jsonl`。每行包含动作、UTC 时间及本批事件。成功判定来自本轮实际返回的 trace 或操作号与数据库精确关联。文件仅用于复核，不作为后续运行的通过条件。日志不保存原始令牌、参数、确认凭据或主体标识。

### 客户端准备

将 Inspector CLI 安装在忽略目录，使用本地回环隧道连接隔离的委托服务。测试脚本通过标准输入向客户端进程传递合成用户令牌，保留 TLS 对端名与 CA 校验。需要临时的 `pods/portforward` 权限。

```powershell
npm install --prefix artifacts/p2lab/inspector --ignore-scripts --no-audit --no-fund --no-save @modelcontextprotocol/inspector@2.20.0
python tests/k3s/lab.py inspector
```

### 单独授权的性能测试（本次跳过）

先完成双租户准备和维护任务。每批使用新的 `LAB_BATCH`，全部命令均在仓库根目录执行。直连测试临时增加同 Pod 回环客户端，完成后立即移除。诊断时在 `apps` 前设 `LAB_PROFILE=true`，运行 `auth-bench` 和 `phases` 查看用户校验与近两分钟依赖耗时。

```powershell
$env:LAB_BATCH = [guid]::NewGuid().ToString("N")
$env:LAB_ROUNDS = "5"
function Invoke-IsolatedTest {
    python tests/k3s/lab.py @args
    if ($LASTEXITCODE) { throw "隔离测试失败" }
}
try {
    Invoke-IsolatedTest bench-on
    Invoke-IsolatedTest direct
} finally {
    Invoke-IsolatedTest bench-off
}
Invoke-IsolatedTest read
Invoke-IsolatedTest order
node tests/k3s/gate.mjs
if ($LASTEXITCODE) { throw "阶梯未通过" }
foreach ($stage in @("smoke", "30m")) {
    Invoke-IsolatedTest soak $stage
    Invoke-IsolatedTest monitor $stage
}
```

持续测试只读。监控程序运行在操作机，需保持连通并可读取节点指标。若监控进程中断，应立即恢复监控或停止本次测试 Job。单个 Job 无自动重试，期限为测试时长加 180 秒。`30m` 是独立短测。完整长稳仍要求在资源获批后先 `8h` 再 `24h`，逐个启动并执行同名 `monitor`，不能以短测代替。

## 历史验收记录

以下是前一版的实测快照，保留当时限制以便对照。新版已增加公共契约、业务审计登记及操作号查询，并在 k3s 复验写入。当前状态以[本轮结果](第二阶段增强-功能闭环验收.md)为准。

本轮使用现有单节点 k3s 的独立命名空间和合成身份。未导入现网用户、私钥或业务数据。仅使用已获准的拉取凭据获取现有镜像。未给集群安装 CRD、控制器或公网路由。

| 范围 | 实测和限制 |
| --- | --- |
| M1 | 主解决方案 225 项通用测试及 6 项委托测试通过，独立 Order 28 项通过。核对 TRX 和 3 份不同的 Cobertura 报告。Node 旧版委托 3 项、性能门槛与窗口校验 3 项、Python 工程治理 4 项通过。以上是迁移前的历史结果，现行门槛见[闭环验收](第二阶段增强-功能闭环验收.md) |
| M2 | 指定委托 A 绑定、B 初始化，重复绑定 409。同主体两个登录，单独退出一个不影响另一个，全量解绑后两端均拒绝。10 个数据库连接共 100 次消费仅一次成功。4 个请求并发触发真实 Auth 刷新，凭据版本只增加一次。撤权后旧刷新结果无法写回 |
| M3 | 19 个模板对象通过服务端 dry-run。首次仅限制入站时客户端仍能连通内部 TCP 端口，补充客户端出站限制后复测，委托内部端、Generic 数据和审计、网关、订单、数据库共 6 个端口均无法直连。Order 单独滚动重启及回退前后其他三个服务的 Pod UID 集合不变。新增 `review__visible` 后试点目录从 8 增至 9，允许本人订单、拒绝跨用户读取，移除后回到 8。公共服务无需为该工具修改代码，网关和委托需加载新配置 |
| M4 | 试点与普通用户分别 8 和 7 项工具。RLS 只返回本人订单，状态匹配及不匹配、伪造头、缓存工具越权调用、写入拒绝、Order 与 Generic 审计关联均通过。委托、网关分别滚动重启后原会话仍可读取 |
| M5 | 权限故障注入时委托返回 503，恢复后原登录继续。IdP 不可用和证书名称不匹配均拒绝返回业务数据，恢复后可读取。隔离 HTTPS 接收器收到 2 次触发和 2 次恢复，未测试正式告警平台。数据库配额、最小权限 TLS 清理任务及定时调度通过。短测结果见[压测报告](第二阶段增强-30分钟压测报告.md)，8 小时和 24 小时长稳未完成，未测试跨节点容灾 |
| M6 | 隔离库应用[可选 016](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/optional/016_atomic_order_writes.sql)。两轮 MRTR 新增、修改、删除、取消、篡改与重放拒绝、版本冲突及 3 条操作回执关联审计通过。修改和删除在第一轮读取 RLS 下可见的行版本，签名绑定短期 `xmin`，DML 再校验。确认消费、DML 和回执在同一事务内。受权 DBA 可按 `order_operations.operation_id = audit_events.confirmation_ref` 对账。跨新确认的业务幂等与用户自助查询未提供，保持正式写入关闭 |
| M7 | 除集群内协议脚本外，独立 MCP Inspector CLI 2.20.0 经回环隧道验证试点与普通用户 8/7 项目录、本人订单和试点核对成功。两者均为合成身份。未使用 WorkBuddy 桌面端、正式路由或真实用户 |

### 网关定向切换

`handoff` 将 Service 定向至网关 A、B，核对 EndpointSlice 仅有指定后端并重建委托连接池。A 初始化后在 B 取消 `text/event-stream` 响应读取，原会话随后完成目录、通用读取和订单核对。这里只验证客户端取消及会话恢复，不证明后端在途执行已终止。`write-handoff` 同时定向网关和 Generic，A 预备、B 提交并在 HTTP 200 后丢弃响应体，A 重放被拒。数据库仅有一次效果与一条回执。已恢复单网关只读配置。该实验未覆盖生产网络故障下的高可用。

### 历史基线与本轮结果

两次各 87 次 `generic__list_orders` 调用，每个并发工作者执行 3 次，两名合成用户交替访问。174 次结果均正确。第二轮将只读的会话和转发前校验改为单条快照查询。短样本不能证明稳定容量或确定性能变化原因。

| 并发 | 1 | 4 | 8 | 16 |
| --- | ---: | ---: | ---: | ---: |
| 第一轮 P95（ms） | 239 | 1242 | 2758 | 6465 |
| 第二轮 P95（ms） | 349 | 1470 | 2895 | 5981 |

此前 4 并发起超过建议的 500 ms。本轮显式配置实验 Auth 连接池、调整路由 CPU 上限与本地并发保护、复用 mTLS 连接后，16 并发网关读取 P95 为 393 ms，较直连增加 96 ms，订单核对为 729 ms。限速持续 1,805 秒，1,805 次业务调用无非预期错误。完整口径、单副本和双副本对照、前期失败样本见[压测报告](第二阶段增强-30分钟压测报告.md)。

### 收尾核对

切回默认 300 秒短会话和每分钟 60 次的配置后，双用户、跨副本、单独退出、全量解绑、网络隔离及维护函数再次通过。对四个工作负载当时每个容器最近最多 500 行日志执行令牌、密码和私钥特征抽查，命中数为零。临时命名空间已删除，确认临时拉取 Secret 与合成数据不再保留在该命名空间。原正式 Deployment 仍为单副本就绪，HTTPRoute 后端未切换。

隔离环境清理后，全量测试复跑发现旧的写确认校验接受非标准的签名编码。已要求签名使用签发时的无填充 Base64Url 形式，验证拒绝非标准输入后仍能正常消费原令牌。该修复已通过本地全量测试，未再部署至 k3s。正式启用写入前需用最终镜像重新执行写入验收。

### 放行与回退

正式写入需要独立审批、数据库白名单和 RBAC、持久审计、确认密钥、`Features__WriteAdapter=orders-v1`、递增的 `Features__WritePolicyVersion`、`Features__Crud__Write`、`ENABLE_MRTR` 与网关授权同时配置，模板默认只读。结果不明时先查回执与审计，不自动重发。

在只读门槛通过并获得独立切流批准前，保留旧入口和现有 HS256 配置。候选发布按版本同时记录镜像、路由、密钥版本和委托规则。出现越权、撤销失效、审计缺口或持续超时，先关闭候选入口，恢复匹配版本的旧配置并要求重新登录。保留新增表与审计证据，不删除共享数据库。
