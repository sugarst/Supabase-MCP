# MCP 登录与接入指南

连接地址为 `https://mcp.example.invalid:30443/mcp`，传输方式选 **Streamable HTTP**。使用本地开发 k3s 的同源文档时，保留地址栏里的 HTTPS 域名和端口，将 `/docs/` 换成 `/mcp`。仓库中的 `.invalid` 域名是占位示例。

**首次使用需要两个业务账号。** 先在 Keycloak 登录取得访问令牌，再绑定 Supabase 用户。只在客户端填入一个令牌，仍然缺少访问数据所需的绑定。

| 页面或操作 | 使用哪个身份 | 用途 |
| --- | --- | --- |
| MCP-PILOT 登录页 | Keycloak 的 `mcp-pilot` 业务用户 | 取得桌面客户端的 `access_token` |
| 绑定 `POST /pilot/link` | 同一个 Bearer 令牌和自己的 Supabase 邮箱、密码 | 确认数据身份，按租户和 RLS 读取 |
| Keycloak 管理后台 | `master` 域管理员 | 开通业务用户、维护授权。管理凭据只用于后台 |

## 个人令牌试点

仅在管理员已启用[开发者门户](MCP-统一认证-M3-开发者门户.md)的环境中，访问同源 `/console/`，使用业务账号登录并验证自己的 Supabase 身份。授权后勾选工具，创建个人访问令牌（PAT）。在 WorkBuddy 的 Bearer 栏仅粘贴令牌原文。轮换后替换旧值并重新连接。当前公开入口沿用下方 OAuth 方式，隔离验证不会自动开放门户。

## OAuth 自动发现试点

管理员已开启 [M4 自动发现](MCP-统一认证-M4-OAuth自动发现与客户端接入.md)时，支持原生 OAuth 的客户端可填写同一 `/mcp` 地址，使用管理员预登记的客户端编号和回调地址。发现地址来自匿名请求返回的 401。核对授权域与 HTTPS 站点后再登录。新客户端仍须验证本人 Supabase 身份。

WorkBuddy 通过本机代理使用该模式时，在仓库根目录运行以下命令。默认登录脚本仍适用于尚未开启 M4 的环境。

```powershell
pwsh -NoProfile -File .\tools\workbuddy\Start-WorkBuddy.ps1 -Origin https://mcp.example.invalid:30443 -AutoDiscover
```

浏览器跳转到 `127.0.0.1:18763` 时保持终端打开。取消、超时或回调失败后，请从脚本发起全新登录。不要复制回调链接。看到 `insufficient_scope` 时核对所申请的工具权限，普通 403 需检查数据绑定与授权。PAT 直连无需启动代理。

## WorkBuddy 自动续期

请使用同一可信版本的本机脚本与[客户端清单](../catalog/releases/phase2-readonly-v1/workbuddy.json)。保留仓库目录结构和同目录下的 `manifest.json`。脚本会校验两者的摘要，文件缺失或不匹配时请重新取得完整发布包。

使用只支持固定 Bearer 的客户端时，可在同一台 Windows 电脑上运行本机连接工具。需要 PowerShell 7.4+、Node.js 24+ 和受信任的网关证书。先确认登录源站与当前部署一致。在仓库根目录执行以下命令，将示例源站替换为本页顶部 MCP 地址去掉 `/mcp` 后的部分。

```powershell
pwsh -NoProfile -File .\tools\workbuddy\Start-WorkBuddy.ps1 -Origin https://mcp.example.invalid:30443
```

1. 保持终端打开。在新浏览器窗口用业务用户登录。回到终端，按提示输入自己的 Supabase 邮箱和密码。已有同一登录会话时会复用绑定。
2. 在 WorkBuddy 选择 Streamable HTTP，地址填 `http://127.0.0.1:18764/mcp`，Bearer Token 栏粘贴终端显示的**本机令牌**，然后连接并刷新工具。它只适用于这台电脑的这个进程，不能填到远程 HTTPS 地址。远程直连仍需 Keycloak 签发的访问令牌。
3. 本机程序只接受回环请求和本次生成的随机令牌，只转发下表列出的读工具。下一次请求到来时，如上游令牌剩余不超过 75 秒，会先用刷新令牌换取新令牌并重建上游 MCP 会话。并发请求共享同一次刷新。网关会话返回 404 时重新握手并重试一次。遇到 403 不自动重试。
4. 关闭终端或按 Ctrl+C 停止本机连接。重新启动后需要替换 WorkBuddy 中的本机令牌。程序不保存密码或令牌文件。刷新响应丢失、登录超时或 401 时需重新登录。关闭客户端不会自动注销浏览器单点登录。

## 第一次登录

1. 请管理员在 **mcp-pilot → Users** 创建或确认已启用的业务用户，设置初始密码并按提示完成首次登录。此域未开放自助注册。另需可登录的 Supabase 用户及相应租户、表和工具权限。
2. 在可信客户端使用以下 OAuth 设置。通过浏览器完成登录，客户端应校验回调的 `state`，用授权码和本次 PKCE 验证值在令牌端点换取 `access_token`。不要把管理员密码、Supabase JWT、项目密钥或 `id_token` 填入 MCP Bearer 栏。
3. 用下节的绑定请求取得 **HTTP 204**，随后使用同一份访问令牌连接 MCP，初始化会话并调用 `tools/list`。每个用户单独保存会话，切换账号后重新初始化并刷新目录。

