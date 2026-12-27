# MCP 登录与接入指南

远程 MCP 地址为 `https://mcp.example.invalid:30443/mcp`，传输方式选 **Streamable HTTP**。仓库中的 `.invalid` 域名是占位示例。使用开发 k3s 的同源文档时，只保留地址栏里的 HTTPS 域名和端口，再拼接 `/mcp` 或 `/console/`，不要保留 `/docs/guides/…` 等文档路径。

**WorkBuddy 直连推荐使用个人访问令牌（PAT）。** 已获门户试点资格的用户可在同源开发者门户创建令牌。没有门户资格时，可用已登记的 OAuth 客户端或下方本机代理。两种身份路径都需要 Keycloak 业务账号和对应的 Supabase 用户，实际读取范围还受工具权限和行级策略限制。

| 使用方式 | 客户端连接地址 | 登录或续期 |
| --- | --- | --- |
| WorkBuddy 固定 Bearer | `https://mcp.example.invalid:30443/mcp` | 到 `https://mcp.example.invalid:30443/console/` 创建 PAT，平台按需续期上游短令牌 |
| 原生 OAuth | `https://mcp.example.invalid:30443/mcp` | 预登记客户端完成授权码与 PKCE 登录、数据绑定和续期 |
| WorkBuddy 本机代理 | `http://127.0.0.1:18764/mcp` | 运行下方脚本，用本机令牌连接，终端需保持运行 |

| 页面或操作 | 使用哪个身份 | 用途 |
| --- | --- | --- |
| 门户 `/console/` | 有 `pilot=enabled` 的 `mcp-pilot` 业务用户 | 登录门户，管理本人委托和令牌 |
| 桌面 OAuth 登录页 | `mcp-pilot` 业务用户 | 取得本次客户端的 `access_token` |
| OAuth 绑定 `POST /pilot/link` | 本次客户端访问令牌和本人的 Supabase 邮箱、密码 | 确认数据身份。PAT 用户在门户验证，无需另调此接口 |
| Keycloak 管理后台 | `master` 域管理员 | 开通业务用户、维护授权。管理凭据只用于后台 |

## WorkBuddy 使用个人访问令牌

1. 访问 `https://mcp.example.invalid:30443/console/`，使用 `mcp-pilot` 业务账号登录。进入门户后，按提示用本人的 Supabase 邮箱和密码验证本次登录。首次建立长期委托时，选择「前往 Keycloak 授权」，返回后在 90 秒内再次验证同一 Supabase 账号，用于独立续期。超时请重新发起授权。
2. 在「创建令牌」填写用途，选择 1～30 天（默认 7 天），按需勾选工具及资源。实际期限不超过长期委托，每份委托最多 5 枚未过期 PAT。可先只选 `generic__count_orders` 和 `public.orders` 测试统计。只勾选 `order__check_order` 时可以核对订单，不能直接查询订单。CSV 导出需要单独勾选。
3. 点击「创建 PAT」，在一次性弹窗内可先「测试连接」。测试只验证握手和目录，不读取订单。关闭弹窗前将明文保存到可信客户端的凭据栏。WorkBuddy 新建或编辑 Streamable HTTP 连接，地址填写 `https://mcp.example.invalid:30443/mcp`，在 Bearer Token 栏仅粘贴 PAT 原文。手动配置 HTTP 请求头时才需要写成 `Authorization: Bearer <PAT>`。
4. 断开原连接，重新握手并刷新工具清单。验证统计、列表和核对时，请先确认对应工具都已选中。PAT 直连无需启动脚本，也不会跳转到本机 18763 端口。
5. 遗失或泄露时立即撤销。轮换会立即作废旧值，保留原权限和到期时间。退出门户不会撤销 PAT。需要恢复上游授权时，在「授权与活动」选择「重新授权」，成功后所有关联客户端都要重新握手。过期或已撤销的 PAT 必须重新创建。详见[门户操作与恢复条件](MCP-统一认证-M3-开发者门户.md)。

