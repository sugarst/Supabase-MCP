# M4 OAuth 自动发现与客户端接入

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

> **使用范围**　开发 k3s 已启用 PAT 和 OAuth，日常操作见[登录与接入指南](access.md)。下文区分当前主线部署要求与 M4 当次隔离验收。

M4 在独立命名空间验证了自动发现、预登记客户端和网关专属受众，验收期间未修改公开入口。其后开发 k3s 启用了自动发现。M4 本身没有新增数据库迁移，后续主线已引入 027。自动发现、PAT 接收、签发及门户各有开关，共用的配置和数据库要求见下文。

## 现有库切换顺序

1. 通过可信管理连接核对迁移、绑定、存量会话和审计，备份并演练恢复。已到 020、021 的旧库按[数据库基线](Generic-MCP-数据库基线与写入扩展.md)依次补齐缺少的 022～027。已到 026 的库仅执行一次 `psql -X -v ON_ERROR_STOP=1 -f docs/migrations/027_delegation_reservations.sql`。新库使用[平台安装脚本](migrations/platform/install.sql)。
2. 首次从纯 OAuth 升级时，先配置事件读取权限和内部网关验签，完成迁移并排空旧签发实例与在途请求，再向新版委托和配对网关放行隔离流量。设置 `IDENTITY_GUARD=true` 和 `OAUTH_DISCOVERY_ENABLED=true`，暂不开放个人令牌及门户。验证两个副本、匿名 401、原桌面登录、工具权限和 RLS。缺少 027 时，即使关闭 PAT，[委托就绪检查](../src/GenericMcp.Delegation.Host/State.cs)也不会通过。
3. 首次开启个人令牌时，按 [M1](MCP-统一认证-M1-身份状态与撤权.md) 启用数据库 `required`，再按 [M2](MCP-统一认证-M2-个人访问令牌.md) 开启 `pat_enabled`、接收、签发和门户。前者影响个人授权密钥就绪检查，后者控制运行时访问。已启用保护和 PAT 的环境升级时，保留开关、原授权及密钥，勿重复初始化。
4. 复验同源登录、授权、签发、轮换、撤销及工具权限。入口只放行门户页面、静态资源、回调和列出的 UI 路径，事件管理路径只允许内部委托访问。

## 客户端如何选择

| 场景 | 接入方法 | 续期与退出 |
| --- | --- | --- |
| 能处理 OAuth 的原生客户端 | 填写受信任的 HTTPS `/mcp`，由管理员预登记客户端、回调和可申请的权限 | 每次登录独立持有刷新链，先结束委托会话再注销 Keycloak 登录 |
| WorkBuddy 需要自动续期 | 启动[本机登录工具](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/workbuddy/Start-WorkBuddy.ps1)，M4 环境附加 `-AutoDiscover` | 代理负责刷新及受控重连，关闭进程清空本机状态。浏览器单点登录须单独退出 |
| 只接受固定 Bearer | 已启用试点时从[开发者门户](MCP-统一认证-M3-开发者门户.md)申请最小权限 PAT | PAT 保持原值直至轮换、过期或撤销。绑定和上游授权仍须有效 |

每个新 OAuth 登录会话都要按[接入指南](access.md)通过 `POST /pilot/link` 绑定本人的 Supabase 账号。客户端须支持这一步或提供同一次登录的可信配套流程，单靠发现与授权码登录无法建立绑定。不同客户端的会话不可共用。PAT 用户只在门户完成数据身份验证，无需用 PAT 调用绑定接口。

### WorkBuddy 试点

在 Windows PowerShell 7.4+、Node.js 24+ 上使用仓库中的完整客户端与发布清单。示例域名须替换为管理员确认已开通 M4 的源站。

```powershell
pwsh -NoProfile -File .\tools\workbuddy\Start-WorkBuddy.ps1 -Origin https://mcp.example.invalid:30443 -AutoDiscover
```

1. 本机工具校验元数据、授权域、S256 与已冻结的权限清单。发现异常时停止，不会自动改用其他登录方式。旧环境使用原命令，省略 `-AutoDiscover`。
2. 保持终端开启。等待程序监听 `127.0.0.1:18763` 后，在打开的浏览器里完成登录。不要保存回调网址。用户取消、验证失败或等待超时后重新发起。
3. 需要时在本机终端确认 Supabase 身份。在 WorkBuddy 中选择 Streamable HTTP，地址为 `http://127.0.0.1:18764/mcp`。Bearer 栏使用当前进程显示的本机令牌。不要把它发送到远端。
4. 查看工具目录。对有订单核对权限的试点用户，完整目录为七项通用工具和一项业务工具。先调用订单统计，再用本人订单测试核对。权限减少后重新获取目录。