| 客户端字段 | 值 |
| --- | --- |
| Issuer | `https://mcp.example.invalid:30443/realms/mcp-pilot` |
| Discovery | `https://mcp.example.invalid:30443/realms/mcp-pilot/.well-known/openid-configuration` |
| Client ID | `desktop`，公开客户端，无客户端密钥 |
| 授权方式 | Authorization Code + PKCE，`S256` |
| Redirect URI | `http://127.0.0.1:18763/callback`，须完全一致 |
| Scope | `openid`，默认包含 `generic.read`。核对订单时请求 `openid order.check`，并由管理员授权 `pilot=enabled` |
| Bearer | 使用响应中的 `access_token`。专用 Bearer 输入框只填令牌，手工设置 HTTP 头时写 `Authorization: Bearer <access_token>` |

## 绑定与退出

如果 MCP 客户端只提供 Bearer 输入框，先在可信的登录程序中完成绑定。以下是请求格式示例，字段值须由程序在内存中替换。凭据不得进入工具参数、聊天记录、脚本源码或日志。

```http
POST /pilot/link HTTP/1.1
Authorization: Bearer <access_token>
Content-Type: application/json

{"email":"<Supabase 邮箱>","password":"<Supabase 用户密码>"}
```

当前开发环境启用 `RENEW_SESSIONS=true`。Keycloak 访问令牌有效期为 600 秒。同一用户、客户端、资源和 `sid` 下的刷新令牌换发可复用绑定，换账号或换登录会话需要重新绑定。委托服务按需轮换 Supabase 用户凭据，会话状态保存在 PostgreSQL。空闲 30 分钟或绑定累计 8 小时后重新登录，身份撤销或上游提前过期也会终止访问。静态粘贴的远程 Bearer 到期后需要手动替换。

| 遇到的情况 | 操作 |
| --- | --- |
| 刚绑定就收到 409 | 同一登录已绑定时，继续用原令牌访问。确认需要重建本次会话时，先用原令牌执行 `DELETE /pilot/session` |
| 退出当前会话 | 带原 Bearer 调用 `DELETE /pilot/session`，成功返回 204。另行退出客户端的 Keycloak 会话 |
| 移除账号关联 | 在仍有匹配会话时调用 `DELETE /pilot/link`，会影响该绑定下的其他会话。接口幂等，204 本身不能证明此前存在绑定 |
| 更换租户后旧会话失效，重新绑定仍冲突 | 确认仍是原 Keycloak 主体和原 Supabase 账号。重新登录，在绑定 JSON 中增加布尔字段 `"reverify": true` 并再次提交原账号的有效凭据。校验通过后事务性替换旧绑定、撤销旧会话及委托。不同账号不能借此接管旧绑定 |

## 验证只读访问

先调用 `generic__list_tables` 查看可见表，再调用 `generic__count_orders` 检查授权范围。缺少表白名单、工具权限或可见数据时，检查业务用户的角色及租户，避免使用管理员身份代测。

| 工具 | 用途 |
| --- | --- |
| `generic__list_tables` | 列出可见表 |
| `generic__list_views` | 列出可见视图 |
| `generic__describe_table` | 查看表结构 |
| `generic__get_orders` | 按标识查询订单 |
| `generic__list_orders` | 分页查询订单 |
| `generic__count_orders` | 统计可见订单 |
| `generic__export_orders_csv` | 导出授权范围内的 CSV |
| `order__check_order` | 获额外授权后核对金额和状态 |

## 如何判断写入权限

本次开发环境的八个工具都标注 `readOnlyHint: true`。提示仅供客户端展示，授权由服务端执行。`generic__describe_table` 的 `Permissions` 取代了原来的顶层 `AllowWrite`。`TableAllowWrite` 表示表配置，其余四项反映当前身份可用的表工具。即使表配置为真，生成的工具、服务开关、委托限制和用户角色仍会限制可用操作。行级策略与写入确认在实际调用时单独判断。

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

## 用模拟订单验收

开发环境 `mcp-test` 的独立测试数据脚本 `tests/k3s/seed-workbuddy.sql`预置 36 笔订单，包含 18 笔已支付、12 笔已创建、6 笔已取消。脚本只对指定测试账号补充缺失的固定 ID，已有订单不会被覆盖。不要在生产数据库中执行。

| 在 WorkBuddy 中发出的请求 | 预期结果 |
| --- | --- |
| 查询订单总数，并按状态统计 | 共 36 条。订单列表默认 20 条，请将 `limit` 设为 36 或分页 |
| 核对订单 `dec02401-b001-4000-8000-000000000001`，预期金额 `128.50`，状态 `paid` | `match` |
| 同一订单改为预期金额 `128.51` | `mismatch`，差异为 `amount` |
| 导出全部可见订单为 CSV | 表头和 36 行数据 |
| 用本机连接工具，保持窗口打开，约 11 分钟后再查询总数 | 无需换本机令牌，仍返回 36 |