| 现象 | 排查方法 |
| --- | --- |
| 创建或轮换按钮不可用 | 确认门户未暂停签发、已验证本次数据身份且长期授权有效。登录超过 5 分钟请重新登录。创建时至少勾选一项工具和资源，并确认未达到 5 枚上限 |
| 401 或 `invalid_token` | 核对 Bearer 栏、到期时间、撤销和轮换记录。门户显示「需要重新授权」时先恢复委托。不要向令牌端点提交 PAT |
| 409 或签发响应丢失 | 刷新「我的令牌」，核对数量和版本。找不到明文时轮换或撤销对应记录，勿反复点创建 |
| 403 或工具缺失 | 检查账号状态、租户、绑定和令牌选择的工具。原生 OAuth 出现 `insufficient_scope` 时重新申请权限 |
| 更换令牌后旧会话返回 404 | 清除原连接的会话标识，重新初始化并刷新目录。不要在不同令牌之间复用会话 |
| 测试连接提示工具目录不一致 | 核对实际工具名和所选范围。上游被限流时，即使握手成功也可能缺项，等配额恢复后复查 |
| 429、502 或 503 | 429 时等限流窗口结束。502 或 503 时请管理员检查网关、身份服务和数据库，避免重复授权 |

## OAuth 自动发现

受保护资源元数据地址为 `https://mcp.example.invalid:30443/.well-known/oauth-protected-resource/mcp`。公开资源标识为带 `/mcp` 路径的完整地址。服务端只接受已登记的客户端与回调地址。

管理员已开启 [M4 自动发现](MCP-统一认证-M4-OAuth自动发现与客户端接入.md)时，支持原生 OAuth 的客户端可填写同一 `/mcp` 地址，使用管理员预登记的客户端编号和回调地址。发现地址来自匿名请求返回的 401。核对授权域与 HTTPS 站点后再登录。客户端还需支持下文的 Supabase 绑定流程。只会打开 OAuth 登录页、无法用同次登录完成绑定的客户端，请使用门户 PAT 或本机代理。

WorkBuddy 通过本机代理使用该模式时，在仓库根目录运行以下命令。默认登录脚本仍适用于尚未开启 M4 的环境。

```powershell
pwsh -NoProfile -File .\tools\workbuddy\Start-WorkBuddy.ps1 -Origin https://mcp.example.invalid:30443 -AutoDiscover
```

浏览器跳转到 `127.0.0.1:18763` 时保持终端打开。取消、超时或回调失败后，请从脚本发起全新登录。不要复制回调链接。看到 `insufficient_scope` 时核对所申请的工具权限，普通 403 需检查数据绑定与授权。PAT 直连无需启动代理。

## WorkBuddy 本机代理自动续期

**Windows x64 验收候选**。由维护人员运行 `./tools/GenericMcp.WorkBuddy/Publish.ps1` 构建自包含 ZIP。核对可信渠道给出的 ZIP 摘要后，解压到新目录，执行 `.\GenericMcp.WorkBuddy.exe --check-policy`。当前仅覆盖 `phase2-readonly-v1`，不混用其他发布包的清单。经批准的测试环境可执行 `.\GenericMcp.WorkBuddy.exe -Origin https://mcp.example.invalid:30443`，自动发现追加 `-AutoDiscover`。直接启动无需 Node、PowerShell 或共享 .NET 运行时。两个代理使用同一组端口，切换前先退出旧进程。常规用户继续使用下方已批准版本。

使用同一可信版本的本机脚本与[客户端清单](../catalog/releases/phase2-readonly-v1/workbuddy.json)，保留仓库目录结构及同目录下的 `manifest.json`。脚本按 `manifest.json` 中的 SHA-256 记录校验 `workbuddy.json`，请从可信发布包一并取得两个文件。

使用只支持固定 Bearer 的客户端时，可在同一台 Windows 电脑上运行本机连接工具。需要 PowerShell 7.4+、Node.js 24+ 和受信任的网关证书。先确认登录源站与当前部署一致。在仓库根目录执行以下命令，将示例源站替换为本页顶部 MCP 地址去掉 `/mcp` 后的部分。

```powershell
pwsh -NoProfile -File .\tools\workbuddy\Start-WorkBuddy.ps1 -Origin https://mcp.example.invalid:30443
```

