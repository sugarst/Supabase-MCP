# MCP 统一入口的两种认证模式

每套部署固定一个用户身份源。Delegation 校验登录、管理会话、PAT 和业务票据。Gateway 只信任内部路由令牌。Generic MCP 使用 Supabase 用户令牌访问 PostgREST，数据库通过 RLS 隔离数据。业务 MCP 沿用现有 SDK、工作负载证明和 mTLS，凭短期票据兑换批准的只读调用。

| 项目 | Supabase Auth service | Keycloak |
|---|---|---|
| Delegation 的 `AUTH_MODE` | 默认或 `Supabase` | `Keycloak` |
| `runtime.authMode` | 默认或 `Supabase` | `Keycloak` |
| 常规发布的 `runtime.foundations` | 仅 `supabase` | `supabase` 和 `keycloak` |
| 入口 | Supabase 用户访问令牌或已开通的 MCP PAT | Keycloak OIDC 或已开通的 MCP PAT |
| 数据身份 | 同一 Supabase 账号，首次调用自动建立 MCP 会话 | 通过 `/link` 验证并绑定 Supabase 账号 |
| 会话校验 | JWKS、当前用户、数据库会话和平台撤权记录 | OIDC 内省、管理员事件和平台撤权记录 |
| Delegation 首次就绪 | 预热非对称 JWKS，确认 `native_ready` | 核验事件配置，读取管理员事件并完成首次对账 |
| 业务票据 | Delegation 专用签名，最长 45 秒 | Keycloak Token Exchange，最长 60 秒 |
| 浏览器门户 | Supabase 邮箱密码登录，独立授权会话 | 企业登录、账号绑定和离线授权 |
| 客户端接入 | 客户端自备用户令牌或 PAT | 按配置提供 OAuth 自动发现 |

两种模式均保留批准目录、工具范围、配额、逐工具审计、票据单次消费和兑换前撤权检查。失败时拒绝请求，不尝试另一个提供方。配置入口见 [Settings](../src/GenericMcp.Delegation.Host/Settings.cs)。Generic Host 的 `Auth:Mode` 控制数据令牌验证，在以上两条委托链路中均使用 `Supabase`。

两个模式均由 Delegation 在每个副本内独立确认活动目录和所需密钥。首次成功后，默认模式继续核验公钥缓存与会话函数。企业模式通常每轮结束后 15 秒再次对账，上次成功已满 60 秒时就绪失败。身份源就绪不能替代这些检查。异常定位与恢复见[冷启动治理方案第 4.5 节](Generic-MCP-数据库连接与K3s冷启动治理技术方案.md)。

## Supabase Auth service 接入

