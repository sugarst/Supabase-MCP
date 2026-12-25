# MCP 统一认证 M0 · Keycloak 离线授权与 Supabase 独立会话验证

> 2026-12-25 · [专项技术方案](MCP-统一认证与开发者接入体验改造技术方案.md) · [代码基线 86c9990](https://github.com/sugarst/Supabase-MCP/tree/86c9990adda7aa34d1f6e497c71ebb8557fce78d)

## 1. 验证结论

**M0 有条件通过，可以进入 M1。** 两端用户身份可以独立续期。短令牌真实过期后，同一个测试进程用 Keycloak 离线刷新凭据取得新的短期用户令牌，.NET 10 委托在下次请求时自行刷新 Supabase 登录。客户端保留 MCP 会话，仍能查询本人订单和核对金额、状态。正常续期过程中无需重新输入密码或重建绑定。

**PAT 放行仍有一项阻塞。** 在只操作 Keycloak 的对照组中，账号停用再启用后，未过期的旧令牌可以恢复读取。平台侧暂停绑定、清理旧会话并要求重新验证的实验有效。第 4 节列出对照结果与 M1 前置条件。

**当前产品仍使用原 OAuth 入口。** M0 用隔离的机密客户端模拟将来的内部受托用户。仅临时副本把 `WEB_CLIENT` 配为 `mcp-pat-agent`，现有 [Identity.Inspect](../src/GenericMcp.Delegation.Host/Identity.cs) 一次只认一种客户端。本次桌面登录单独在两个身份提供方验证，同一入口同时接受 PAT 和 OAuth、正式门户同意页、长期密封存储和故障恢复尚待后续实施。不要在现有公开部署中替换 `desktop` 或将内部用户令牌交给 WorkBuddy。

## 2. 环境和信任边界

- 在现有 k3s 集群确认原验证环境 `mcp-verify-17f16180976` 的 Keycloak 发现端点、GoTrue 健康端点均返回 200。为了不对已有验证用户执行注销、禁用或换租户，在同一集群建立限额和网络隔离的 `mcp-verify-m0-14fd60f6` 临时副本。所有可写测试仅在该副本执行。
- 复用同一版本的 Keycloak 26.8.1、GoTrue、PostgREST 和 PostgreSQL 镜像。独立生成 CA、密钥、合成域 `mcp`、两个用户和专用测试库。GoTrue 允许独立会话并启用刷新轮换。没有改动 `infra` 的 `mcp-pilot`、`supabase` 的项目设置或 `supabase-mcp` 的服务和公开路由。
- 四个 MCP 工作负载取自已有主线平台镜像，委托 2 副本，其余各 1 副本。以 `enforce` 运行固定八项只读目录，安装至 023，未激活版本化目录。实验入口只接受同命名空间测试客户端。数据库角色、工作负载证书、按调用换票、Generic 能力检查、PostgREST 和 PostgreSQL RLS 均实际执行。
- 本实验仅为合成的受托客户端配置 `offline_access`。采用授权码 + PKCE S256 和机密客户端认证，登录表单由测试进程驱动，禁止密码模式换取 Keycloak 令牌。启用刷新令牌轮换，关闭旧刷新令牌重复使用，离线空闲上限 900 秒、绝对上限 1800 秒。测试采用短周期以观察真实到期，不据此推断 7 天或 30 天连续可用。

| 制品 | 本次使用的 SHA-256 前 12 位 |
| --- | --- |
| Keycloak / GoTrue / PostgREST / PostgreSQL | `13a477b1b27c` / `b782026e322b` / `c847127074bd` / `5a4314708484` |
| Delegation / Generic / Order / Gateway | `1f850ca98322` / `fdb7e9487c15` / `fe7c953d4949` / `102760de34c6` |
| 平台交付归档清单 / 固定目录委托策略 | `091a3707ade6` / `f15a9ccf6241` |

验证前核对运行中所有容器的镜像摘要、就绪状态及委托副本数。合成域使用独立控制客户端和域内用户管理权限，只在测试 API Pod 内按精确用户名修改合成用户的启用状态。该测试配置不用于业务域。

## 3. 续期、权限与数据隔离

| 检查 | 验证方式和观测 |
| --- | --- |
| 双客户端身份 | 桌面和专属客户端独立登录，`iss/sub` 一致，`sid` 不同。专属客户端持有 `Offline` 类型的刷新凭据。受托短令牌包含目标资源与 `exchange` 受众，不含业务受众 |
| 双数据会话 | 同一数据账号新增两个不同的 GoTrue 会话，数据库在续期前后均核对相对本轮基线的增量。独立登录在委托登录后仍可读取自己的用户资料和续期 |
| 真实到期 | Keycloak 访问令牌 75 秒，GoTrue 访问令牌 80 秒。先等待两端过期，确认原访问令牌被拒绝，再分别续期。未修改系统时钟、令牌内容或数据库过期时间 |
| 自动续期 | 桌面 Keycloak 刷新后单独退出，离线会话仍可续期，主体和受托登录保持一致，刷新令牌发生轮换。委托密封凭据的数据库代次由 0 变为 1。原 MCP 会话继续读取和业务核对 |
| 业务换票 | 续期前后都验证业务换票。同一主体，`azp=exchange`，唯一受众 `order-mcp`，仅使用核对所需 scope，令牌寿命不超过请求方剩余时间和 60 秒 |
| 最小权限 | 获准用户有八项工具，未申请 `order.check` 的用户只有七项。后者用已知工具名直接调用核对返回 403 |
| RLS | 两位用户同租户各有一条可见订单。额外插入同一所有者另一租户和空租户两条记录。列表、计数、单条与 CSV 均只见本人当前租户的一条。访问其他三条时单条返回 `null`，业务核对返回 `not_found_or_not_visible` |
| 审计 | 续期前后共八次核对，各自使用不同的 `traceId`，每次精确匹配能力检查、Generic 单条读取、Order 核对，三个 `callId` 各异，共 24 条结果事件 |

## 4. 撤权实验与放行决策

**有条件通过可行性验证。禁止仅依赖 Keycloak 的账号启停作为永久撤权。** 实验先跑只改变上游账号状态的对照组，再采用平台撤权和绑定暂停。两个阶段都检查旧令牌还未自然过期。

| 事件 | 预期 | 本轮实测 |
| --- | --- | --- |
| 平台主体撤权 | 身份提供方仍认可该令牌，MCP 拒绝新的读取 | 写入 `read_revocations` 后首次请求 403，解除本次临时阻断后恢复。探测 10 毫秒 |
| 撤销 Keycloak 离线授权 | 旧访问令牌不能调用，原离线刷新令牌不能续期 | 调用 `revoke` 后首次 MCP 403、刷新 400 `invalid_grant`，内省失效。探测 10 毫秒 |
| 停用 Keycloak 用户 | 已有调用与离线续期均失败 | 首次 MCP 403、刷新 400 `invalid_grant`。探测 14 毫秒 |
| **仅在 Keycloak 重新启用该账号** | 原授权不应静默恢复 | **存在缺口。** 原短令牌再次内省有效，MCP 200，且能读回本人当前租户的订单。没有跨用户或跨租户读取 |
| 平台阻断并暂停绑定 | 解除临时阻断、重新绑定后，旧会话都不能复活 | 通过现有 `suspend` 操作清除旧会话。阻断中、解除后、本人重新验证后，原请求均为 403。新登录读取成功 |
| 单独退出交互式 GoTrue 会话 | 该会话失效，委托会话继续工作 | `/user` 403，原刷新请求 400，委托计数成功 |
| 从另一个 GoTrue 会话撤销其余会话 | 旧委托被拒绝，发起撤销的会话可续用 | `logout?scope=others` 后首次 MCP 403，Keycloak 仍有效，独立会话可以刷新。探测 7 毫秒 |
| 租户切换 | 旧 actor 失效 | 同一用户的可信租户改为另一租户后，旧请求 403。数据库核对绑定已暂停且原会话清空 |

本轮为功能检查，以上时间是控制操作成功返回后，测试进程发出首个探测到获得结果的耗时。Keycloak 两组还包含一次刷新拒绝检查。本次最终复跑中四组探测最长为 14 毫秒。此前一次同矩阵复验中最长为 20 毫秒。脚本要求首次调用拒绝、每组探测在 5 秒内完成，任何超时、429 或 5xx 都不能算撤权成功。5 秒是本次实验门限，未测量管理事件传递时间、集群故障时延或最坏撤权窗口。

**M1 必须将永久撤权与临时暂停分开处理。** 建议管理入口先在本地事务中阻断主体、作废长期授权版本、停用关联 PAT、会话和未用票据，再执行或确认外部撤销。对于直接在 Keycloak 发生的账号变化，要有受信任的事件同步和状态核对。重新启用只允许重新授权，不应恢复旧凭据。M0 用实验编排调用现有数据库函数验证了防护效果。自动同步、长期授权版本与 PAT 失效逻辑都未上线。上线前还需覆盖停用与启用发生在两次访问之间、事件丢失、乱序和多副本竞态。

本地回归覆盖 Generic 265 项、.NET 委托 68 项、Order 30 项、Inventory 6 项、Node 17 项、Python 工程治理 7 项，合计 393 项通过。实际集群验证单独列示，不计入上述数量。

## 5. 如何复现

### 5.1 本地离线检查

[CI](../.github/workflows/ci.yml) 对两个 Python 脚本做语法检查，并执行 [M0 结果契约反例测试](../tests/k3s/m0-contract.test.mjs)。反例包括遗漏字段、意外携带凭据、把令牌自然过期当作撤权、把 503 当作权限拒绝和超出观测时限。离线测试不能替代真实提供方验证。

```powershell
python -m py_compile tests/k3s/lab.py tests/k3s/m0.py
node --check tests/k3s/m0-client.mjs
node --test tests/k3s/m0-contract.test.mjs
```

### 5.2 现有 k3s 集群上的一次性副本

使用 Python 3.12、PyYAML、cryptography、Node 24 和含 Kustomize 的 kubectl。在仓库根目录运行，禁止使用 Python 优化模式。测试使用集群资源和镜像仓库，不使用本地 Docker。不要对共享 Supabase 数据库、已有 realm 或正式委托服务直接执行测试步骤。

1. 指定单个 `KUBECONFIG`，核对当前集群。有命名空间创建权限，集群支持 NetworkPolicy。配额为 19 个 Pod、CPU 请求 950m、内存请求 3300 MiB、内存限制合计 5800 MiB。测试用临时存储，Pod 丢失后应重新建实验。
2. 在 Git 忽略的 `artifacts/m0/images.json` 提供获批的十个完整镜像引用，每项含 `@sha256:` 和 64 位小写摘要。键为 `db`、`auth`、`kc`、`adapter`（Node 测试客户端）、`edge`、`postgrest`、`router`、`generic`、`order` 和 `delegation`。不把仓库账号写进该文件。
3. `M0_RELEASE` 指向[平台交付流程](Generic-MCP-交付与治理.md)保存的八工具 `phase2-readonly-v1-r1` 归档。脚本校验清单、逐文件内容、应用镜像和独立策略摘要。本次基准清单 SHA-256 为 `091a3707ade6f1c421b12af458d2fccdeeb9229370162788eac0e239b59f5c2f`。新版本应单独评审，并更新基线和测试，禁止临时跳过校验。
4. 先运行 `prepare`。如需私有镜像拉取权限，在新命名空间配专用只读拉取 Secret，将 `LAB_PULL_SECRET` 设为其名称，再运行 `provision`。输出里的实验名和 `artifacts/m0/owner.json` 中的 UID 用于防止误操作其他环境。

```powershell
$env:KUBECONFIG = $kubeconfig
$env:M0_RELEASE = $approvedBundle
kubectl config current-context
python tests/k3s/m0.py prepare
if ($LASTEXITCODE -ne 0) { throw 'M0 prepare failed' }
$ns = (Get-Content -Raw artifacts/m0/owner.json | ConvertFrom-Json).name
# 如需要，先在 $ns 配置专用拉取引用，再继续
foreach ($action in @('provision', 'database', 'deploy', 'fixtures', 'verify')) {
    python tests/k3s/m0.py $action $ns
    if ($LASTEXITCODE -ne 0) { throw "M0 $action failed" }
}
```

[实验编排](../tests/k3s/m0.py)调用[隔离实验公共方法](../tests/k3s/lab.py)。[客户端](../tests/k3s/m0-client.mjs)在集群内部运行，和编排器按阶段同步，只有合成环境的管理控制端能切换测试用户状态。客户端通过标准输入获取本轮所需参数，拒绝记录令牌、授权码和业务响应。`verify` 等待真实到期。重复执行前，测试编排会等到上一轮审计事件已过去 62 秒。曾在连续复跑时触发 Generic 能力检查限流，该次失败未计入通过记录。保持原配额，禁止将限流当作撤权或静默重试。观察所有阶段的通过标识、进程退出码和 `artifacts/m0/result.json`，勿将历史文件作为本轮凭证。结果中的 `platform-revocation-required` 表示还必须实施平台侧撤权。

结束时即使验证失败也要核对命名空间，移除本轮专用副本。清理脚本会核对名称、前缀与 UID，保留本地脱敏结果。禁止把旧隔离环境或业务命名空间作为参数。

```powershell
python tests/k3s/m0.py destroy $ns
kubectl get namespace $ns --ignore-not-found
```

## 6. 进入 M1 前应保留的限制

- 委托服务要把公开 OAuth 校验与受托短令牌校验分开。禁止扩宽公开客户端白名单来接受内部令牌。Keycloak 离线授权和 Supabase 独立授权必须分别持有、分别轮换。用户退出门户、撤销个人委托和平台停用账号应有不同效果。
- 本次离线凭据由探针在内存中保管并自动刷新，.NET 执行现有 Supabase 续期。跨进程刷新租约、响应丢失、长期凭据密封、停用后恢复、绑定版本变更、PAT 签发和服务端会话绑定留给 M1～M3。不得把重试旧刷新令牌用作通用恢复策略。
- 正式试点前需复查实际身份域的离线授权、客户端同意、单会话、刷新轮换及撤权时限。相同镜像不能证明所有实例配置完全相同。对本地撤销用数据库版本即时阻断，对外部变化在目标环境另行测量。未经审批不要开启长期模式。
- 关于登出和令牌寿命的边界，参见 [Keycloak 离线授权](https://www.keycloak.org/docs/latest/server_admin/index.html#_offline-access)、[标准换票](https://www.keycloak.org/securing-apps/token-exchange)、[Supabase 会话管理](https://supabase.com/docs/guides/auth/sessions)及[退出登录说明](https://supabase.com/docs/guides/auth/signout)。本实验观察的是经过实时内省和用户核验的 MCP 路径，不能据此假设单纯离线校验 JWT 的服务也会同步拒绝请求。