1. 保持终端打开。在新浏览器窗口用业务用户登录。回到终端，按提示输入自己的 Supabase 邮箱和密码。已有同一登录会话时会复用绑定。
2. 在 WorkBuddy 选择 Streamable HTTP，地址填 `http://127.0.0.1:18764/mcp`，Bearer Token 栏粘贴终端显示的**本机令牌**，然后连接并刷新工具。它只适用于这台电脑的这个进程，不能填到远程 HTTPS 地址。远程直连使用 PAT 或有效的 Keycloak 访问令牌。
3. 本机程序只接受回环请求和本次生成的随机令牌，只转发下表列出的读工具。下一次请求到来时，如上游令牌剩余不超过 75 秒，会先用刷新令牌换取新令牌并重建上游 MCP 会话。并发请求共享同一次刷新。已建立会话的 POST 遇到上游 404 时，仅对代理允许的协议请求和 `retryOnSession404` 清单内的读工具重连重试一次。本机令牌失效或本地会话丢失时需要重新连接。遇到 403 不自动重试。
4. 关闭终端或按 Ctrl+C 停止本机连接。重新启动后需要替换 WorkBuddy 中的本机令牌。程序不保存密码或令牌文件。本机进程空闲 30 分钟或累计 8 小时后结束登录。刷新响应丢失或上游返回 401 时需重新启动脚本登录。关闭客户端不会自动注销浏览器单点登录。

## OAuth 首次登录和账号绑定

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
| Scope | 原生客户端只需基础读取时可请求 `openid generic.read`。订单核对还需 `order.check`、`pilot=enabled` 和数据权限。本机脚本默认按清单请求 `openid order.check`，依赖客户端默认授予 `generic.read`，自动发现模式显式加入 `generic.read` |
| Resource | 自动发现模式在授权、换票和刷新时都将 `resource` 设为 `https://mcp.example.invalid:30443/mcp` |
| Bearer | 使用响应中的 `access_token`。专用 Bearer 输入框只填令牌，手工设置 HTTP 头时写 `Authorization: Bearer <access_token>` |

## 绑定与退出

如果 MCP 客户端只提供 Bearer 输入框，先在可信的登录程序中完成绑定。以下是请求格式示例，字段值须由程序在内存中替换。凭据不得进入工具参数、聊天记录、脚本源码或日志。

```http
POST /pilot/link HTTP/1.1
Authorization: Bearer <access_token>
Content-Type: application/json

{"email":"<Supabase 邮箱>","password":"<Supabase 用户密码>"}
```

下文记录的开发环境启用 `RENEW_SESSIONS=true`，Keycloak 访问令牌有效期为 600 秒。其他环境以 `expires_in` 和部署配置为准。同一用户、客户端、资源和 `sid` 下的刷新令牌换发可复用绑定，换账号或换登录会话需要重新绑定。委托服务按需轮换 Supabase 用户凭据，会话状态保存在 PostgreSQL。空闲 30 分钟或该委托会话累计 8 小时后重新登录，身份撤销或上游提前过期也会终止访问。手动粘贴的 Keycloak 访问令牌到期后需要更换。希望长期直连时请使用 PAT。

| 遇到的情况 | 操作 |
| --- | --- |
| 绑定返回 409 | 先用同一登录尝试初始化。成功说明可复用已有会话。仍失败时核对账号、租户、绑定暂停及会话上限。确需重建本次会话时才执行 `DELETE /pilot/session`。本机脚本不会自动解绑或强制重验 |
| 退出当前会话 | 带原 Bearer 调用 `DELETE /pilot/session`，成功返回 204。另行退出客户端的 Keycloak 会话 |
| 移除账号关联 | 在仍有匹配会话时调用 `DELETE /pilot/link`。解绑会使该绑定的其他会话、长期授权及 PAT 一并失效。接口幂等，204 本身不能证明此前存在绑定 |
| 换租户或解除平台阻断后重新绑定仍冲突 | 确认仍是原 Keycloak 主体和原 Supabase 账号。重新登录，在绑定 JSON 中增加布尔字段 `"reverify": true` 并再次提交原账号的有效凭据。校验通过后事务性替换旧绑定、撤销旧会话及委托。不同账号不能借此接管旧绑定 |

## 验证只读访问

以下是冻结的八项只读目录。仅授权计数时，直接调用 `generic__count_orders` 即可。已选元数据工具时可先用 `generic__list_tables` 检查可见表。只授权元数据时，即使能查看表结构，`CanRead` 也可以为假。工具出现在目录中不保证一定有可见数据。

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

