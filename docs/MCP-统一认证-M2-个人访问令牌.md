# MCP 统一认证 M2 · 个人访问令牌

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

> **使用范围**　M2 的内网管理 API 面向受控客户端。开发 k3s 的浏览器门户及 WorkBuddy 操作见[登录与接入指南](access.md)。下文的实测数据来自隔离副本。

> [专项技术方案](MCP-统一认证与开发者接入体验改造技术方案.md) · [M1 身份状态与撤权](MCP-统一认证-M1-身份状态与撤权.md) · 实施基线 `42606fb`

## 1. 适用范围

M2 为固定 Bearer 客户端增加个人访问令牌（PAT）。同一个 `/mcp` 入口可以同时接收桌面 OAuth 和 PAT。用户撤销单枚 PAT 不会退出桌面登录。一个环境内，同一身份绑定、同一资源的多枚 PAT 共用一份独立的长期授权，两端短令牌由委托服务按需续期。

**本节记录 M2 隔离验证。** 两个应用开关和数据库开关默认关闭。后续在开发 k3s 启用 PAT，管理 API 仍不直接向外开放。浏览器自助接入见 [M3 开发者门户](MCP-统一认证-M3-开发者门户.md)。

| 使用场景 | 凭据及边界 |
| --- | --- |
| 现有桌面用户 | 使用原 OAuth 访问令牌，继续走原绑定和授权流程 |
| 已授权的只读 MCP 客户端 | `Authorization: Bearer <PAT>` 只能发往同一环境的 `/mcp`，令牌不能用于绑定、管理或签发 |
| 受信任的管理客户端 | 通过受控内网 HTTPS 传桌面 OAuth Bearer。拒绝浏览器 Origin、Cookie 和 MCP 会话头，写请求使用 JSON |
| 业务 MCP、网关和 Generic | 只接收原协议中的短期令牌或一次性委托票据。PAT 原文不会被转发 |

PAT 的 `ttlDays` 默认为 7，可选 1～30 的整数，截止时间不超过所属长期授权。每份授权最多 5 枚未过期 PAT。每枚 PAT 最多 16 个传输映射，每个映射到创建后 8 小时或 PAT 到期时失效，取较早者。映射和短会话分别计时。每枚 PAT 最多关联一个短会话，和桌面、门户会话共享每绑定 16 个活动会话的额度。新增工具不会自动加入旧 PAT，CSV 必须明确勾选。

## 2. 申请与管理

[管理处理器](../src/GenericMcp.Delegation.Host/PersonalManagement.cs)的 `/console/api/*` 只接受 `WEB_CLIENT` 的 OAuth 用户，M4 额外登记的客户端无管理权限。查询令牌和撤销需要有效的管理身份、活动绑定和未被阻断的主体，无需原 Supabase 短会话仍有效。能力预览、授权开始与完成、签发和轮换还要求 `PAT_ISSUANCE_ENABLED=true`、原登录时间在 5 分钟内且本次绑定会话有效。刷新访问令牌不会重置登录时间。请勿在查询串或日志中携带凭据。

| 请求 | 行为 |
| --- | --- |
| `POST /console/api/authorization/start` | 发送 `{}`。服务端生成一次性状态与 PKCE S256，返回固定 realm 下的登录地址。挑战按桌面会话密封，3 分钟有效，新发起会替代前一挑战 |
| `POST /console/api/authorization/complete` | 受控客户端验证回调地址、issuer 与 state，提交 `state`、`code`、`email`、`password`。服务端一次性消费挑战，向 Keycloak 换取离线授权，独立登录 GoTrue。验证同一主体、账号、租户以及独立会话后返回 201。禁止提交自行提供的刷新令牌 |
| `GET /console/api/capabilities` | 获取实时 `releaseDigest`、工具、可选资源及依赖映射 `dependencies`。提交时重新核对，能力预览不能单独作为授权证明 |
| `POST /console/api/tokens` | 传入下方请求体和新的 `Idempotency-Key`。首次成功返回 201、`id`、`version` 和一次性 `token`。通过前置检查的幂等重放返回 200、原编号和 `replay: true` |
| `GET /console/api/tokens` | 返回本人未过期 PAT（包括授权已中断的记录） 的名称、编号、权限、版本、绝对截止时间、最近使用时间和中断状态，无密文和校验值 |
| `POST /console/api/tokens/{id}/rotate` | 请求体 `{"version":1}`，传新幂等键。事务内替换，版本加一，继承原范围和剩余期限。旧版本、旧票据和旧句柄失效，旧版本竞争者返回 409 |
| `DELETE /console/api/tokens/{id}` | 幂等撤销单枚，返回 204。对不存在或非本人标识也统一返回 204，不泄露归属 |
| `DELETE /console/api/authorization` | 移除本人该资源下的长期授权及所有相关 PAT、会话和映射。保留桌面会话和脱敏历史。此操作不代替在上游管理台撤销其他客户端授权 |

