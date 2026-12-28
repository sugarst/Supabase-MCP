# MCP 统一认证与开发者接入体验改造技术方案

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

> **版本与适用范围**　专项始于 [86c9990](https://github.com/sugarst/Supabase-MCP/tree/86c9990adda7aa34d1f6e497c71ebb8557fce78d)，M0～M4 随 [48fdc81](https://github.com/sugarst/Supabase-MCP/commit/48fdc81eec51cd62ee6c36ab614efef7ba8cb4c7) 合并。本文按 [main · 7e97355](https://github.com/sugarst/Supabase-MCP/tree/7e97355b8ba5ee39b9d8547c8248e650d956c083) 复核，包含后续的 027 迁移和并发刷新处理。开发 k3s 的接入记录与 WorkBuddy 操作见[登录与接入指南](access.md)。

**阅读顺序**　用户接入先看第 1 节，客户端开发看第 6、7 节，部署与回退看第 8 节。第 9 节将隔离验收与目标环境待验证项分开。代码支持的功能、默认开关和实际部署配置需要分别核对。

## 1. 立项与交付目标

[通用化改造六个阶段](Generic-MCP-业务解耦与统一工具登记授权技术方案.md)解决了工具如何登记、授权、接入、发布和退出。本专项解决开发者如何取得、使用、更新和撤销访问凭据。两项工作共用工具登记、身份绑定、权限计算和审计，不再维护一套按业务编写的客户端权限表。

**首个可交付结果**是让开发者在浏览器授权一次，创建一枚仅供 WorkBuddy 使用的个人访问令牌（Personal Access Token，PAT），将它填入原有 HTTPS `/mcp` 的 Bearer Token 栏。只要授权仍有效，Keycloak 访问令牌过期、委托副本重启或 MCP 会话重建，都无需重新复制 Keycloak 令牌。

| 使用者 | 推荐入口 | 用户需要维护什么 |
| --- | --- | --- |
| WorkBuddy 等固定 Bearer 客户端 | 同一个 `/mcp`，填个人 PAT | 每个客户端一枚，可单独撤销。到期或泄露时更换 |
| 支持浏览器授权的 MCP 客户端 | 同一个 `/mcp`，OAuth 授权码 + PKCE | 浏览器确认登录和授权，客户端管理自己的续期 |
| 尚未启用 PAT 的环境 | [现有本机代理](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/workbuddy/Start-WorkBuddy.ps1) | 保持进程运行，使用本机令牌连接 `127.0.0.1:18764` |
| 无人值守任务、其他服务 | 后续独立规划机器身份 | 禁止共用开发人员 PAT 或借用个人数据身份 |

**首版边界**为已冻结的 [八项只读工具](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/releases/phase2-readonly-v1/workbuddy.json)。保留原域名、端口、传输协议、OAuth 客户端和工具契约。不开启写入、SQL 执行、管理员代登录、任意客户端自注册或匿名入口。PAT 只能缩小当前用户可做的事情。新增业务仍按[业务接入与退出流程](Generic-MCP-独立业务接入与退出.md)发布。

### 1.1 使用者看到的流程

1. 打开同源 `/console/`，用具有 `pilot=enabled` 的业务账号登录。门户显示环境、身份短标识和绑定状态。新门户登录需要先验证本次 Supabase 数据会话，才能创建或轮换令牌。
2. 首次使用时先单独授权后台访问，回到门户后在 90 秒内再次验证同一数据账号。随后在「创建令牌」填写用途和有效天数，逐项勾选工具和资源。门户提示嵌套依赖及导出能力。
3. 签发成功后只展示一次完整 PAT。WorkBuddy 选 Streamable HTTP，URL 复制当前站点的 `/mcp`，Bearer 栏只粘贴纯 PAT。手工设置 HTTP 头时才使用 `Authorization: Bearer <PAT>`。门户提供连接测试与脱敏诊断，禁止把 PAT 拼到 URL、配置下载链接或文档示例。
4. 客户端握手后刷新目录。会话失效时重新 `initialize`。若门户提示需要重新授权，按第 4 节核对恢复条件。丢失明文只能轮换或撤销后新建。

有效期按整数天填写，范围 1～30 天，默认 7 天。工具默认不勾选，CSV 导出和业务核对分别选择。每份长期委托最多 5 枚未过期 PAT。**实际截止时间取申请期限与长期委托截止时间的较早者。** 上游会话仍可能提前失效。

## 2. 先分清四种状态

| 状态 | 当前代码事实 | 改造约束 |
| --- | --- | --- |
| Keycloak 用户登录 | [Identity.Inspect](../src/GenericMcp.Delegation.Host/Identity.cs) 内省访问令牌，核对签发方、客户端、资源及换票受众、`sub`、`sid`、`exp`、`generic.read`。主体键包含签发方、用户和 Supabase 认证源 | PAT 没有 Keycloak 声明。必须由已核验的用户授权还原身份，不能把 PAT 送去内省或自行填充声明 |
| Supabase 绑定与会话 | [Delegation.Link / Current](../src/GenericMcp.Delegation.Host/Delegation.cs) 与 [015](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/015_delegation_lifecycle.sql) 区分不可变绑定、登录会话及密封凭据。启用续期时会话最长 8 小时、空闲 30 分钟 | 保留的绑定不能直接读取数据。每次仍需真实用户访问令牌，核对账号和 `app_metadata.tenant_id` 派生的 actor |
| 工具授权及一次性票据 | [Issue / Redeem](../src/GenericMcp.Delegation.Host/Delegation.cs) 在签发和兑换时计算权限，工具调用票据最长 60 秒，受登录、会话及换票过期时间进一步限制 | PAT 不是内部票据。必须保留调用参数绑定、业务工作负载证明、实时复核与单次消费 |
| MCP 传输会话 | [委托入口](../src/GenericMcp.Delegation.Host/DelegationEndpoint.cs)转发 OAuth 的网关会话，PAT 则使用独立的 `mcp_s1_` 外部句柄。[本机代理](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/workbuddy/relay.mjs)还会维护自己的本地会话 | 会话 ID 不能代替认证。每次请求都带对应凭据，更换 PAT 后重新握手 |

[冻结路由](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/releases/phase2-readonly-v1/route.yaml)是基础模板。启用 M4 发现或配置独立网关签名时，须按[网关部署说明](MCP-统一认证-M4-OAuth自动发现与客户端接入.md)同步渲染内部 issuer、唯一受众与 JWKS。网关校验委托签发的内部令牌。[Identity.Exchange](../src/GenericMcp.Delegation.Host/Identity.cs)仍用真实用户访问令牌换取业务专属令牌。[Generic 能力端点](../src/GenericMcp.Host/CapabilityEndpoint.cs)使用 mTLS 认证的上下文和 Supabase 用户令牌。

**设计决定**是在 .NET 10 委托服务内解析 PAT，并通过用户事先授权的续期凭据获取短期身份。沿用 Keycloak 的签名、换票和 Supabase 的用户 RLS。避免延长所有桌面用户的访问令牌寿命，也不要求 Envoy、Generic 或每个业务服务新增 PAT 验证逻辑。若长期委托的可行性验证失败，保持现有 OAuth 和本机代理可用，暂停 PAT 放行。

## 3. 目标架构与信任边界

```mermaid
flowchart TD
    A["WorkBuddy · PAT"] --> C["mcp-entry · HTTPS /mcp"]
    B["OAuth 客户端 · Access Token"] --> C
    C --> D[".NET 10 委托服务 · 凭据识别"]
    P["开发者门户 · 浏览器登录"] --> M["管理 API · 本人验证与授权"]
    M --> S["PostgreSQL · 绑定、授权、PAT 与撤销"]
    D --> S
    D --> K["Keycloak · 内省、续期、换票"]
    D --> U["Supabase Auth · 用户与租户核验"]
    D --> F["统一权限决策与票据签发"]
    F -->|签名模式下使用内部短令牌| G["Envoy AI Gateway"]
    G --> H["通用工具票据"]
    G --> I["独立业务 MCP · 专属受众令牌"]
    H --> J["委托兑换 · mTLS 与单次消费"]
    I --> J
    J --> L["Generic MCP · 用户身份、列投影和审计"]
    L --> N["PostgREST 与 PostgreSQL RLS"]
```

图中管理 API、凭据识别和兑换是同一个委托服务的逻辑职责。能力查询另走现有专用 mTLS 接口。业务 MCP 只取得其受众的短令牌和受约束的嵌套读取能力，不接触 PAT 或 Supabase 用户凭据。

| 位置 | 调整内容 | 保留的约束 |
| --- | --- | --- |
| `mcp-entry` | 保留 `/mcp`、OAuth 绑定与退出路径，另开放门户资源、回调、列出的 `/console/ui/*` 操作和发现元数据，`/console/api/*` 保持内网隔离 | `/mcp` 保持 Streamable HTTP。转发认证挑战、MCP 协议头和 SSE，清除客户端传入的内部头 |
| [DelegationEndpoint](../src/GenericMcp.Delegation.Host/DelegationEndpoint.cs) | 在公开端口按路径和凭据类型分派，增加管理 API 的独立认证管线 | 内部 8080 兑换接口继续要求客户端证书。禁止从公网访问 |
| [Identity](../src/GenericMcp.Delegation.Host/Identity.cs)、[State](../src/GenericMcp.Delegation.Host/State.cs) | 分离桌面内省、受托用户内省、长期授权、密封存储和刷新租约 | 不放宽现有 `desktop` 校验，不把用户密码或长期凭据发往下游 |
| [ReleaseAuthorization](../src/GenericMcp.Delegation.Host/ReleasePolicy.cs)、[CatalogResponse](../src/GenericMcp.Delegation.Host/CatalogResponse.cs) | 在签发、目录过滤和兑换时加入 PAT 上限，分开直接调用和嵌套权限 | JSON、SSE、分页和缓存旧目录都服从相同约束 |
| [Generic 授权](../src/GenericMcp.Host/CatalogAuthorization.cs)与[业务宿主](../sdk/GenericMcp.Business.Hosting/WorkloadHost.cs) | 继续消费现有协议，补充跨认证方式契约测试 | Generic 复核资源和列投影，业务服务核验受众，数据访问始终受 RLS 限制 |

## 4. 长期委托怎样工作

### 4.1 为本人建立一份独立授权

每个环境使用独立身份库。一个绑定版本和目标 MCP 资源共用一份长期授权。各 PAT 的工具、资源、期限、短会话及撤销状态独立，共享 Keycloak 和 Supabase 两条刷新链。长期授权中断会影响其下所有 PAT。

1. **登录门户。** 机密客户端 `mcp-console` 通过授权码和 PKCE S256 登录。服务端验证回调、签名、签发方、受众、有效期、`state` 和 `nonce`，核对试点资格。门户会话仅供管理。
2. **确认数据身份。** 每次新门户登录在申请授权前先验证本人的数据账号。委托服务核对用户角色、账号及租户。恢复旧绑定需明确确认，不能按邮箱或显示名自动合并。
3. **授权后台访问。** [管理处理器](../src/GenericMcp.Delegation.Host/PersonalManagement.cs)为 `mcp-pat-agent` 发起独立授权码流程，请求 `openid offline_access` 和当前管理身份满足的业务规则 scope。须由客户端配置保证内省包含 `generic.read`。工具选择在签发时完成。回调后再次验证本人数据账号，要求受托主体和绑定的 actor 匹配，且两次 Supabase Auth service 登录的 `session_id` 不同。
4. **保存授权。** 在同一发布代次下取管理身份与受托身份的实时工具、资源交集。用本地事务保存两端独立密文、许可范围、策略摘要和 30 天截止时间。正常刷新不会顺延期限。外部登录不能随本地事务回滚，失败时不要假设上游会话已注销。
5. **签发与恢复。** 签发时复核策略和实时能力，所选范围须落在授权内。门户重新授权要求同一授权、绑定、actor 和策略摘要，且新范围覆盖全部未过期 PAT。成功后保留这些 PAT 的原期限和权限，删除短会话和映射，客户端重新握手。权限收缩先撤销超范围的 PAT。策略摘要变化则核实发布，撤销旧委托后重新建立并签发。

[Keycloak 离线访问](https://www.keycloak.org/docs/latest/server_admin/index.html#_offline-access)受目标域的空闲及最长会话设置约束。退出门户只结束本次门户登录和数据会话。单枚撤销只影响对应 PAT，撤销全部个人委托会删除该长期授权及其下所有 PAT。两种撤销都不代替上游注销。停用账号时先在平台阻断，再单独核实提供方的撤销结果。

**可行性门槛。** 在目标版本的 Keycloak 和 Supabase Auth 上验证离线刷新、同主体换票、服务端撤销、单会话策略和轮换行为。若新增 Supabase 会话会挤掉桌面登录，或 Keycloak 的离线授权无法满足禁用时效，停止扩大试点，保留已验证的交互式 OAuth。不得为通过测试而关闭全局会话限制或使用 `service_role` 代读用户数据。

**M0 实测带来的约束。** 仅在 Keycloak 停用后再启用账号，旧访问令牌和原 MCP 会话可以恢复读取。M1 要先在平台侧阻断主体，暂停绑定并清理旧会话、未用票据和长期授权。解除临时阻断后，必须完成本人重新验证，原版本保持失效。对绕过管理入口的上游变更验证事件丢失、乱序和快速启停。详见 [M0 撤权对照实验](MCP-统一认证-M0-隔离验证.md)。

### 4.2 一次 PAT 调用的完整路径

| 步骤 | 必须完成的判断 |
| --- | --- |
| 1. 识别 | `/mcp` 只接受一个有效的 `Authorization: Bearer` 头。`mcp_pat_` 属保留前缀，按显式版本解析。格式不符、未知版本、功能关闭或校验失败直接拒绝。其他值走既有 OAuth 校验。两条路径都禁止失败后换另一种认证尝试 |
| 2. 找到主体 | 校验 PAT 摘要及有效期，读取当前环境、资源、授权、不可变绑定与撤销状态。拒绝停用主体、悬挂绑定、跨环境凭据。先完成廉价校验和限流，再调用上游 |
| 3. 获取短身份 | 按需刷新双端凭据，内省受托令牌、核对 `offline_access` 和原主体，并通过 Supabase `/user` 核实身份。actor 不匹配时调用 `pat_suspend` 中断委托，清理相关短会话。其他校验失败同样拒绝本次请求 |
| 4. 计算权限 | 调用现有 `ReleaseAuthorization.Evaluate`，将发布清单、实时身份、Generic 能力与 PAT 范围求交。目录和直接调用都执行，禁用写入。签发时固定本次允许的工具、资源、参数及权限版本 |
| 5. 转发 | 独立签名时，网关的 `Authorization` 只携带面向内部受众、最长 45 秒的短令牌。未配置签名且关闭发现的旧模式使用对应的 Keycloak 用户令牌。Generic 沿用 `X-Generic-Grant`，业务工具经 `Identity.Exchange` 换取专属受众令牌。PAT 原文不进入网关、换票请求或密封票据 |
| 6. 兑换及读取 | 通过 mTLS 核对调用来源和工作负载证明，读取已签发票据，复核权限及版本，原子消费调用票据。向 Generic 传送真实 Supabase 用户访问令牌和绑定正文的只读限制。最终结果继续受表白名单、列投影和 RLS 限制 |
| 7. 返回 | 过滤 JSON 和 SSE 工具目录，复查受保护的成功响应。持续传输每 10 秒复核，失败后中止。发现元数据、认证挑战及管理响应禁缓存。业务审计按本次追踪号对账 |

[Identity](../src/GenericMcp.Delegation.Host/Identity.cs) 优先取 `azp`，缺失时取 `client_id`。外部入口接受 `WEB_CLIENT`，仅在开启发现时额外允许 `OAUTH_ADDITIONAL_CLIENTS`，额外客户端不能管理 PAT。门户登录和内部受托身份分别使用专用校验入口。各路径核对公开资源和交换客户端受众，排除业务受众，签名模式还排除内部网关受众。门户及受托访问令牌不可直接提交给公开 `/mcp`。

业务换票继续由机密客户端 `exchange` 执行。按 [Keycloak 标准换票规则](https://www.keycloak.org/securing-apps/token-exchange)核对请求客户端、允许的 scope 和受众映射。保留现有单一业务受众、同一 `sub`、`azp=exchange`、`jti` 及最长 60 秒且不超过上游剩余寿命的检查。以 `order__check_order` 为例，入口要求 `pilot=enabled` 与 `order.check`，交换结果的受众仅为 `order-mcp`。不把原始 PAT 当作 `subject_token`。

### 4.3 按权限分层，防止嵌套读取变成公开读取

平台从发布清单计算可用权限，按工具保存非空的资源集合，如 `public.orders`。直接调用按本次工具收窄资源，不能合并不同工具的资源扩大访问范围。委托绑定的是策略摘要。只要摘要不再匹配，旧委托就不能继续用于新请求，不能靠判断变更是否仅涉及说明文字来放行。

```text
用户可用上限 = 当前发布清单 ∩ Keycloak 用户权限 ∩ Generic 实时能力 ∩ 当前治理限制
PAT 可用上限 = 用户可用上限 ∩ 已同意的委托范围 ∩ 单枚 PAT 的授权快照
公开工具目录 = 网关返回的工具 ∩ 允许直接调用的工具
实际数据范围 = 已批准资源与列投影，再由 Supabase 用户身份执行 RLS
```

| 门户选择 | 对客户端公开 | 仅限服务内部 | 明确拒绝 |
| --- | --- | --- | --- |
| 元数据 | 三个元数据工具 | 只枚举获批表和视图 | 猜测其他表名读取结构、行数据和 CSV |
| 查询订单 | 选定的列表、单条、计数 | 仅 `public.orders` 的已发布列 | 未勾选的导出、业务核对、写入 |
| 仅订单核对 | `order__check_order` | 仅允许已登记的 Order 服务把本次 `orderId` 映射为 `generic__get_orders(id)` | 客户端直接调用 `generic__get_orders`、改 ID、加过滤条件、跨服务兑换 |
| 全部八项只读 | 七项 Generic 与一项 Order | 同样约束嵌套读取 | 新上线工具自动加入、任何写入或回执操作 |

**实现路径**　[TokenRight.Restrict](../src/GenericMcp.Delegation.Host/PersonalKeys.cs)按 PAT 快照收窄公开工具和资源。[Delegation.Issue](../src/GenericMcp.Delegation.Host/Delegation.cs)仅在本次业务调用的嵌套票据中加入业务工具及其批准的 Generic 目标。兑换时验证调用来源、规则版本、映射参数、会话和凭据代次，重新计算权限并与票据求交，最后检查 `live`。公开目录和直接调用不会因此获得底层读取权限。

元数据请求需单独计算可见资源。即使查询类工具全部取消，仍须按授权构造 `Resources`，不能通过附送行读取权限让 `list_tables` 返回数据。复用 [CatalogAuthorization.Restrict](../src/GenericMcp.Host/CatalogAuthorization.cs) 和 [CatalogGate](../src/GenericMcp.Host/CatalogGate.cs) 的约束。核对租户时区分允许无租户的历史个人数据与要求租户的资源，缺失租户不得扩大可见性。

### 4.4 MCP 会话与刷新

- 服务端为 PAT 创建有界的短运行会话，绑定环境、主体、绑定版本、授权 ID、PAT ID 和版本。与桌面 `LoginKey` 分域，保持原 30 分钟空闲、8 小时上限。会话过期时允许有效 PAT 依托仍有效的长期授权重新建立短会话，不复制旧会话的刷新令牌。
- PAT 初始化不带 `Mcp-Session-Id`，成功后使用 `mcp_s1_` 句柄。后续 POST、GET、DELETE 均要求匹配映射。每枚 PAT 最多 16 个映射，期限不超过 8 小时及 PAT 剩余寿命。DELETE 只删除本映射。PAT 不支持 `Last-Event-ID`，OAuth 可转发原上游会话头，但不能使用 PAT 句柄。
- 令牌即将过期时按需刷新，留出换票和请求时限。每条授权的两种凭据各有租约与代次，同一时刻整份授权最多一个刷新持有者。先短事务抢占，事务外调用提供方，再按租约、旧代次及授权状态条件更新。其他副本等待后重读。任一正在兑换的票据发现凭据代次改变就拒绝，不能沿用旧授权快照。
- 正常刷新时保持合法客户端连接。上游会话无法延续时按 [Streamable HTTP 会话约定](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports)返回 404，客户端重新握手。只在明确的只读清单内允许客户端重试一次，服务端不自动重放调用。401、403 和刷新结果不确定均不得循环重试。
- [Supabase 刷新令牌](https://supabase.com/docs/guides/auth/sessions)有轮换和重用检测。刷新请求发出后响应丢失、持有租约的副本退出或写回结果未知，均不得再次提交旧刷新令牌。将对应授权标记为需重新授权，清理关联短会话。另一端已轮换的凭据必须独立持久化，禁止用旧快照覆盖。

## 5. PAT 签发、存储与撤销

### 5.1 令牌格式和生命周期

[PersonalKeys](../src/GenericMcp.Delegation.Host/PersonalKeys.cs) 严格匹配 `mcp_pat_v1_<publicId>.<secret>`，总长 108 个字符。公开编号为 16 个随机字节的 32 位小写十六进制表示，秘密为 32 个随机字节的 64 位小写十六进制表示。公开编号仅用于定位。

- 仅创建或轮换成功时返回一次明文，管理响应设置 `Cache-Control: no-store`。服务端对版本、环境、资源和完整令牌组成的 JSON 数组计算 HMAC-SHA-256。数据库保存密钥标识与校验值，应用固定时间比较，未知编号同样执行校验。
- `PAT_HMAC_KEY` 与 `SEAL_KEY` 分开管理。新签发使用当前密钥，可用 `PAT_PREVIOUS_HMAC_KEY` 过渡。验证旧令牌不会重算并保存新校验值。退役前确认未过期令牌均已轮换、撤销或过期。缺少仍被引用的密钥会使启用个人授权的委托副本就绪检查失败。
- **创建与轮换**采用幂等请求 ID。轮换事务同时创建后继并撤销旧令牌，继承不超过原范围的权限。两次并发轮换只能成功一次。若响应丢失，重复请求只回告记录状态，用户通过门户撤销未取得明文的记录后重建。撤销接口重复调用成功且无额外副作用。
- **需要重新授权**是上游凭据状态。仅相同主体、原绑定版本、相同账号及租户重新验证，才可恢复尚未到期的 PAT。**过期、已经撤销、被轮换替代或因绑定更换而失效**的 PAT 永不恢复。扩大 PAT 范围必须重新签发。

### 5.2 PostgreSQL 增量设计

以下对象均位于私有模式 `mcp_identity`。身份与撤权见 [024](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/024_identity_guard.sql)，PAT 与刷新见 [025](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/025_personal_tokens.sql)，门户见 [026](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/026_portal_sessions.sql)，在途读取见 [027](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/027_delegation_reservations.sql)。

| 对象 | 关键数据与约束 |
| --- | --- |
| `guard_policy`、`principal_access`、`access_events` | 保存数据库开关、主体阻断、撤权截止时间与修订记录。`pat_enabled` 为真必须先有 `required` |
| `personal_authorizations` | `(binding_id, resource)` 唯一。记录环境、策略摘要、许可范围、两端密文、截止时间和中断标志 |
| `personal_refresh` | 每份授权按 `keycloak`、`supabase` 各有一行，记录代次、刷新租约及起始时间。凭据密文本身在授权表 |
| `personal_tokens` | `id` 即公开编号。记录所属授权、名称、密钥标识、校验值、`rights` 工具资源快照、版本、到期和最近使用时间。轮换删除旧行并产生新编号 |
| `personal_sessions`、`transport_links` | 前者关联 PAT 与短会话，后者按外部句柄摘要保存所属 PAT、密封的上游会话标识和到期时间 |
| `personal_challenges`、`portal_sessions` | 分别保存授权挑战及门户登录、回调状态。挑战绑定发起会话，回调只消费一次 |
| `personal_events` | 保存主体摘要、令牌及授权编号、操作、请求编号和时间。`(principal, request_id)` 唯一，创建和轮换按此去重。生命周期历史独立保留 |
| `read_reservations` | 保存读取登记编号、会话、凭据代次、首次争用和到期时间。仅协调刷新，不授予读取权限 |

PAT 短会话与 OAuth 登录合计遵守[每个绑定 16 个活动会话的上限](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/015_delegation_lifecycle.sql)。同一枚 PAT 的多个传输会话可共用一个短运行会话，传输句柄仍分别校验。创建前清理已失效会话，达到上限时提示用户清理，不挤掉独立桌面登录。凭据换代后按新代次更新或重建短会话，任何重建都不得延长 PAT 或用户同意的期限。

[Grant](../src/GenericMcp.Delegation.Host/State.cs) 绑定短会话、凭据代次、主体、登录键、工具、参数限制、策略摘要、权限快照、票据类型、可选治理代次和 PAT 编号。PAT 路径的 `Bearer` 是受托用户的短期访问令牌。兑换时按来源重新内省并验证授权。`tools/call` 的调用票据只能消费一次，不能把发现请求也当作一次业务消费。

**数据库访问**　[PostgresState](../src/GenericMcp.Delegation.Host/State.cs) 使用 `mcp_delegation_runtime` 可执行的受限函数。门户专属操作走 `portal`，其余操作按身份保护配置走 `apply_guarded` 或 `apply`。数据库强制保护后旧入口无法承接未保护流量。运行角色无权直读私有凭据表。维护角色定期执行 `cleanup()`，到期检查不依赖清理是否已运行。

### 5.3 并发与失效保证

1. **协调刷新。** `POST /mcp` 在签发前登记在途读取。OAuth 用 `reserve` 复核短会话和凭据代次，PAT 在 `pat_open` 中登记。同一 OAuth 会话或同一长期授权下任一 PAT 有有效登记时，对应刷新申请须等待。正常结束执行 `finish`，副本异常退出后最长阻塞刷新 25 秒。撤权无需等待登记过期。外部 HTTP 调用期间不持有数据库事务。
2. **处理争用。** Keycloak 剩余不超过 35 秒或 Supabase 剩余不超过 20 秒时触发 PAT 按需刷新。未取得租约的副本等待读取新状态，不调用提供方。已取得租约后结果不明则尝试中断授权。下次读取发现租约已超过 30 秒也会中断。用 [ConcurrentRefreshTests](../tests/GenericMcp.Delegation.Tests/ConcurrentRefreshTests.cs) 回归签发和刷新边界。
3. **落实撤权。** 单枚撤销删除相应令牌，整份撤销删除授权，级联清理关联短会话、票据和传输映射。主体阻断推进撤权时间及修订，暂停绑定。保留 [020 主体撤权](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/020_identity_upgrade.sql)和 [023 发布代次](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/023_catalog_governance.sql)的独立检查。工具调用按数据身份计配额，PAT 接入还按每枚令牌单独计量。
4. **界定时效。** 撤销提交后，新的签发、消费、刷新写回和最终校验不能沿用旧授权。已转发的操作可能完成。受保护的持续响应每 10 秒复核，失败后断流。此周期不含网络及提供方延迟。上游变更依赖内省和管理事件的可见性，平台阻断与提供方撤销需要分别确认。

## 6. 开发者门户与 API

### 6.1 页面与控制面

门户静态资源嵌入委托服务。登录后可查看连接信息，切换「我的令牌」「创建令牌」「授权与活动」。文档站只提供说明。浏览器通过 [DeveloperPortal](../src/GenericMcp.Delegation.Host/DeveloperPortal.cs) 访问同源 `/console/ui/*`。受控内网管理客户端另用 [M2 API](MCP-统一认证-M2-个人访问令牌.md)，不对外代理。两条路径共用签发和撤销事务，认证方式、回调和重新授权流程不同。

管理接口使用同源后端会话，Cookie 设置 `Secure`、`HttpOnly` 和适配授权码回调的 `SameSite`，禁止跨域读取。写操作校验 Origin 和防伪令牌，限制嵌入及脚本来源，回调校验一次性状态并清除地址栏参数。前端不把令牌写入 URL、Local Storage、埋点、错误报告或服务工作线程缓存。参见 [OWASP CSRF 指南](https://cheatsheetseries.owasp.org/cheatsheets/Cross-Site_Request_Forgery_Prevention_Cheat_Sheet.html)。

| 门户接口 | 输入与返回 | 限制 |
| --- | --- | --- |
| `GET /console/ui/me` | 当前身份、环境、绑定、授权、最近 8 条主体活动和防伪值 | 需试点身份。没有单枚令牌事件查询接口 |
| `POST /console/ui/bind` | 本人的 `email`、`password`，需要恢复时明确确认 `reverify` | 成功返回 204 |
| `GET /console/ui/capabilities` | 当前工具、资源、依赖与发布摘要 | 仅供预览，提交时重算 |
| `POST /console/ui/authorization/start` | 空对象，返回授权地址 | 回调固定，重新授权绑定原授权编号 |
| `POST /console/ui/authorization/complete` | 再次提交同一账号凭据，服务端取回一次性回调 | 成功返回 201，含授权编号、期限和工具 |
| `POST /console/ui/tokens` | 名称、有效天数、工具和资源、发布摘要 | 首次成功返回 201 和一次性明文 |
| `GET /console/ui/tokens` | 本人未过期令牌元数据数组，含中断标记 | 无分页游标 |
| `POST /console/ui/tokens/{id}/rotate` | 原版本，成功后产生新编号和明文 | 保留原权限和截止时间，旧版本冲突返回 409 |
| `DELETE /console/ui/tokens/{id}` | 撤销单枚 PAT | 本人有活动绑定时，对不存在或非本人的合法编号也返回 204 |
| `DELETE /console/ui/authorization` | 撤销整份个人委托及所有关联 PAT | 保留独立桌面会话 |
| `DELETE /console/ui/logout` | 退出本次门户登录 | 保留 PAT 和长期授权 |

绑定、能力预览、授权、创建和轮换均需开启签发且原登录时间在 5 分钟内。写操作要求同源 `Origin` 与 `X-Mcp-Csrf`。创建和轮换还需提供新的 `Idempotency-Key`（非零、带连字符的 UUID）。例如，只选择订单核对时，门户向 `POST /console/ui/tokens` 提交以下请求体，摘要取自本轮能力预览。

```json
{
  "name": "WorkBuddy 订单核对",
  "ttlDays": 7,
  "releaseDigest": "<approved-release-digest>",
  "tools": [
    { "name": "order__check_order", "resources": ["public.orders"] }
  ]
}
```

服务端从当前登录会话取得所有者，从清单推导操作及嵌套依赖。拒绝客户端指定主体、租户、内部票据或未声明字段。若预览后清单发生变化，返回 409 让用户重新确认。此例签发后，`tools/list` 只显示 `order__check_order`。

首版仅允许 PAT 访问 `/mcp`。门户 API、登录、绑定、换租户、注销和内部兑换均拒绝将 PAT 作为管理凭据。保留 `/pilot/link` 与 `/pilot/session` 的用户 OAuth 路径，明确区分删除当前登录会话和删除整个绑定。

### 6.2 错误与恢复体验

| 情况 | 当前入口行为 | 用户操作 |
| --- | --- | --- |
| 未提供 Bearer、重复认证头、PAT 无效或已撤销 | 401。启用发现时，`/mcp` 的匿名挑战包含元数据地址，有凭据的 401 附加 `invalid_token` | 核对认证方式和令牌状态 |
| 授权中断或身份变化 | 首次发现不一致时可能为 403。已中断或过期的长期授权在后续 PAT 查找时返回 401 | 到门户核对实际状态，按恢复条件处理 |
| 工具、资源、绑定或租户不允许 | 403。发现模式下仅可申请的 OAuth 缺权场景提示 `insufficient_scope` | 核对身份和权限，不循环刷新 |
| PAT 传输句柄缺失、无效或混用 | 404。PAT 携带 `Last-Event-ID` 或多个会话头为 400 | 去掉旧句柄重新初始化 |
| 管理输入错误或状态冲突 | 输入格式错误通常为 400，数量上限、签发摘要不符或轮换版本冲突为 409 | 刷新列表或重新预览，避免重复签发 |
| 限流或依赖失败 | 配额不足 429，签名模式下网关 401 映射为 502，依赖不可用或争用超时可返回 503 | 等待配额恢复或排查服务，不重放结果不明的请求 |

业务结果仍按工具契约解释。RLS 不可见的订单不能用来推断其他用户是否拥有该记录。发现开启时，外部 OAuth 内省返回非活动、签发方或受众不符、访问令牌过期等返回 401。关闭发现时这些检查沿用 403。状态码取决于失败环节，客户端应结合挑战和门户状态处理。

## 7. OAuth 客户端接入与协议演进

现有 `desktop` 客户端可继续通过 PKCE 登录。`18763` 是本机临时回调端口，`18764` 是可选本机代理端口。PAT 直连与门户登录均不依赖这两个端口。首次使用原生 OAuth 客户端时仍需完成数据身份绑定，单独取得 Keycloak 访问令牌不能自动推导 Supabase 用户。

M4 按 [MCP 2025-11-25 授权规范](https://modelcontextprotocol.io/specification/2025-11-25/basic/authorization)单独验收原生 OAuth，保留 PAT 作为固定 Bearer 客户端的产品扩展。

1. `OAUTH_DISCOVERY_ENABLED` 默认关闭。开启后，公开入口提供 `GET /.well-known/oauth-protected-resource/mcp`。按照 [RFC 9728](https://www.rfc-editor.org/rfc/rfc9728.html)返回规范化的 HTTPS `resource`、可信 `authorization_servers` 和可申请的 scope。401 的 `WWW-Authenticate` 指向该元数据，权限不足时按需提示可申请的 scope。保留 Keycloak 的 OIDC 发现端点。单有内部 Envoy 元数据配置不能证明公网自动发现已可用。
2. 客户端使用预登记的回调地址和授权码 + PKCE S256，在授权和令牌请求中传入与公开 `/mcp` 一致的 [RFC 8707 资源标识](https://www.rfc-editor.org/rfc/rfc8707.html)。核对目标 Keycloak 版本能否生成所需受众、处理刷新及恢复授权。先用受控客户端清单，新增客户端需单独审批。禁用密码模式获取 Keycloak 用户令牌和管理员模拟用户。
3. 未配置独立签名的历史部署由 Envoy 校验外部 OAuth 用户访问令牌。M4 启用发现时强制签发面向内部网关专属受众的短令牌，另行验证签发、JWKS、scope、`sub`、授权声明和路由。业务 MCP 继续使用各自的专属受众令牌，Generic 只接受 Supabase 用户身份。拒绝将外部令牌原样传给独立下游服务。未通过这项验证，不宣称符合完整原生 OAuth 规范。
4. 与 PAT 共用授权和审计，但分别测试发现、登录取消、过期响应、权限不足挑战和客户端重连。刷新令牌按 [OAuth 安全最佳实践 RFC 9700](https://www.rfc-editor.org/rfc/rfc9700.html)管理，避免让多个客户端共同持有同一轮换链。

## 8. k3s 交付、审计和回退

### 8.1 环境与迁移

| 命名空间 | 部署职责与核对项 |
| --- | --- |
| `supabase-mcp` | 复用入口、委托、网关、Generic 和业务服务。增加门户静态资源、同源控制面路由、版本化密钥挂载和过期清理。门户前端不持有数据库连接或 Keycloak 机密 |
| `supabase` | 复用 PostgreSQL、Supabase Auth 和既有数据。新增私有授权表与受限函数，继续隔离数据和控制面角色，不开放新的公网端口 |
| `infra` | 在现有 Keycloak 业务域配置门户、受托用户客户端及回调、离线授权、受众映射和换票限制 |
| `gateway-system` | 保留共享 HTTPS 监听器、域名和证书。只增加约定路由，核对 Traefik 监听范围及 HTTPRoute 状态，防止 Helm 升级覆盖 |

仓库使用占位域名，实际源站从部署配置读取，不能信任任意来访 Host 生成回调或资源地址。门户与委托只允许必要的网络连接。浏览器无法直达数据库、内部换票、密钥或 Generic 能力端点。

**升级顺序**

1. 读取实际安装记录和环境状态，区分启用 `enforce` 的固定目录与已有 `catalog_heads` 的版本化治理。先前开发环境迁移验收使用前者。上线前重新核实，不能从 Git 版本推断库版本。
2. 空库直接执行[平台安装脚本](migrations/platform/install.sql)，已包含 027。旧库先备份并演练恢复。完成 020、021 的旧库按[数据库基线](Generic-MCP-数据库基线与写入扩展.md)依次补齐缺少的 022～027，各一次。已到 026 的库仅执行 `psql -X -v ON_ERROR_STOP=1 -f docs/migrations/027_delegation_reservations.sql`。不要重放初始化或自动激活目录。
3. 排空旧签发实例与在途请求，再放行新版委托，避免混合不登记在途读取的旧程序。先验证受保护 OAuth 与网关验签，再由 DBA 确认 `guard_policy.required=true`，随后启用 `pat_enabled` 和相应应用开关。已启用保护的库不得重置。每个副本分别验证 `GET /healthz` 返回 204，并做真实令牌及撤销检查。
4. 初期仅在 `enforce`、只读和凭据检查均通过时开放 PAT。固定目录按审批摘要校验。已激活治理的环境必须携带合法环境、策略、投影和代次，继续执行 [023](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/023_catalog_governance.sql) 的串行核对。两种状态分别验收，严禁运行时退回较宽松路径。
5. 按测试主体灰度，核对真实应用镜像摘要、端点、双副本、回调、数据库留存和外部调用。最终使用 WorkBuddy 直接连接原地址，关闭本机代理复测。通过后才扩大用户范围。

### 8.2 审计、观察与故障处理

- `personal_events` 记录长期授权、续授权、签发、轮换、撤销及刷新等已执行的生命周期事件。主体阻断和解除查看 `access_events`。拒绝请求还需结合委托响应及遥测检查，不能假设每个拒绝都有一条生命周期记录。
- 由入口生成可信追踪上下文。用本次 `traceId`、不同 `callId` 和脱敏凭据引用对账。业务核对在启用能力查询的配置下预期包含能力检查、Generic 读取和业务核对三个结果。对拒绝请求断言没有后续成功读取。不能依赖全部历史记录数量。
- 观测 `mcp.delegation.duration`、`mcp.delegation.reconciliation.failures` 和 `mcp.portal.callback.failures`。撤销时延和清理积压需在部署侧独立测量。代理、日志、遥测及测试附件不得包含令牌、授权码、口令、完整请求头或业务数据。指标标签不得含用户或令牌编号。
- `PAT_ISSUANCE_ENABLED` 控制新增、轮换和授权，`PAT_ACCEPT_ENABLED` 控制数据面，`PORTAL_ENABLED` 控制门户。任一开启都要求完整个人授权配置和数据库强制保护。数据库 `pat_enabled=false` 可紧急阻断，仍保留受控查询和撤销能力。重新打开前先撤销泄露凭据。

### 8.3 回退演练

按故障范围回退。仅门户异常时撤下门户路由并关闭门户开关，已有 PAT 仍有效。仅发现异常时关闭发现，保留完整网关签名和配对验签配置，额外客户端将停止工作。PAT 紧急停止按 [M2](MCP-统一认证-M2-个人访问令牌.md) 先阻断数据库，再停用应用接收及签发，保留必要的受控撤销通道。复验桌面 OAuth 与数据隔离。回退程序前排空新版，保留 027、强制保护、撤权历史和密钥。已启用治理的环境按[发布治理流程](Generic-MCP-交付与治理.md)以更高修订恢复。

## 9. 实施里程碑与验收

M0 的对照实验确定了持久撤权要求。M1～M4 已完成各自的隔离验收并合并。开发 k3s 的接入记录见[登录与接入指南](access.md)。下表区分阶段交付与仍需在目标环境复核的事项。

| 里程碑 | 工作包 | 退出条件 |
| --- | --- | --- |
| [M0 可行性验证](MCP-统一认证-M0-隔离验证.md)（有条件通过） | 在隔离 k3s 验证 Keycloak 受托客户端、Supabase 独立会话、身份映射、换票、撤回授权和网关目录 | 同一测试用户完成一次短令牌过期后的真实读取与业务核对。证明没有挤掉桌面登录，记录上游撤权的最长实测滞后和接受标准 |
| [M1 统一认证与状态](MCP-统一认证-M1-身份状态与撤权.md)（隔离验证） | 提取认证上下文，补充密封存储、数据库受限函数、主体阻断、开关与生命周期测试 | 关闭 PAT 时原 OAuth 契约零差异。空库、在用旧库、版本化治理库三条升级路径均有证据 |
| [M2 PAT 只读调用](MCP-统一认证-M2-个人访问令牌.md)（隔离验证） | 实现签发、校验、轮换、撤销、按需续期、权限交集、嵌套约束与跨副本会话 | API 完成全部八项正向和最小权限反向测试。刷新中断、撤销竞争、租户切换均能收敛 |
| [M3 开发者门户与试点](MCP-统一认证-M3-开发者门户.md)（隔离验证） | 门户、自助重新授权、连接诊断、同源部署与回退演练 | Chrome 与协议客户端验证签发、跨短令牌到期、重新授权、撤销和门户退出。真实 WorkBuddy 直连另按 A10 留证 |
| [M4 原生 OAuth 互通](MCP-统一认证-M4-OAuth自动发现与客户端接入.md)（隔离验证） | 公开发现、资源标识、受众隔离、挑战响应及不同客户端互通 | 至少一个原生 OAuth 客户端完成自动发现、登录、续期和退出。固定 Bearer 客户端无回归 |

### 9.1 必须留存的验收证据

下表是目标环境验收清单。历史测试的版本、工具集、数量与限制以各阶段记录为准。不得将模拟故障写成真实断网，将强制短会话过期写成连续运行 8 小时，或将浏览器协议测试写成 WorkBuddy 桌面实测。

| 编号 | 验证场景 | 通过标准 |
| --- | --- | --- |
| A01 基线 | OAuth 普通用户和获批业务用户分别握手，PAT 关闭再启用 | 基准身份分别可见 7 和 8 项，原有 scope、参数、注解和返回结构无漂移 |
| A02 固定令牌 | 同一枚 PAT 跨 Keycloak 短令牌到期、Supabase 刷新、短会话空闲及绝对时限，再重启一个委托副本 | 无需复制新的 Keycloak 令牌。客户端必要时重握手。仍受本人权限和相同 RLS 限制 |
| A03 工具矩阵 | 逐项调用表、视图、结构、订单列表、单条、计数、CSV、业务核对 | 用[只读测试夹具](../tests/k3s/seed-workbuddy.sql)的隔离副本验证 36 行、金额 35,072.17、CSV 一致、匹配与不匹配。不得向已有业务表重复灌数 |
| A04 最小权限 | 仅元数据、仅计数、仅核对、无 CSV、全八项共五组 PAT | 每组核对所有分页、JSON 与 SSE 目录及直接调用。仅核对可读指定依赖，直接 get、改 ID、缓存旧工具和写入均拒绝 |
| A05 身份隔离 | 同租户不同账号、不同租户、缺租户、换租户后重新验证、解绑、禁用、跨 PAT 复用会话 | 不返回越权行或字段。绑定变化使旧 PAT、票据和会话失效。旧 PAT 不随重新绑定复活 |
| A06 生命周期 | 并发创建、轮换响应丢失、过期、单枚和全部撤销、门户登出 | 明文只展示一次。单枚撤销不影响其他合法 PAT，全部撤销也不误删独立桌面会话 |
| A07 并发边界 | 跨副本并行刷新、进程在刷新期间退出、撤销与签发或兑换竞争、重复消费同一调用票据 | 同一份授权最多一个刷新持有者，每端独立推进代次。丢失响应不复用旧令牌。单次消费仅一个成功。撤销提交后无新的成功授权 |
| A08 故障与恢复 | 数据库、Keycloak、Supabase Auth、能力查询中断，缺少旧密钥，策略副本过期 | 拒绝未核验请求，故障恢复或本人重新授权后可用。旧刷新结果不能复活已撤销权限 |
| A09 追踪与隐私 | 每次核对关联独立追踪号、调用号和认证事件，检查日志、代理、页面、错误和测试报告 | 成功链路逐笔可追溯，拒绝请求无额外成功读取，凭据扫描零泄漏 |
| A10 真实客户端 | 用 WorkBuddy 直连、原本机代理、原 OAuth 客户端分别验证，再执行 PAT 紧急关闭及回退 | 同一公开 URL 可继续使用 OAuth。PAT 停止，网关和业务服务不接受 PAT 原文，数据、绑定及审计保留 |
| A11 在途读取与刷新 | 核对 027 的就绪前置条件、OAuth 同会话及同授权多 PAT 的并发读取与刷新，覆盖正常结束和副本异常退出 | 旧代次不得签发，正常结束释放登记，遗留登记到期后不再阻塞刷新。撤权不等待登记，旧凭据不能借机恢复 |

自动化扩展到[委托契约测试](../tests/GenericMcp.Delegation.Tests)、[Generic 测试](../tests/GenericMcp.Tests)、[真实 PostgreSQL 检查](../tests/DatabaseChecks)和[本机代理测试](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/k3s/workbuddy.test.mjs)。CI 使用合成身份与可控时钟覆盖时间边界，隔离 k3s 使用实际提供方和真实到期事件复核关键路径。每次记录提交、镜像摘要、发布摘要、认证方式、预期与实测、失败原因及脱敏证据。没有执行的项目标记待验。

### 9.2 上线前的评审决策

1. 确认试点主体、资源及工具范围，评估同一长期授权下多枚 PAT 一同暂停的影响。实际限制为每份授权最多 5 枚未过期令牌、默认 7 天、最长 30 天。CSV 需要单独授权。
2. 核对事件保留、可靠性、受信任登录时间、同秒拒绝、平台阻断与恢复。单独记录上游直接撤权的可接受时限与实测结果。
3. 复核目标域离线授权、Supabase Auth service 独立会话、刷新轮换、上游注销和旧密钥退役。不能用 [M0](MCP-统一认证-M0-隔离验证.md) 的短期验证替代。
4. 确认固定目录或治理目录的发布摘要、环境与代次。记录数据库迁移、各副本镜像和就绪状态，完成 A10、A11 后再扩大试点。

后续业务 MCP 按统一清单登记、授权和发布。新增业务工具不会自动写入既有 PAT，新增客户端也不会自动获得管理权限。