[WorkBuddy 模拟订单脚本](../tests/k3s/seed-workbuddy.sql)为指定的无租户只读测试账号补齐 36 个固定 ID，已有记录不覆盖。下表假设这些记录保持脚本原值、没有其他可见订单，且客户端已获准使用对应工具。若账号另有数据，请按夹具 ID 单独核对。禁止在生产数据库执行。

| 在 WorkBuddy 中发出的请求 | 预期结果 |
| --- | --- |
| 查询订单总数，并按状态统计 | 共 36 条，18 笔已支付、12 笔已创建、6 笔已取消。列表默认 20 条，请将 `limit` 设为 36 或分页 |
| 核对订单 `dec02401-b001-4000-8000-000000000001`，预期金额 `128.50`，状态 `paid` | `match` |
| 同一订单改为预期金额 `128.51` | `mismatch`，差异为 `amount` |
| 导出全部可见订单为 CSV | 表头和 36 行数据 |
| 用本机连接工具，保持窗口打开，约 11 分钟后再查询总数 | 无需换本机令牌，仍返回 36 |

订单核对至少给出状态或金额之一。状态为 `created`、`paid` 或 `cancelled`，金额使用非负十进制字符串，整数最多 10 位、小数最多 2 位。订单列表和 CSV 导出的上限均为 1000 条。

## 登录异常排查

- **浏览器显示 127.0.0.1 拒绝连接**　`18763` 只在本次授权期间接收浏览器回调，`18764` 是本机 MCP 连接端口。关闭旧回调页，在浏览器所在电脑重新启动登录工具，保持终端打开并在 10 分钟内登录。不要分享带授权码的回调链接。

- **401 或 403**　PAT 用户按上方个人令牌表排查。OAuth 用户先检查 Bearer 格式、到期时间和本次会话绑定。OAuth 令牌应由上表的签发者颁发，客户端为 `desktop` 或 M4 另行批准的原生客户端，受众包括完整 MCP 地址及 `exchange`。确认 `generic.read` 有效。仅第八个工具缺失时检查订单作用域和用户属性，重新登录并刷新目录。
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

## 开发环境部署记录与代码版本

开发 k3s 的接入记录以 [48fdc81](https://github.com/sugarst/Supabase-MCP/commit/48fdc81eec51cd62ee6c36ab614efef7ba8cb4c7) 应用镜像为基准，在 `supabase-mcp` 中启用 PAT 和 OAuth。业务登录域为 `mcp-pilot`，业务数据、身份状态及审计仍在 `supabase` 底座。图中为该只读环境的接入路径。实际镜像、开关和令牌寿命以目标环境为准。

当前主线已增加 [027 在途读取协调](migrations/027_delegation_reservations.sql)。管理员升级时按 [M4 切换顺序](MCP-统一认证-M4-OAuth自动发现与客户端接入.md)核对数据库和副本。仅更新客户端不需要执行数据库操作。

```mermaid
flowchart TB
    C["客户端"] -->|/mcp、/console/ 和 /pilot/link| E["supabase-mcp · mcp-entry"]
    C -->|/docs/| D["supabase-mcp · generic-mcp-docs"]
    E -->|业务登录| K["infra · Keycloak"]
    E --> A["supabase-mcp · delegation · .NET 10"]
    A -->|身份校验与离线授权| K
    A -->|身份验证| S["Supabase Auth"]
    A -->|共享会话| P["PostgreSQL"]
    A -->|内部短令牌| G["supabase-mcp · gateway"]
    G --> R["supabase-mcp · generic"]
    G --> O["supabase-mcp · order"]
    O -->|限定订单的内部委托| R
    R -->|PostgREST 与 RLS · 审计| P
```

业务审计按登记的服务、工作负载身份和工具白名单校验。排查时按本次 `traceId`、`callId` 和适用的 `operationId` 关联事件。请勿在工单、截图、聊天或配置仓库中粘贴令牌、授权码或密码。

参阅[入口实现](../src/GenericMcp.Delegation.Host/DelegationEndpoint.cs)、[会话与绑定](../src/GenericMcp.Delegation.Host/Delegation.cs)、[租户恢复迁移](migrations/017_binding_recovery.sql)、[隔离验收证据](第二阶段增强-功能闭环验收.md)和[旧版部署记录](第二阶段-k3s灰度验收.md)。旧单 Pod 的部署、遥测与回退命令不适用于当前集群。
