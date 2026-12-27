# MCP 统一认证 M1 · 身份状态与撤权

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

> **使用范围**　本文保留 M1 隔离验收记录。开发 k3s 已启用 PAT 和 OAuth，客户端操作见[登录与接入指南](access.md)。部署当前版本请同时核对第 2 节的迁移顺序。

> 2026-12-25 · [改造方案](MCP-统一认证与开发者接入体验改造技术方案.md) · [M0 对照实验](MCP-统一认证-M0-隔离验证.md) · 基线提交 `10a7324`

## 1. 解决的问题

M0 发现主体在 Keycloak 停用后再启用，旧访问令牌内省可以重新返回 `active=true`。仅检查令牌的签发时间也有缺口，旧刷新凭据可能换到签发时间更晚的令牌。M1 将**用户原登录时间**与**本地持久化的撤权时间**比较，同时销毁受影响的绑定会话。启用账号不会恢复旧授权。

本次只在隔离副本启用。M1 隔离验收期间公开入口仍按原 OAuth 方式接入。**PAT 签发、校验、轮换、权限快照和长期双端自动刷新属于 M2**，本次没有对外提供个人令牌或长期授权接口，也没有把离线令牌交给客户端。

### 认证路径

1. M1 隔离环境只接受桌面 OAuth，保留的 `mcp_pat_` 前缀（含大小写变体）返回 401。当前[委托入口](../src/GenericMcp.Delegation.Host/DelegationEndpoint.cs)仅在启用 PAT 接收时于 `/mcp` 校验规范 PAT，失败不转交 Keycloak。开启发现后还可接受预登记的原生 OAuth 客户端。门户与内部受托身份分别校验，二者的访问令牌都不能直接提交给公开数据入口。
2. [身份校验](../src/GenericMcp.Delegation.Host/Identity.cs)沿用签发方、受众、客户端、主体、会话、权限和有效期检查。开启保护后要求内省返回数字型 `mcp_auth_time` 或 `auth_time`。优先读取 `mcp_auth_time`，仅在字段不存在时读取 `auth_time`。必须是正整数秒，最多允许超前服务端时钟 5 秒。两者缺失时拒绝，禁止用 `iat` 代替。[OpenID Connect 对 auth_time 的定义](https://openid.net/specs/openid-connect-core-1_0.html)指用户完成认证的时间。
3. [事件读取器](../src/GenericMcp.Delegation.Host/IdentityGuard.cs)核对管理事件配置，查询当前用户最新的 `USER UPDATE/DELETE`。登录时间精度为秒，撤权时间精度为毫秒。**同一秒保守拒绝**，下一秒重新登录。每个副本每轮结束后等待 15 秒，再读取最近 100 条变更。后台扫描用于提前清理，前台逐用户查询弥补两次请求间的快速启停和批量扫描遗漏。
4. [024 迁移](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/024_identity_guard.sql)以主体哈希为键，在同一事务中推进撤权时间和版本，暂停绑定，清除关联长期授权、会话、密封凭据和未用票据，追加不含上游令牌的状态事件。撤权用独占事务锁，签发、兑换、刷新写回及最终检查使用同一主体的共享事务锁。外部 HTTP 不持有数据库事务。既有 020 读权限暂停及 023 治理代次继续独立生效。
5. 重复观测不会重复失效，过时事件不能撤销新登录。如果已记录的提供方事件从前台查询中消失或回退，拒绝放行。账号正在被管理员阻断时，上游事件不能解除阻断。重新登录后通过 `POST /link` 提交原 Supabase 账号证明和 `reverify: true`，建立全新的绑定版本。旧票据和迟到的刷新结果无法写回。
6. 成功响应转发前复查活动会话。受保护的外部持续响应每 10 秒重新内省并检查会话，拒绝时取消传输。已交给后端的操作可能完成，已发送给客户端的数据无法收回。此处的 10 秒是检查周期，需另计提供方和网络耗时。

### 内部长期身份存储

[PersonalAuthorizations](../src/GenericMcp.Delegation.Host/PersonalAuthorizations.cs)要求 OAuth 持有人、活跃绑定、相同主体、相同租户、独立 GoTrue `session_id` 和包含 `offline_access` 的受托用户令牌。两端凭据分别用已有 Vault 密封，认证上下文包括资源、受托客户端、主体、租户身份、授权 UUID、绝对期限和提供方。替换授权、调换密文或修改期限都会失败。原始口令不入库。

数据库只为每个绑定版本和资源保留一份授权，最长 30 天。M1 用授权 UUID 标识一份授权，撤销时删除密文。过期立即拒绝读取，原维护函数每次清理至多 500 份过期授权。`keys` 对活跃桌面与长期授权的密钥版本都做检查。每个环境使用独立身份库及密钥。M1 只提供内部建档、读取和销毁，尚无使用这份授权自动执行请求的通路。[M2](MCP-统一认证-M2-个人访问令牌.md) 增加双端刷新代次和租约。[M3](MCP-统一认证-M3-开发者门户.md) 在原授权仍存在且满足续授权条件时保留 UUID，替换两端密文并重置代次。因此不能单凭 UUID 判断凭据是否轮换。

## 2. 部署与回退

### Keycloak 与网络

- 在目标 realm 开启[管理事件保存](https://www.keycloak.org/docs/latest/server_admin/index.html)，关闭保存事件详情。事件历史应覆盖可能继续存在的最长登录、离线会话及授权周期。禁止随意清空。需要对时间同步、存储故障、事件缺口和清理任务告警。
- 公开客户端 `desktop` 与内部受托客户端使用受信任的登录时间声明。本次 Keycloak 26.8.1 实测默认内省没有该声明。按[实验配置](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/k3s/m1.py)，添加 `oidc-usersessionmodel-note-mapper`，会话字段取 [AUTH_TIME](https://www.keycloak.org/docs-api/latest/javadocs/constant-values.html)，声明名 `mcp_auth_time`，类型 `long`，开启内省输出。不得从用户可编辑字段取值。上线前用真实登录和刷新复核值保持不变。
- 独立机密客户端 `mcp-events` 仅启用服务账号，关闭直接密码和标准登录流程。授予 `realm-management/view-events`，限制客户端作用域，禁止给委托服务 `manage-users`。只在受信任的内部通道放行 [Admin REST](https://www.keycloak.org/docs-api/latest/rest-api/index.html) 下同一域的 `GET events/config` 与 `GET admin-events`。实验中的用户启停控制端独立于委托副本，禁止用于正式服务。
- 如使用外部域名作为 issuer，须确保内部 DNS、证书、代理路径及查询参数完整，不能为了读取事件把管理接口挂到公开 MCP 路由。`ISSUER` 必须是固定 HTTPS 地址且以 `/realms/<realm>` 结尾。服务端不跟随重定向。

| 委托配置 | M1 要求 |
| --- | --- |
| `IDENTITY_GUARD` | 显式置 `true` 才启动事件核对。未切换的 OAuth 部署可保持原配置 |
| `EVENTS_CLIENT`、`EVENTS_SECRET` | 专用事件读取器及独立 Secret，与桌面、受托、交换客户端分开。不得提交真实值 |
| `DELEGATED_CLIENT` | 可选。隔离实验使用 `mcp-pat-agent`，不替换 `WEB_CLIENT=desktop` |
| `PAT_ACCEPT_ENABLED`、`PAT_ISSUANCE_ENABLED`、`PORTAL_ENABLED` | 复现纯 OAuth 阶段时全部关闭。当前版本默认关闭，任一开启都会启用个人授权配置检查，所需参数见 [M2](MCP-统一认证-M2-个人访问令牌.md) 和 [M3](MCP-统一认证-M3-开发者门户.md) |
| `SEAL_KEY`、`PREVIOUS_SEAL_KEY` | 轮换须保留活跃授权与会话仍依赖的旧密钥，先查就绪状态再退役 |

### 升级顺序

1. 先备份并演练恢复。新库走[平台安装入口](migrations/platform/install.sql)。024 是 M1 的历史增量。当前版本从 023 升级须由迁移所有者依次执行缺少的 024、025、026、027，每项一次。已到 026 的库只补 027。详见[数据库基线](Generic-MCP-数据库基线与写入扩展.md)。[委托就绪检查](../src/GenericMcp.Delegation.Host/State.cs)在保护开启和关闭时都要求 `mcp_identity.read_reservations` 存在。切勿重放初始化脚本。
2. 安装 024 时 `guard_policy.required` 默认为假。先完成 027，排空旧签发实例及在途请求，再用隔离流量验证新版，确认 `GET /healthz` 为 204、事件首轮成功、受信任时间声明存在且令牌刷新后不变。任何尚未建立可信历史的旧登录都应先经平台阻断并重新验证。已启用强制保护的库须保留原开关和撤权记录，跳过下一步的首次启用操作。
3. DBA 在已确认的目标库执行 `UPDATE mcp_identity.guard_policy SET required=true WHERE singleton;`。复核恰好更新一行。强制切换后旧入口 `apply` 拒绝请求和就绪检查。新入口 `apply_guarded` 继续执行既有权限及发布检查。应用账户无权关闭数据库开关。
4. 故障时先停止接流，保留 024、强制状态及撤权记录，回到已验证且支持保护的构建。没有兼容构建时应保持阻断，修复事件源后再恢复。不要靠删除撤权记录、重置强制开关或恢复旧凭据解锁用户。

### 管理员阻断和解除

身份运维角色 `mcp_identity_operator` 没有直接改表和读取密文的权限。主体为可信身份服务从 issuer、用户 ID 与 Auth URL 派生的 64 位小写十六进制摘要。不可使用邮箱、显示名或客户端传入的主体。以下为 psql 示例。首次版本为 0，以后以最近一条记录为准。执行前复核主体和预期版本。

```sql
SET ROLE mcp_identity_operator;
SELECT revision, reason, occurred_at
FROM mcp_identity.access_events
WHERE principal = :'subject' ORDER BY revision DESC LIMIT 1;
SELECT mcp_identity.set_principal_block(:'subject', true, :expected_revision);
RESET ROLE;
```

本地阻断提交成功后再执行上游停用或注销。解除前先核实本人和上游状态，重新查询版本，将 `true` 改为 `false` 并提交当前版本。版本过时会失败，禁止盲目重试。解除后仍需重新登录并重验绑定。紧急处置不要只操作 Keycloak。

## 3. 验收记录

同一 k3s 集群临时命名空间 `mcp-verify-m1-21ef30bb`，独立 Keycloak 26.8.1、GoTrue、PostgREST 和 PostgreSQL 17.6，两个委托副本。沿用 M0 十个摘要锁定的镜像，在临时卷加载本分支的 .NET 10 Platform 发布物。初始化容器校验归档和程序集，编排器核对两个 Pod 的启动命令和校验结果。委托 DLL 的 SHA-256 为 `c68f79ea4e415796a947ce9b9a48281b9d848b47ed88331051c4219753315f8f`。此次未构建或推送发布镜像。

| 验证 | 实测 |
| --- | --- |
| OAuth 与工具契约 | 普通身份 7 项，获批身份 8 项。直接调用表、视图、表结构、列表、计数、单条、CSV 和订单核对。仅本人一行可见，结构返回显式只读权限。正常刷新后原会话继续工作 |
| 入口分离 | 内部受托用户令牌直接提交到公开绑定路径返回 403，关闭的 PAT 返回 401 |
| 停用期间无请求 | 后台自动暂停绑定并清理会话。随后旧请求返回 403 |
| 启用后再次内省 | Keycloak 对旧访问令牌返回活动，MCP 读取与旧身份重新绑定均为 403。旧刷新凭据取得的新版访问令牌仍被拒绝，原登录时间未变 |
| 本人恢复 | 新登录缺少明确重验返回 409。补齐同一 Supabase 账号证明后计数为 1。老会话仍为 403 |
| 两次访问间快速停用及启用 | 中间不发 MCP 请求，原访问和原身份重绑均为 403 |
| 平台阻断和解除 | 阻断、解除后使用原会话、解除后沿用原登录重绑均为 403。重新登录并重验可恢复。旧授权不随解除自动复活 |
| 租户与审计 | 另一用户正常查询。变更其租户后请求为 403。本人其他租户、空租户及同租户他人记录不可见。按本轮 8 个不同 `traceId` 核对 24 条结果，每组恰好包含能力检查、内部读取和业务核对，调用号独立 |
| PostgreSQL 迁移及竞争 | 三个独立临时实例覆盖空库、带业务数据及活动会话的旧库、已有发布与阻断记录的治理库。两个连接以 `pg_blocking_pids` 确认兑换等待撤权事务，提交后兑换失败且未用票据被移除 |
| 持久化 | 两个委托 Pod 的 UID 全部更换后，数据库撤权版本、截止时间和强制策略保持不变。应用恢复就绪 |

本地共 482 项通过，包括 Generic 265、委托 87、Order 30、Inventory 6、Node 验收 19、Python 治理 7、目录与交付 68。冻结目录 8 项零差异，`shadow` 与 `enforce` 覆盖层检查及两套离线接入、移除演练通过。数据库检查项目编译通过，真实数据库验证使用集群中的临时 PostgreSQL。长连接撤权采用可取消的持续传输单测，未做长稳或容量测试。

首次目录检查读到了旧缓存。按 CI 设置独立 `MCP_CATALOG_OUTPUT` 后由本轮 .NET 测试重新生成证据。补齐元数据实测时，恢复前后完整重复全部调用曾命中 `internal/capabilities` 限流。保留配额，首次逐项覆盖，恢复后复查计数与四种订单边界。两次失败均未计为通过。

## 4. 复跑与证据

按 [M0 隔离准备](MCP-统一认证-M0-隔离验证.md)提供单个 `KUBECONFIG`、获批 `M0_RELEASE` 和十项镜像锁。M1 使用独立的 `artifacts/m1/images.json`、`owner.json`、`checks.json` 与 `result.json`。在源代码根目录执行。`prepare` 只允许新建临时命名空间。后续动作同时核对命名空间名和 UID。若私有镜像需要拉取凭据，在 `prepare` 后、`provision` 前为临时命名空间配置独立只读引用并设置 `LAB_PULL_SECRET`。

当前 `database` 使用历史建库路径并启用 `required`。`checks` 在独立实例验证空库、历史库和治理库，三条路径都包含 027。`persistence` 另行验证委托副本重建后的撤权状态。数据库脚本检查通过不能代替身份提供方的启停和重新验证测试。

```powershell
dotnet publish src/GenericMcp.Delegation.Host -c Release -p:McpProfile=Platform -p:UseAppHost=false -o artifacts/m1/adapter
if ($LASTEXITCODE) { throw 'publish failed' }
python tests/k3s/m1.py prepare
if ($LASTEXITCODE) { throw 'prepare failed' }
$ns = (Get-Content -Raw artifacts/m1/owner.json | ConvertFrom-Json).name
foreach ($action in @('provision','database','deploy','fixtures','checks','verify','persistence')) {
    python tests/k3s/m1.py $action $ns
    if ($LASTEXITCODE) { throw "M1 $action failed" }
}
```

检查 [M1 编排](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/k3s/m1.py)、[客户端](../tests/k3s/m1-client.mjs)和[结果契约](../tests/k3s/m1-contract.mjs)。必须检查进程退出码、命名空间、本次程序集摘要、`checks.json` 的三条路径、`recovery=enforced` 和 `restart=preserved`。`pending`、结果缺项、503、自然过期、遗留文件都不能用于证明撤权。实验结束后核对目标并执行 `python tests/k3s/m1.py destroy $ns`。不要将用户令牌、数据库密码、管理事件正文或测试账号写入验收记录。

## 5. 放行边界

- 为避免保存敏感的事件正文，此版对每次用户级更新都保守失效，包括普通资料修改。服务账号权限、事件明细开关或事件源异常时停止放行。后台连续 60 秒没有成功同步会导致就绪检查失败，监控计数器 `mcp.delegation.reconciliation.failures`。
- 管理事件查询覆盖 Keycloak 已记录的用户更新和删除。外部身份源直接改库、事件在任何副本观察前就丢失、上游停用后又恢复且未留下记录，无法只靠当前内省和轮询识别。已观测历史缺失时需先恢复可信记录，不能手工降低水位。正式放行前应验证事件保留、完整性告警和可靠投递，确保管理入口先执行本地阻断。
- 未对上游全部授权进行远端注销。平台事务保证的是已提交撤权后的本地授权边界。真实桌面客户端、PAT 自助授权、轮换恢复、全量 36 行夹具和长期故障演练仍按后续里程碑验收。
