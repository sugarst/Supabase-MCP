# MCP 统一认证 M3 · 开发者门户与试点

> [统一认证方案](MCP-统一认证与开发者接入体验改造技术方案.md) · [身份保护](MCP-统一认证-M1-身份状态与撤权.md) · [PAT 与续期](MCP-统一认证-M2-个人访问令牌.md)

## 试点范围

门户默认关闭。试点使用独立的 Keycloak 域、Supabase Auth、PostgreSQL 与合成订单。现有公开站点仍按[登录与接入指南](access.md)使用 OAuth。本文不代表已向公开环境开放个人令牌。

### 从登录到 WorkBuddy

1. 在已获批的环境打开同源 `/console/`，选择「使用 Keycloak 登录」，输入业务账号。返回后核对环境和身份短标识。回调由服务端接收，无需在本机监听回调端口。
2. 用自己的 Supabase 邮箱和密码验证数据身份，核对脱敏账号及租户。门户每次新登录都会建立独立的短会话。若租户发生变化，确认重新绑定会使旧会话和相关授权失效。
3. 首次使用时阅读后台访问说明，前往 Keycloak 完成单独的离线授权。返回后在 90 秒内再次验证同一 Supabase 账号。这次验证为后台续期创建独立会话。密码仅在当次请求中处理。两次验证不得借用桌面客户端的刷新令牌。
4. 在「创建令牌」填写用途、选择 1～30 天（默认 7 天），逐项勾选工具和资源。密钥有效期受长期委托截止时间限制，每份委托最多保留 5 枚有效 PAT。仅勾选订单核对时，内部读取依赖不会开放直接查询。允许导出数据的工具会单独标记。
5. 选择「创建 PAT」。仅在这次响应中展示完整值。可先点「测试连接」，使用新 PAT 执行握手、初始化通知和工具目录查询，随后关闭测试会话。门户逐项比较工具名。当某个上游受限流或权限变化影响，HTTP 200 仍可能只返回部分工具，页面会提示目录不一致。页面只显示结果、工具数量和时间，不读取业务行。复制后保存到客户端凭据栏，关闭弹窗会清空明文。
6. 在 WorkBuddy 选择 **Streamable HTTP**，复制门户上的 `/mcp` 地址。Bearer 栏只填 PAT 原文。仅手工配置请求头时才写 `Authorization: Bearer <PAT>`。不要把 PAT 放进 URL、文档、截图或项目配置。连接后刷新目录，核对工具与授权一致。

### 日常管理

| 操作 | 结果和处理 |
| --- | --- |
| 我的令牌 | 显示用途、短编号、版本、有效期、最近使用及工具资源范围。关闭弹窗后无法找回明文。若签发响应丢失，请刷新列表后轮换或撤销该记录 |
| 轮换 | 新令牌继承原范围和到期时间。旧值立即失效，逐个更新客户端并重新连接 |
| 撤销单枚 | 清除该令牌与其会话，其他令牌不受影响 |
| 授权与活动 | 展示最近 8 条当前主体的脱敏活动、受影响令牌数量和重新授权入口。上游凭据失效时重新验证，保留仍有效的同一绑定令牌，原传输连接需重新握手 |
| 撤销全部个人委托 | 删除本人当前环境和资源下的长期授权、令牌和关联短会话，不会退出独立桌面 OAuth 会话。对上游其他客户端的授权需另行管理 |
| 退出门户 | 服务端删除本次浏览器登录态，清除 Cookie 并结束门户数据会话。已有 PAT 继续有效 |

登录超过 5 分钟后，签发、重新授权和轮换需要重新登录。门户会话最长 10 分钟，并受 Keycloak 访问令牌到期时间限制。上游刷新中断时，先等待 30 秒租约保护窗口结束，再重新发起授权。已撤销、已过期、已被轮换替代或旧绑定上的令牌不能恢复。若重新授权遇到权限收缩，先撤销超出范围的令牌，再按现有权限签发。