```json
{
  "name": "核对专用",
  "ttlDays": 7,
  "releaseDigest": "<本次能力预览的摘要>",
  "tools": [
    { "name": "order__check_order", "resources": ["public.orders"] }
  ]
}
```

令牌值采用 `mcp_pat_v1_<32位小写十六进制公开编号>.<64位小写十六进制秘密>`。客户端拿到明文后立即存入系统安全存储。如果响应丢失，用原幂等键核对编号，再撤销或轮换，不能重新读取明文。不同操作使用不同幂等键。

名称去除首尾空白后为 1～64 个字符，不含控制字符。`tools` 需有 1～128 个不重复的工具，每个工具选择非空、不重复且获准的资源子集。创建与轮换的幂等键为非零、带连字符的 UUID，按主体和请求编号去重。不同操作即使针对不同令牌也不能复用同一键。轮换产生**新编号**，旧编号及其映射失效。

## 3. 运行时与撤销边界

- [校验密钥](../src/GenericMcp.Delegation.Host/PersonalKeys.cs)独立于密封密钥。校验值用 HMAC-SHA-256 绑定版本、环境、资源和完整令牌，固定时间比较。未知编号也执行校验。过期、被替换或撤销返回 401。保留前缀错误、关闭或校验失败都不会降级到 OAuth。
- [运行时](../src/GenericMcp.Delegation.Host/PersonalRuntime.cs)在访问时校验绑定、策略摘要、授权、PAT、上游用户和租户。Keycloak 剩余 35 秒、GoTrue 剩余 20 秒时触发各自的按需续期。密封上下文绑定授权、主体、租户、资源、提供方及代次。仅在请求到来时刷新，空闲超过提供方期限仍需重新授权。参见 [Keycloak 离线访问](https://www.keycloak.org/docs/latest/server_admin/index.html)和 [Supabase 刷新令牌轮换](https://supabase.com/docs/guides/auth/sessions)。
- [025 数据库迁移](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/025_personal_tokens.sql)使用 PostgreSQL 主体事务锁、每个提供方独立的代次与刷新租约。同一份授权同时最多有一个刷新持有者，两端都接近过期时先刷新 Keycloak，再重新读取并判断 GoTrue。取得租约后在事务外调用提供方，凭原租约及代次提交。任一端轮换都会清理旧短会话和未用票据，保留同一 PAT 的传输映射。响应丢失时标记中断。持有者退出后，下次读取发现租约超过 30 秒同样中断。不得重放旧刷新令牌。仅使用 M2 内网接口时可撤销整份授权后重新建立并补发。已启用 [M3 门户](MCP-统一认证-M3-开发者门户.md)时，先核对原授权能否重新授权。撤销整份授权会永久删除其下的全部 PAT。

- [027 在途读取协调](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/027_delegation_reservations.sql)让同一长期授权下的所有 PAT 共用刷新边界。`POST /mcp` 在 `pat_open` 时登记会话与凭据代次，任一关联会话尚有有效记录时，两端 `pat_claim` 都要等待重试。正常结束通过 `finish` 释放，异常退出最多阻塞刷新 25 秒。它与 30 秒的刷新租约用途不同，不授予读取权限，也不延迟撤权。
- [权限计算](../src/GenericMcp.Delegation.Host/ReleasePolicy.cs)按受控发布、当前企业身份、Generic 实时能力、长期授权和 PAT 快照取交集，Generic 最终仍使用真实用户受 RLS 约束的身份。策略摘要变化时拒绝原令牌。只允许核对时，`generic__get_orders` 仅能出现在绑定参数、业务工具、工作负载和受众的内部票据中。直接调用仍返回 403。只允许元数据时，`CanRead` 为假，仍可查看获批结构。
- [传输入口](../src/GenericMcp.Delegation.Host/DelegationEndpoint.cs)为 PAT 生成随机 `mcp_s1_` 句柄。数据库只存句柄摘要和绑定到该 PAT 的密封上游会话。两个副本可互换。无有效映射、换 PAT 或混用 OAuth 返回 404，按 [Streamable HTTP 会话规则](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports)重新握手。DELETE 仅结束该客户端映射。PAT 初始化不带 `Mcp-Session-Id`，后续请求携带唯一句柄。传入 `Last-Event-ID` 或重复会话头返回 400。长响应按 M1 周期复核，断开后重新握手，不自动重放调用。
- 管理端撤销在本地数据库事务提交后阻止新的授权、兑换和刷新写回。已交给后端的请求可能完成。Keycloak 外部操作仍依赖 M1 的事件完整性。避免仅依靠禁用再启用上游账号执行永久撤权。

**失败分流**　过期、撤销或已标记中断的授权在下次令牌查找时返回 401。首次发现租户变化、过期租约、策略摘要不符或数据库关闭 PAT 时可能返回 403。配额不足返回 429，持续争用超过等待上限返回 503。策略摘要变化后，轮换或保留原编号的重新授权都不能更新旧策略。核对发布后撤销旧委托，在新策略下重新授权并签发。

## 4. 部署、紧急停止和回退

1. 按 [M1](MCP-统一认证-M1-身份状态与撤权.md) 完成事件读取和主体保护。025 是 PAT 功能的历史增量。部署当前版本时，已有 024 的库还须按顺序补齐 [025](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/025_personal_tokens.sql)、[026](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/026_portal_sessions.sql)、[027](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/027_delegation_reservations.sql)，每项只执行一次。空库用[平台安装脚本](migrations/platform/install.sql)。先完成迁移并排空旧签发实例和在途请求，再让新版接流。
2. 在 Keycloak 为受托机密客户端配置固定 HTTPS 回调、标准授权码流程、PKCE S256、所需受众、`offline_access` 及获批的只读 scope。保留 `mcp_auth_time` 映射，启用刷新轮换，禁止复用旧刷新凭据。确认 GoTrue 允许独立会话并启用轮换。离线会话绝对时限、空闲时限和个人令牌期限分开核对。上游配置需由本环境所有者批准。
3. 先完成数据库 `guard_policy.required=true` 的切换，再在各副本配置相同的清单、密钥和参数。任一 PAT 开关或门户开启都会执行 `pat_keys` 检查，要求数据库强制保护已开启，且全部未过期令牌的校验密钥可用。委托 `GET /healthz` 返回 204 不代表数据库已允许 PAT 使用。
4. 已启用强制保护后，由 DBA 在目标库首次执行 `UPDATE mcp_identity.guard_policy SET pat_enabled=true WHERE singleton AND required;` 并核对更新一行。通过受控客户端验证签发、真实读取、越权拒绝和撤销，再开放试点。不要向网关、Generic 或业务服务分发校验密钥。
5. 暂停新增时关闭 `PAT_ISSUANCE_ENABLED`，同时停止轮换、授权及管理端能力预览。紧急停止时先提交 `UPDATE mcp_identity.guard_policy SET pat_enabled=false WHERE singleton;` 阻断 PAT 请求，再关闭接收与签发。数据库开关可逆，保留可用的受控管理入口以便查看和撤销。应用三个开关全部关闭后，`/console/api/*` 不再分派。泄露时应在恢复前永久撤销受影响的凭据。
6. 回退保留数据库迁移、强制保护、密钥和撤销历史，仅回到支持 M1 的 OAuth 服务。不要通过重放旧数据库快照或开放旧版入口绕过撤权。每个环境使用独立身份库、环境标识和密钥。

| 参数 | 说明 |
| --- | --- |
| `CATALOG_MODE=enforce`、`IDENTITY_GUARD=true`、`RENEW_SESSIONS=true`、`ENABLE_MRTR=false` | 必须使用审批后的只读清单和强制身份校验 |
| `PAT_ENVIRONMENT` | 固定环境标识。已启用版本治理时必须匹配 `CATALOG_ENVIRONMENT` |
| `PAT_ISSUANCE_ENABLED`、`PAT_ACCEPT_ENABLED` | 独立的签发和接入开关，默认均为 `false` |
| `DELEGATED_CLIENT`、`DELEGATED_SECRET` | 专用机密客户端及其独立密钥，和桌面、换票、事件查询账户分开 |
| `DELEGATED_REDIRECT` | 签发或门户开启时要求固定 HTTPS 回调，不能从请求体指定 |
| `PAT_HMAC_KEY`、`PAT_PREVIOUS_HMAC_KEY` | 独立随机 256 位密钥，以 64 个小写十六进制字符注入。轮换时先保证各副本都能够验证新旧版本，再签发新版本。验证旧令牌不会自动改写校验值。待旧令牌轮换、撤销或过期且就绪检查通过后再退役旧密钥 |
| `SEAL_KEY`、`PREVIOUS_SEAL_KEY` | 沿用已有密封密钥环。健康检查包含活动登录、长期授权、PKCE 挑战及传输句柄所需密钥 |

## 5. 复跑

[集群编排](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/k3s/m2.py)复用 [M0 准备步骤](MCP-统一认证-M0-隔离验证.md)的独立 `KUBECONFIG`、获批归档 `M0_RELEASE` 及十项镜像摘要清单。将镜像清单放入 Git 忽略的 `artifacts/m2/images.json`。仅允许新建 `mcp-verify-m2-` 前缀的命名空间，并校验 `owner.json` 中的 UID。所有真实写入、用户和订单均在临时副本内。不得对共享域或业务数据库运行验证脚本。

```powershell
dotnet publish src/GenericMcp.Delegation.Host -c Release -p:McpProfile=Platform -p:UseAppHost=false -o artifacts/m2/adapter
if ($LASTEXITCODE) { throw 'publish failed' }
python tests/k3s/m2.py prepare
if ($LASTEXITCODE) { throw 'prepare failed' }
$ns = (Get-Content -Raw artifacts/m2/owner.json | ConvertFrom-Json).name
# 若使用私有仓库，先在新命名空间配置只读拉取 Secret，再设置 LAB_PULL_SECRET
foreach ($action in @('provision','database','deploy','fixtures','checks','verify')) {
    python tests/k3s/m2.py $action $ns
    if ($LASTEXITCODE) { throw "M2 $action failed" }
}
```

检查 `artifacts/m2/checks.json` 和 `artifacts/m2/result.json` 的命名空间、镜像与程序集摘要、步骤、指标及 `recovery=verified`。失败和 `pending` 均不得作为通过证据。复跑前按审计时间等待新的限流窗口。完成后检查临时环境名并执行 `python tests/k3s/m2.py destroy $ns`。

[测试客户端](../tests/k3s/m2-client.mjs)使用合成账号，不在日志中打印口令、令牌、地址参数和业务数据。通过不同 Pod IP 交替请求，TLS 仍校验 `delegation` 主机名和实验 CA。[验收契约](../tests/k3s/m2-contract.mjs)拒绝缺项、异常状态码和多余字段。[数据库测试](../tests/DatabaseChecks/personal-tokens.sql)使用真实 PostgreSQL 事务校验租约竞争、旧代次、丢失响应、权限分离和清理。

## 6. 验收记录

2026-12-25 在现有 k3s 集群的临时命名空间 `mcp-verify-m2-e964886e` 执行。身份域、用户、证书、数据库、账号口令和密封密钥均为隔离测试专用。仓库拉取引用仅供临时 Pod 获取锁定镜像。运行 Keycloak 26.8.1、GoTrue、PostgREST、PostgreSQL 17.6、Gateway、Generic、Order 和两个委托副本。委托程序通过初始化容器校验归档及 .NET 10 Platform 程序集后加载到临时卷，SHA-256 为 `f34e8b34beca1b9912aeb8aac2e28b3ca421403b864d8dd0eda6eeaa95a213a7`。其他镜像沿用 M0 摘要清单。验证的是工作区构建，未制作正式发布镜像。

| 场景 | 结果 |
| --- | --- |
| 建立授权 | 授权码 + PKCE S256 成功，回调重放为 403。GoTrue 增加两个不同会话，保留桌面登录。数据库两份密文独立 |
| 签发与所有权 | 5 枚有效 PAT，第 6 枚返回 409。重复签发仅返回编号，列表没有令牌明文。其他 OAuth 用户无法查看、轮换或实际撤销本人 PAT。PAT 直接访问管理接口为 401 |
| 权限最小化 | 全部 8 项、元数据 3 项、仅计数、仅业务核对、禁止导出 7 项分别核对目录与实际调用。越界资源、未获授权的 CSV 和直接读取均为 403。仅核对时嵌套读取成功，不能直接按主键取数 |
| 数据 | 在独立库复用 [WorkBuddy 生成序列](../tests/k3s/seed-workbuddy.sql)，临时改用合成用户与租户。36 行，金额 35,072.17，导出表头 6 列，按主键逐笔比较金额及状态。金额不符返回 `mismatch`。还原小样本后同租户他人、其他租户和空租户行不可见 |
| 跨副本 | 显式使 3 个短会话过期，原客户端句柄仍可读取。交替请求两个副本。更换两个委托 Pod 后核对 UID 均已改变，3 个原传输映射仍在。交叉使用其他 PAT 或桌面句柄均为 404。DELETE 后旧句柄为 404，可重新握手 |
| 真实续期 | 完成双端授权后等待至少 90 秒，覆盖 75 秒 Keycloak 和 80 秒 GoTrue 访问期。两个副本同时读取，计数均为 1，原 PAT 和外部句柄未变。两种提供方各从第 0 代变为第 1 代，各一次成功提交，无残留租约 |
| 轮换及撤销 | 轮换后旧 PAT 为 401，权限保持，重复请求不再次返回明文。原版本再轮换为 409。单枚撤销重复返回 204，使用被撤销令牌为 401。整份撤销后其余令牌也为 401，授权、租约、短会话及映射全部清理，桌面会话保留 |
| 紧急开关及审计 | 数据库关闭 PAT 后读取为 403，桌面 OAuth 仍正常，恢复开关后未撤销凭据可用。按本次 6 个独立追踪号核对 18 条结果审计 |
| 迁移及故障 | 三个独立 PostgreSQL 实例验证空库、在用旧库和已有治理发布的数据库。治理场景拒绝未携带版本和错误代次的 PAT 票据。丢失响应与迟到写回在数据库状态机中模拟，未人为中断真实上游网络 |

本地 493 项通过，分别为 Generic 265、委托 96、Order 30、Inventory 6、目录与交付 68、Node 验收 21、Python 治理 7。八工具契约无差异，`shadow`、`enforce` 渲染检查及两套业务接入、退出演练通过。数据库检查项目编译通过。真实数据库验证通过 k3s 中的独立实例执行。

首次验收发现 JSONB 权限包含判断的运算符优先级错误，已修正并加入数据库回归。元数据专用令牌的 `CanRead` 应为假，全权限令牌应为真。两类断言均保留，并修正按资源返回同表可用权限的处理。失败轮次不算通过。

**后续验证范围** 包括正式镜像与门户端到端、实际 WorkBuddy 试点、真实上游断连与再次授权、生产事件完整性和密钥退役演练。当前不承诺 7 天连续在线。未使用 Docker，未做性能或长稳压测。