订单核对至少给出状态或金额之一。状态为 `created`、`paid` 或 `cancelled`，金额使用非负十进制字符串，整数最多 10 位、小数最多 2 位。订单列表和 CSV 导出的上限均为 1000 条。

## 登录异常排查

- **浏览器显示 127.0.0.1 拒绝连接**　`18763` 只在本次授权期间接收浏览器回调，`18764` 是本机 MCP 连接端口。关闭旧回调页，在浏览器所在电脑重新启动登录工具，保持终端打开并在 10 分钟内登录。不要分享带授权码的回调链接。

- **401 或 403**　先检查 Bearer 格式、到期时间和绑定。令牌应由上表的签发者颁发，客户端为 `desktop` 或 M4 另行批准的原生客户端，受众包括完整 MCP 地址及 `exchange`。确认 `generic.read` 有效。仅第八个工具缺失时检查订单作用域和用户属性，重新登录并刷新目录。
- **404**　使用 `/mcp`。历史路径 `/pilot/mcp`、`/extended/mcp` 已关闭。`GET /healthz` 正常返回 204，只验证入口可达。
- **管理后台出现 “Timeout when waiting for 3rd party check iframe message.”**　先检查地址。直接打开端口转发的 `127.0.0.1` 可能只加载了后台外壳，随后浏览器按 Keycloak 配置的集群域名请求 iframe。若两处地址不同或域名不可达，按下一节处理。此错误本身无法判断密码是否正确。

## 管理员如何从本机访问后台

仅适用于获授权的开发集群管理员。业务用户无需运行以下命令。先确认 kubectl 上下文，在一个 PowerShell 窗口运行并保持转发，仅监听回环地址。

```powershell
kubectl config current-context
kubectl -n infra port-forward --address=127.0.0.1 svc/keycloak 18080:8080
```

在另一个 PowerShell 窗口确认 `master` 签发地址与集群配置相符。以下示例只接受本环境预期的集群服务地址。独立 Chrome 访客窗口只为该主机和端口设置本机解析，地址栏仍保留 Keycloak 声明的源。

```powershell
$origin = 'http://keycloak.infra.svc.cluster.local:8080'
$metadata = Invoke-RestMethod -NoProxy 'http://127.0.0.1:18080/realms/master/.well-known/openid-configuration'
if ($metadata.issuer -cne "$origin/realms/master") { throw '请核对集群和签发地址' }
& "$env:ProgramFiles\Google\Chrome\Application\chrome.exe" `
  --guest --no-first-run --no-proxy-server `
  "--user-data-dir=$env:LOCALAPPDATA\Supabase-MCP\Keycloak-Local-Guest" `
  '--host-resolver-rules=MAP keycloak.infra.svc.cluster.local:8080 127.0.0.1:18080' `
  "$origin/admin/master/console/"
```

在这个专用窗口中登录 `master`，再从域选择器切换到 `mcp-pilot`。使用完毕退出后台，关闭专用窗口，并在转发窗口按 Ctrl+C。无需更改系统 hosts、禁用浏览器安全检查或对外公开管理端口。

## 当前部署与版本

开发 k3s 于 2026-12-24 切换到 [main 的 d2dc679](https://github.com/sugarst/Supabase-MCP/commit/d2dc6799ef23b6278ce9024b37d68fb2593e991c)。旧六容器工作负载已移除，`mcp-pilot` 仍是有效的业务登录域。当前仅开放只读工具，写操作独立验收。

```mermaid
flowchart TB
    C["客户端"] -->|/mcp 和 /pilot/link| E["supabase · mcp-entry"]
    C -->|/docs/| D["supabase · generic-mcp-docs"]
    E -->|业务登录| K["infra · Keycloak"]
    E --> A["mcp-runtime · delegation · .NET 10"]
    A -->|内省与换票| K
    A -->|身份验证| S["Supabase Auth"]
    A -->|共享会话| P["PostgreSQL"]
    A --> G["mcp-runtime · gateway"]
    G --> R["mcp-runtime · generic"]
    G --> O["mcp-runtime · order"]
    O -->|限定订单的内部委托| R
    R -->|PostgREST 与 RLS · 审计| P
```

业务审计按登记的服务、工作负载身份和工具白名单校验。排查时按本次 `traceId`、`callId` 和适用的 `operationId` 关联事件。切换时用两名临时用户验证 7 项和 8 项目录、跨用户会话拒绝和写入拒绝，临时账号已清理。

参阅[入口实现](../src/GenericMcp.Delegation.Host/DelegationEndpoint.cs)、[会话与绑定](../src/GenericMcp.Delegation.Host/Delegation.cs)、[租户恢复迁移](migrations/017_binding_recovery.sql)、[隔离验收证据](第二阶段增强-功能闭环验收.md)和[旧版部署记录](第二阶段-k3s灰度验收.md)。旧单 Pod 的部署、遥测与回退命令不适用于当前集群。