401 时检查登录状态或令牌是否已失效，403 时检查授权、试点资格、租户及工具权限。404 可能表示门户未开放，或 MCP 会话已失效，后者需重新握手。409 时先刷新列表检查数量、版本和发布摘要。请勿循环重放签发与轮换请求。

## 服务和部署

[门户资源](../src/GenericMcp.Delegation.Host/Portal/index.html)嵌入委托镜像。[门户处理器](../src/GenericMcp.Delegation.Host/DeveloperPortal.cs)使用同源 Cookie，复用[管理逻辑](../src/GenericMcp.Delegation.Host/PersonalManagement.cs)。通用服务、业务服务和网关不会收到管理会话。所有授权以服务端实时检查为准。

1. 按 [M2 部署](MCP-统一认证-M2-个人访问令牌.md)配置只读发布、身份保护、PAT 双端续期和独立密钥。新库使用[空库安装入口](migrations/platform/install.sql)。已有 025 的库以迁移账户执行一次 `psql -X -v ON_ERROR_STOP=1 -f docs/migrations/026_portal_sessions.sql`。定时调用已有的 `mcp_identity.cleanup()`。运行角色只能执行[受限函数](migrations/026_portal_sessions.sql)，没有门户表直接读写权。
2. 在目标 Keycloak 域登记独立机密客户端 `mcp-console`，仅启用标准授权码和 PKCE S256，禁用密码授权和服务账号。精确登记 `<站点源>/console/login/callback`。配置签名算法 RS256、ID 令牌主体、登录时间、试点声明、`generic.read` 和获批业务 scope。访问令牌受众包含目标 MCP 资源和换票客户端，排除业务受众。令牌内省还要能取得原始登录时间与会话 ID。该客户端无需离线授权。
3. 单独为 `mcp-pat-agent` 配置 `<站点源>/console/agent/callback`、S256 与离线授权。两个客户端必须返回相同主体。使用独立 Secret 管理各客户端密钥。试点资格仅授予获批账号。
4. 在委托服务的两个或更多副本设置相同的参数。先确认健康检查为 204，再开放指定路径。示例域名必须按环境替换。

| 参数 | 值或来源 |
| --- | --- |
| `PORTAL_ENABLED` | 默认关闭，试点设为 `true` |
| `PORTAL_ORIGIN` | 例如 `https://mcp.example.invalid:30443`，固定 HTTPS 源，包含外部端口，无尾斜杠、路径或查询参数 |
| `PORTAL_CLIENT`、`PORTAL_SECRET` | 专用客户端名称和独立的 Secret 引用 |
| `DELEGATED_REDIRECT` | `https://mcp.example.invalid:30443/console/agent/callback`，必须与门户同源 |
| `PAT_ISSUANCE_ENABLED`、`PAT_ACCEPT_ENABLED` | 分别控制创建和数据面，数据库还须启用主体保护与 PAT。门户打开时仍能单独关闭签发 |

### 入口边界

- 站点代理通过校验证书的 HTTPS 转发至委托服务 8081，保留规范的原始 Host 和端口。精确放行 `/console`、`/console/`、`/console/app.js`、`/console/permissions.mjs`、`/console/app.css`、`/console/login`、两个回调，以及下表的 UI 接口。不对外代理 `/console/api/`、内部兑换端口或整个委托站点。
- 关闭访问日志中的查询串、请求头、表单、响应体和调试转储。停用缓存，限制每个来源的登录请求频率及 64 KiB 请求上限。仅回调允许指定查询参数。代理应删除自定义转发头与内部信任头，保留浏览器原始 Origin、Cookie、内容类型、`X-Mcp-Csrf` 和 `Idempotency-Key`。禁止跨域读取。
- 登录使用一次性 state、nonce、固定回调、签名与受众校验。服务端完成换票并以 303 清除地址栏参数。浏览器只持有 `__Host-` 前缀、Secure、HttpOnly、SameSite=Lax 的随机 Cookie。服务端仅保存其摘要与密封的登录凭据。写操作同时核对 Origin 和会话防伪值。回调密封保存并单次消费，跨副本无需粘性会话。
- 数据面 `/mcp` 保持原路由。Cookie 单独访问数据面或内部管理 API 均应被拒绝。门户连接测试采用显式 Bearer，省略 Cookie。不要向管理路径发送 Bearer。