### 原生端协议

按 [MCP 授权规范](https://modelcontextprotocol.io/specification/2025-11-25/basic/authorization)实现受控客户端接入。以下地址均为示例。

```http
GET /mcp HTTP/1.1
Host: mcp.example.invalid:30443

HTTP/1.1 401 Unauthorized
WWW-Authenticate: Bearer resource_metadata="https://mcp.example.invalid:30443/.well-known/oauth-protected-resource/mcp", scope="generic.read"
Cache-Control: no-store
```

```json
{
  "resource": "https://mcp.example.invalid:30443/mcp",
  "authorization_servers": ["https://mcp.example.invalid:30443/realms/mcp-pilot"],
  "scopes_supported": ["generic.read", "order.check"],
  "bearer_methods_supported": ["header"]
}
```

1. [发现模块](../tools/workbuddy/oauth.mjs)读取挑战，缺少元数据参数时使用资源路径对应的 [RFC 9728](https://www.rfc-editor.org/rfc/rfc9728.html) 地址。资源、授权服务器和端点均须匹配受信配置。禁用重定向。授权服务器元数据优先使用插入 issuer 路径的 OAuth 地址，404 时尝试路径式 OIDC，再尝试 realm 下的 OIDC 地址。遇到错误发行方、端点、非 JSON 或缺少 S256 时停止。 这里的 `scopes_supported` 由当前发布的入口、直接工具、业务规则和元数据权限合并去重得出。上例仅适用于冻结的八项工具，不代表当前用户或 PAT 实际获权。
2. [原生客户端示例](../tools/workbuddy/native.mjs)接受预先确认的资源、issuer、客户端 ID 和所需 scope。调用方负责在打开浏览器前独占回环端口，只接收匹配的回调。示例返回登录网址和当前进程专用的操作方法。校验 state、iss、回调和授权码唯一性。取消登录会销毁本次 verifier。 `nativeLogin()` 只封装发现、授权码交换、续期和 Keycloak 注销。回环监听、数据绑定、MCP 协议请求和委托退出均由调用方负责。
3. 授权码加 PKCE S256，授权、换票、刷新都携带同一个 [RFC 8707 资源标识](https://www.rfc-editor.org/rfc/rfc8707.html)。只申请已审批的权限。基础读取为 `generic.read`，身份登录附加 `openid`。核对订单另需 `order.check`、有效的试点标识、依赖工具与资源权限。
4. 完成数据绑定后依次执行 `initialize`、`notifications/initialized`、`tools/list`。按协商结果携带 MCP 会话与协议版本。每次刷新只允许一位持有者。刷新响应丢失时停止使用旧刷新令牌并要求重新登录。更新访问令牌后可重新握手并刷新工具目录。
5. 退出时先结束 MCP 传输会话，然后通过 `DELETE /pilot/session` 调用委托服务的 `DELETE /session`，最后使用本客户端当前刷新令牌完成 Keycloak 注销。仅断开传输连接不会撤销 OAuth 登录。PAT 撤销使用门户独立操作。

| 现象 | 客户端动作 |
| --- | --- |
| 匿名 401 | 从响应头取得资源元数据，开始授权 |
| 401 与 `invalid_token` | 原生 OAuth 客户端若仍持有有效刷新链，可独占续期并重新握手。示例本机代理收到上游 401 后清空登录状态，需重启登录。PAT 用户到门户检查到期、撤销或授权中断 |
| 403 与 `insufficient_scope` | 仅向 OAuth 客户端提示可申请的权限。缺少入口 scope 或满足业务前提但缺少对应 scope 时才按挑战重新申请。PAT 不会收到扩权提示 |
| 其他 403 | 检查绑定、租户、试点身份、主体撤权、资源和工具权限。不要循环刷新 |
| 会话 404 | 仅对本机清单允许重试的只读操作重连一次。未知请求不得重放 |
| 429 | 等待限流窗口，按响应中的 `Retry-After`（若有）处理，不反复登录或重发调用 |
| 502 或 503 | 签名模式下先查网关验签、委托就绪、事件读取、数据库和下游可用性。避免反复弹出登录窗口 |

## 身份传递与授权

```mermaid
flowchart LR
    C[原生客户端或本机代理] -->|发现与 MCP 握手| D[委托服务]
    C -->|授权码和 PKCE| K[Keycloak]
    P[固定 Bearer 客户端] -->|PAT| D
    D -->|内省和业务换票| K
    D -->|验证用户数据身份| S[Supabase Auth]
    D -->|网关专属短令牌| G[内部网关]
    G -->|业务专属令牌| B[业务 MCP]
    G -->|直接访问票据| X[内部兑换]
    B -->|限定依赖的票据| X
    X -->|Supabase 用户身份| M[Generic MCP]
    M -->|RBAC 和 RLS| DB[业务数据]
```

内部兑换由委托服务的独立 mTLS 端口处理。直接调用与业务依赖沿用原有一次性票据和审计。目录决定工具是否可见，调用时仍需重新检查授权。工具所需的 scope 仅代表申请条件，不能覆盖主体阻断、工具下线、表白名单、RBAC 或 RLS。

## 部署与回退

### 预登记和入口

- 保留 [M1 主体保护和事件读取](MCP-统一认证-M1-身份状态与撤权.md)、实时授权及只读清单。采用授权码和 S256，禁用用户密码模式、通配回调与自动客户端注册。为本机示例精确登记 `http://127.0.0.1:18763/callback`。不要让多个同时登录的程序竞争端口。
- Keycloak 为经批准的客户端配置公开 MCP 资源与交换客户端受众，保留受信 `sub`、`sid`、登录时间、scope、试点声明和刷新轮换。发现开启时，内省返回的 `aud` 必须为数组，同时包含 `RESOURCE` 和 `EXCHANGE_CLIENT`。用户令牌不能包含内部网关或业务服务受众。验证基于固定映射和内省，未依赖 Keycloak 根据任意资源动态生成受众。
- 站点仅把精确的 `GET /.well-known/oauth-protected-resource/mcp` 和原有 `/mcp` 路由到委托 8081，保留 401、403 与 `WWW-Authenticate`。保留原有 `/pilot/link` 到 `/link` 的映射和受控退出路由。保留 realm 登录、OIDC 发现和静态资源。禁止 SPA 或门户错误页接管元数据 404。禁用缓存及会记录授权头、口令、回调查询串和令牌的日志。
- 只允许已校验证书的 HTTPS 上游，清除客户端自定义内部头。不要公开 8080 兑换端、内部路由、身份管理 API 或密钥。声明的 URL 来自固定配置，忽略客户端提供的主机名。站点最终应逐项从真实外部入口复验。

### 委托配置

| 配置 | 值与校验 |
| --- | --- |
| `RESOURCE` | 规范 HTTPS 源站加 `/mcp`，包含实际外部端口，无尾斜杠。门户启用时需与 `PORTAL_ORIGIN` 同源 |
| `ISSUER`、`WEB_CLIENT` | 固定 Keycloak realm 与原桌面客户端 `desktop`。WorkBuddy 示例使用同源的 `/realms/mcp-pilot` |
| `CATALOG_MODE`、`IDENTITY_GUARD`、`RENEW_SESSIONS`、`ENABLE_MRTR` | 分别为 `enforce`、`true`、`true`、`false`。沿用获批的清单和摘要 |
| `GATEWAY_TOKEN_ISSUER`、`GATEWAY_TOKEN_AUDIENCE` | 例如 `https://delegation.internal`、`https://gateway.internal/mcp`。与外部 issuer 和资源彼此独立 |
| `GATEWAY_SIGNING_KID`、`GATEWAY_SIGNING_PEM` | 独立 key ID 与至少 3072 位 RSA 签名私钥。通过仅委托副本能读取的 Secret 挂载。禁止使用 TLS 私钥、PAT 密钥或密封密钥 |
| `OAUTH_DISCOVERY_ENABLED` | 默认关闭。启用时要求完整内部签名配置。已配置签名后关闭发现仍签发内部短令牌 |
| `OAUTH_ADDITIONAL_CLIENTS` | 未使用时移除配置项。最多 16 个逗号分隔、无空格且不重复的预登记 ID，每项 1～80 个字母、数字、点、下划线或连字符。不得与桌面、交换、事件、已配置的受托和门户客户端或业务受众冲突。仅开启发现时接受额外客户端，且不得调用 PAT 管理接口 |

`SecretsDirectory` 挂载的同名配置优先于环境变量。更新时检查 `adapter-env` 中实际生效的 `RESOURCE`。公开和内部受众不可混用。所有副本使用同一批准密钥集。将原始私钥留在 Secret 管理系统中。

**关闭发现时的行为**　[Settings](../src/GenericMcp.Delegation.Host/Settings.cs) 在发现开启或任一 `GATEWAY_TOKEN_ISSUER`、`GATEWAY_TOKEN_AUDIENCE`、`GATEWAY_SIGNING_KID`、`GATEWAY_SIGNING_PEM` 存在时启用网关签名，四项必须齐全。只关闭发现会停用元数据、发现挑战和额外客户端，原 `WEB_CLIENT` 仍按原路径校验。未配置签名时必须同时移除 `OAUTH_ADDITIONAL_CLIENTS`。不要通过删除单个签名参数回退。

### 内部网关

在已批准模板的环境渲染步骤中，分别设置下列值。不要修改冻结的八工具基线。保留原路由、授权规则、工作负载标识和 mTLS 策略。

| 渲染位置 | 内容 |
| --- | --- |
| `MCPRoute.spec.securityPolicy.oauth.issuer` | `GATEWAY_TOKEN_ISSUER` |
| `oauth.audiences` | 仅包含 `GATEWAY_TOKEN_AUDIENCE` |
| `oauth.protectedResourceMetadata.resource` | 与唯一内部受众一致，内部元数据不对客户端开放 |
| `oauth.jwks.localJWKS.valueRef` | 指向只含内网签名公钥的配置。RSA 公钥只需 `kid`、`kty`、`alg`、`use`、`n`、`e`，算法为 RS256 |

[委托服务](../src/GenericMcp.Delegation.Host/OAuthDiscovery.cs)在身份、权限及工具决策通过后签发内部令牌，仅包含必要的主体、试点标识、授权范围、签发方、受众与时间。最长 45 秒，且不超过当前用户凭据寿命。外部用户 Bearer 和 PAT 原文不送入网关。业务服务继续使用各自的交换令牌，Generic 只接收已兑换的 Supabase 身份。签名模式下，网关返回的 401 映射为 502，委托不转发网关的 `WWW-Authenticate`。公开挑战由委托服务生成。

首次切换时在独立流量池同时验证委托和网关，确认签名、受众、工具与 RLS 后再切换入口。密钥轮换时先向所有网关发布新旧内部公钥，再更新委托签名与 key ID。确认全部副本切换且旧签名已过期后再移除旧公钥。发生异常时优先关闭自动发现，保留网关签名、PAT、原桌面授权与审计。若需退回旧信任关系，成对回退整套委托和网关并重新验收，避免混合两种受众。

## 轻量复验步骤

沿用 [M0 隔离环境](MCP-统一认证-M0-隔离验证.md)配置单一 `KUBECONFIG`、只读的 `M0_RELEASE` 归档、Python 依赖和 [M3 浏览器验证](MCP-统一认证-M3-开发者门户.md)所需的 Chrome 与 playwright-core。将批准的 M3 镜像清单 `images.json`、模板原始摘要 `template-images.json` 和三个应用的摘要证明 `proofs.json` 放在本地忽略目录 `artifacts/m4/`。使用无旧文件的发布目录。 浏览器驱动仍由 [m3-browser.mjs](../tests/k3s/m3-browser.mjs) 从 `artifacts/m3/` 解析。`artifacts/m4/` 用于镜像清单、委托发布和本轮证据。

```powershell
dotnet publish src/GenericMcp.Delegation.Host -c Release -p:McpProfile=Platform -p:UseAppHost=false -o artifacts/m4/adapter
if ($LASTEXITCODE) { throw '委托发布失败' }
python -B tests/k3s/m4.py prepare
if ($LASTEXITCODE) { throw '创建临时环境失败' }
$ns = (Get-Content artifacts/m4/owner.json -Raw | ConvertFrom-Json).name
```

只在本次临时空间配置获批的拉取引用，将名称置于 `LAB_PULL_SECRET`。以下命令逐项校验空间前缀与 UID。每次复验用新空间和合成身份，禁止指向真实用户数据库。

```powershell
try {
    foreach ($stage in 'provision','database','checks','deploy','fixtures','regression','verify','browser','rollback','report') {
        python -B tests/k3s/m4.py $stage $ns
        if ($LASTEXITCODE) { throw "未通过 $stage" }
    }
} finally {
    python -B tests/k3s/m4.py destroy $ns
}
```

[轻量验证脚本](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/k3s/m4.py)复用十项锁定镜像。仅把本轮委托发布包放入临时卷，启动前校验归档和程序集 SHA-256，运行时只读挂载。检查两个副本与重启后摘要。汇总报告保存在 `artifacts/m4/acceptance.json`，只接受本次空间的数据库检查，以及命名空间、镜像和程序集都匹配的运行结果。常规迭代使用这一流程。重大版本节点再从干净提交构建不可变镜像，完成整套独立发布验收。

## 本轮验收记录

最终验证使用临时命名空间 `mcp-verify-m4-11d02c1a`。委托程序集 SHA-256 为 `7f7b0afc5da0c710cd82701de77edc6bf444d4af1a9f568818ad88e7e5bd21be`。隔离资源为 `https://delegation:8081/mcp`，授权域为 `https://api/realms/mcp`。这两个地址只在测试网络内有效。

| 范围 | 实测结果 |
| --- | --- |
| 本地回归 | Generic 265 项、委托 138 项、Order 30 项、Inventory 6 项、工具清单 68 项、Node 40 项、Python 7 项，共 554 项通过。八项冻结工具契约无差异 |
| 数据库 | 空库安装、历史升级和已有治理库升级通过。平台未安装订单写入扩展 |
| 自动发现 | 匿名 401 包含路径专属元数据和基础权限。测试入口通过 Keycloak realm 的 OIDC 配置发现授权与令牌端点 |
| 客户端 | 预登记的原生客户端通过真实 Keycloak 登录表单、回环回调、S256 换票与 Supabase 绑定。取消后禁止换票。新增客户端访问 PAT 管理接口返回 403 |
| 权限 | 基础授权列出 7 项工具，核对订单收到 403 和 `insufficient_scope`。补充授权后列出 8 项，跨用户、异租户和缺失租户数据均不可见 |
| 到期与退出 | 40 秒访问令牌自然到期后返回 401。轮换刷新令牌后重新握手 200，恢复原工具与本人数据。结束委托会话返回 204，随后读取为 403，注销 Keycloak 后原凭据为 401 |
| 固定 Bearer | 双副本重建及两端真实续期通过。36 笔订单与 CSV 一一核对。轮换、单枚撤销、全部撤销后旧值均为 401，紧急关闭为 403 |
| 审计 | 固定令牌回归 6 次、原生 OAuth 4 次业务核对，分别按本轮追踪号核验，每次包含能力查询、受限读取与业务核对三个独立调用 |
| 门户 | 无头 Chrome 使用两个副本，8 项中仅选择 2 项。原 PAT 跨 90 秒上游到期仍握手 200。退出门户后原 Cookie 失效，PAT 单独管理 |
| 回退 | 关闭发现后元数据 404，原桌面客户端仍能列出 8 项且只读到自己的 1 笔有效订单。恢复后元数据 200。两个副本的发布摘要和网关验签公钥保持一致 |
| 可复现性 | 将最终代码再次发布到独立目录，与隔离环境所用的 15 个发布文件逐个核对，SHA-256 全部一致 |

**部署复核。** 首次执行时，挂载配置中的旧 `RESOURCE` 覆盖了环境变量，委托启动校验拒绝了冲突配置。修复后从空库重跑。验收脚本沿网关 Deployment 的挂载关系定位实际生成的 ConfigMap，核对单独的签发方、唯一受众和 JWKS。按当前命名空间和程序集汇总时，旧轮次证据不能替代当前结果。

本轮使用预登记的 Node 原生参考客户端、自动化浏览器和合成身份。没有在公开站点发布，没有手工操作 WorkBuddy 桌面应用，也没有验证任意第三方客户端的动态注册。当前结果只覆盖指定 issuer、固定资源和受控客户端组合。未构建新容器镜像，未使用 Docker，未启动性能或稳定性压测。