1. `AUTH_URL` 是供服务端使用的 HTTPS 地址，`SUPABASE_ISSUER` 须精确匹配用户令牌中的公开签发者。常规计划分别绑定内部 Service 和公开 `/auth/v1` 地址。自建隔离验收共用 `https://api/auth/v1`，未单独设置签发者时取 `AUTH_URL`。配置 `PUBLISHABLE_KEY`，开启非对称签发，检查 `/.well-known/jwks.json`、`/user`，门户及 PAT 续期还使用 `/token`。清单的 api 为内部服务，外部客户端通过已有 Supabase 登录入口获取用户令牌，或通过门户获取 PAT。
2. 在与 Supabase 相同的数据库安装平台基线。身份函数所有者须能读取 `auth.sessions` 的 id、user_id、created_at、not_after，以及 `auth.users` 的 id、banned_until、deleted_at。运行登录仅通过 `mcp_identity.apply_guarded` 执行固定查询，禁止直接授权其读取身份表。按照 [Supabase 会话说明](https://supabase.com/docs/guides/auth/sessions)，用签名令牌中的 session_id 和用户 ID 共同核对实时会话。管理操作采用会话创建时间，刷新令牌不会重置五分钟的重新认证窗口。
3. 由受信管理员维护 `app_metadata`。下面是订单示例，实际授权按目录裁剪。不要把权限写入用户可修改的 `user_metadata`。

```json
{
  "tenant_id": "示例租户",
  "mcp_scopes": "generic.read order.check offline_access",
  "mcp_pilot": true
}
```

`generic.read` 是必需入口权限。业务工具还要求 `mcp_pilot=true` 和目录中精确批准的工具范围。门户要求试点资格，PAT 离线授权额外要求 `offline_access`。这些字段属于本项目的约定。已签发令牌的 app_metadata 与实时值不一致时需刷新或重新登录。当前仅接受非匿名、受众和角色均为 `authenticated` 的用户会话，拒绝第三方 OAuth 客户端令牌、服务角色和错误签发方。

客户端负责刷新自己的访问令牌。`DELETE /session` 清除当前 MCP 会话和未完成票据，仍有效的用户令牌可再次建立 MCP 会话。彻底退出应在 Supabase Auth service 注销相应会话。

## 业务票据和个人授权

Supabase 模式有业务服务时，为 Delegation 单独准备至少 3072 位的 RSA 业务签名密钥，配置 `WORKLOAD_SIGNING_PEM`、`WORKLOAD_SIGNING_KID` 和独立 HTTPS 标识 `WORKLOAD_TOKEN_ISSUER`。常规发布自动将签发者设为 `<origin>/internal/workload`，隔离验收自行提供该值。所有副本使用同一组配置。与网关及用户签名密钥隔离。业务服务沿用以下三个字段，不接触签名私钥。

| 业务配置键 | Supabase 模式的值 |
|---|---|
| `Delegation__Issuer` | 与 WORKLOAD_TOKEN_ISSUER 完全一致 |
| `Delegation__JwksUrl` | 常规使用 `https://entry:8445/internal/workload/jwks`，隔离验收使用 `https://<公开主机名>:8445/internal/workload/jwks` |
| `Delegation__ExchangeClient` | `mcp-delegation` |

按需启用 `PORTAL_ENABLED`、`PAT_ISSUANCE_ENABLED`、`PAT_ACCEPT_ENABLED`。按现有要求配置 `PORTAL_ORIGIN`、`PAT_ENVIRONMENT` 和 `PAT_HMAC_KEY`，启用数据库 PAT 策略。原生门户使用邮箱密码登录。授权时再次验证同一账号，创建独立会话。长期委托仅持有该会话的密封凭据。管理 API 的 `authorization/start` 返回一次性 state，`authorization/complete` 提交 state、email、password，无需跳转及 code。不要配置 Keycloak 客户端、ISSUER、事件读取密钥或开启 OAUTH_DISCOVERY_ENABLED。

## Keycloak 及发布边界

- 已使用 Keycloak 的环境须显式选择该模式，沿用现有 OIDC 客户端、受众、事件、令牌交换、门户回调和 Supabase 数据绑定。参见[独立发布清单](../deploy/k3s/overlays/README.md)。Keycloak 登录仍需 Supabase 数据身份。常规计划的 `ISSUER` 为独立 Keycloak 的公开地址，`KEYCLOAK_BACKCHANNEL` 为内网 TLS 服务，两者必须指向同一 `/realms/<realm>`。浏览器登录与令牌签发者校验使用公开地址，内省、换票、事件读取及公钥获取走内网。
- 本次调整了[新库安装基线](migrations/platform/install.sql)中的身份函数和 PAT 结构。禁止对已有库重放安装脚本。已有环境采用新基线需另行安排独立环境验证与切换。切换身份源前停止流量并撤销旧会话、绑定及长期授权，核对原账号的唯一绑定。禁止根据相同邮箱合并身份或让两种模式混用同一批票据。
- 常规发布只管理 MCP 命名空间资源。业务服务通过 `workload-identity` 获得签发者、交换客户端和统一的内部公钥地址。Entry 在原生模式向 Delegation 获取公钥，在企业模式向 Keycloak 获取指定 realm 的公钥。隔离验收显式选择 `runtime.layout=IsolatedLab`，仅该布局自建 Supabase 和可选的 Keycloak。
- 离线检查覆盖 [HTTP 与签名](../tests/GenericMcp.Delegation.Tests/SupabaseTests.cs)、[身份状态](../tests/DatabaseChecks/identity-guard.sql)、[个人授权](../tests/DatabaseChecks/personal-tokens.sql)和[两种发布计划](../tests/architecture/Test-Projection.ps1)。首次上线分别核验真实用户登录、禁用与退出、令牌刷新、门户签发及撤销、跨租户拒绝、业务兑换和审计。切换时应确保业务镜像摘要一致，配置和信任关系按模式更新。