| 同源控制接口 | 用途 |
| --- | --- |
| `GET /console/ui/me` | 身份、环境、绑定、授权状态、活动和当前登录的防伪值 |
| `POST /console/ui/bind` | 验证本人 Supabase 数据账号 |
| `GET /console/ui/capabilities` | 实时工具、资源、依赖与发布摘要 |
| `POST /console/ui/authorization/start`、`POST /console/ui/authorization/complete` | 明确发起授权，完成数据身份确认。重新授权绑定发起时的原授权编号 |
| `GET /console/ui/tokens`、`POST /console/ui/tokens` | 仅本人元数据和新建操作 |
| `POST /console/ui/tokens/{id}/rotate`、`DELETE /console/ui/tokens/{id}` | 轮换或撤销一枚令牌。签发和轮换携带独立的幂等请求编号 |
| `DELETE /console/ui/authorization`、`DELETE /console/ui/logout` | 撤销全部个人委托或退出本次门户登录 |

### 观测和回退

开启项目现有遥测后，观察 `mcp.portal.callback.failures` 的 `login` 和 `agent` 两类失败，以及 `mcp.delegation.duration` 中 `operation=portal` 的拒绝和超时。按试点流量基线配置告警。审计角色从 `mcp_identity.personal_events` 核对授权、创建、轮换、撤销及续期事件，按本次开始的序号和授权编号对账。禁止将令牌、账号、回调地址用作指标标签。

仅门户异常时先撤下站点的门户路由，再设置 `PORTAL_ENABLED=false` 并等待所有委托副本就绪。验证门户返回 404 且独立 OAuth 仍能读取目录和本人数据。若怀疑凭据泄露，同时按 M2 紧急停止流程关闭 PAT 接入和签发，撤销受影响的授权。仅关闭门户不会使已签发的 PAT 失效。保留 026、撤权记录和审计，恢复前重新核对密钥和发布摘要。

## 复测步骤

使用具备 Python、Node.js、kubectl 与 Chrome 的验收机，沿用 [M0 隔离验证](MCP-统一认证-M0-隔离验证.md)中的独立 KUBECONFIG、获批的 M0_RELEASE 配置归档和网络策略。保留原十项镜像摘要表为 `artifacts/m3/template-images.json`，初始复制为 `images.json`。在忽略目录中安装浏览器驱动，非 Windows 机器用 `M3_CHROME` 指定本机 Chrome 可执行文件。不得用于共享数据库或真实用户域。

```powershell
npm install --prefix artifacts/m3 --ignore-scripts --no-audit --no-fund playwright-core@1.56.1
python -B tests/k3s/m3.py prepare
$ns = (Get-Content artifacts/m3/owner.json -Raw | ConvertFrom-Json).name
```

在新命名空间配置获批的拉取 Secret，并将其名称放入 `LAB_PULL_SECRET`。在独立非特权构建 Job 中从干净 Git 归档、本次锁定依赖和 .NET 10 SDK 编译。使用 Platform 配置与已批准的只读生成代码。给 Generic、Delegation、Order 分别创建新 OCI 应用层，替换整个原应用层。将测试标签写入内部镜像仓库并按摘要回读校验。沿用已审批的网关和基础设施摘要。

在 `images.json` 中仅替换上述三项为新镜像引用。为 `proofs.json` 的 `generic`、`delegation`、`order` 三项分别提供构建器输出的 `digest` 字段，格式为 `sha256:<64位摘要>`。结束构建 Job，等待临时 Pod 自动回收。构建与仓库发布由环境自身的工具完成，脚本不分发镜像或读取仓库推送凭据。

```powershell
foreach ($stage in 'provision','database','checks','deploy','fixtures','regression','browser','rollback') {
    python -B tests/k3s/m3.py $stage $ns
    if ($LASTEXITCODE) { throw "未通过 $stage" }
}
python -B tests/k3s/m3.py destroy $ns
```

[隔离入口](../tests/k3s/m3.py)校验命名空间前缀和 UID，从空库安装平台及只读订单示例，拒绝应用启动覆盖和旧镜像。数据库升级检查另开数据目录。先运行 M2 的双副本回归，等同一测试账号进入下一配额窗口，再执行 [Chrome 门户验证](../tests/k3s/m3-browser.mjs)。测试只用本机回环端口和临时证书公钥指纹，测试密码通过标准输入提供。浏览器自动化不会把 PAT 写入文件或截图。验收输出位于 `artifacts/m3/`，核验每个结果中的命名空间和当前镜像摘要。失败时保留脱敏信息，结束后按 UID 回收对应临时空间。

## 本轮验收记录

M2 基线为 `1ef3d0f`。M3 使用临时 Git 索引导出构建快照 `33f25d1`，分支仍停在 M2。集群内构建 Job 为 `m3-builder-27wzp`，.NET SDK 为 10.0.405。独立部署使用 `mcp-verify-m3-05679be1`，未将本次程序集挂载到旧应用容器。

| 组件 | 内网测试镜像摘要 |
| --- | --- |
| Generic | `sha256:55cfe14d0784aa251a3036d241151df580d75eab15b5d262e1b5d45b5f30fdbb` |
| Delegation 与门户 | `sha256:7467d98fc794c0aab8dafe2120bee1fb3d06791b1b0878250811da6d7d3c1518` |
| Order | `sha256:d939880fa40be75ee21f2ed53935ffa02151d05e6eb3a811d12a5032e48661d5` |

本地回归共 512 项通过。Generic 265、委托 112、Order 30、Inventory 6、目录治理 68、Node 24、Python 7。8 个冻结工具无契约差异，锁定还原、许可证核对及业务工具接入和移除演练通过。

早期试跑中，M2 回归和门户用例连续复用了同一合成账号。Generic 审计出现 `rate_limited`，网关仍返回 200，但客户端只看见两项授权中的一项。门户现按完整工具名集合比对，缺项、重复项、额外工具或仍有下一页都会提示目录不一致。测试按配额窗口隔开，未调高服务配额。

本次隔离部署沿用审核过的网关、基础服务与配置模板。9 个 Pod 均无额外初始化容器，7 个 Service 都是 ClusterIP。空库、历史升级及已启用治理的数据库检查通过。已验证租约保护窗口、重新授权、拒绝迟到的上游响应、拒绝恢复已撤销的授权。

M2 真实回归覆盖 8 个工具、36 笔订单和逐笔 CSV 对账，金额合计 35072.17。6 条业务调用追踪逐条对应 18 个审计结果。更换两个委托副本后，Keycloak 和 Supabase 各续期一次。跨 PAT 或 OAuth 复用连接均返回 404，越权或关闭 PAT 返回 403，轮换、单枚撤销和全部撤销后旧凭据返回 401。

无头 Chrome 通过回环转发直连隔离 Keycloak 和两个委托副本。实测 8 个选项中只选订单列表和订单核对，连接诊断逐名匹配 2 个工具。轮换后旧值返回 401，新 PAT 等待 90 秒后再次握手返回 200。重新授权后同一令牌继续可用，单枚撤销后返回 401。仅携带门户 Cookie 访问数据面或内网管理 API 返回 401，缺防伪值的退出请求返回 403。正常退出后另一副本拒绝旧会话，独立 PAT 仍可使用，重新登录后全部撤销生效。审计按本轮起始序号检查同一主体和同一份授权下的六类管理事件。

签发成功弹窗会先于列表刷新显示。保存令牌后请等新记录出现在列表再操作。浏览器脚本按新记录可见和旧记录移除同步，避免请求还在处理时重复操作。此次使用真实浏览器与协议请求验证，没有操作 WorkBuddy 桌面客户端，也没有对公开环境切流。

门户开关回退演练通过。使用相同镜像关闭门户后，入口返回 404，桌面 OAuth 仍能列出 8 个工具，测试用户仅统计到自己租户内的 1 笔有效订单。重新启用后门户返回 200。本轮未执行数据库降级、旧镜像回滚或长时间压测。
