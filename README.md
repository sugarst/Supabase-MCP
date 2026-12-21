# GenericMcp — Supabase 数据面的通用 MCP 底座

依据 [`docs/通用MCP与定开MCP系统化落地方案.md`](docs/通用MCP与定开MCP系统化落地方案.md) 落地的**第一阶段**产物：
通用 MCP + 双模式鉴权 + 自研按表工具生成器（`Supabase.Postgrest` 强类型）+ MRTR 写操作确认。

目标形态：`1 个通用 MCP + 1 个网关（Envoy AI Gateway，第二阶段）+ N 个定开 MCP`。

## 当前状态（第一阶段）

| 能力 | 状态 |
| --- | --- |
| `.slnx` 解决方案（.NET 10） | ✅ `GenericMcp.slnx`（仓库根） |
| 双模式鉴权（Supabase Auth / Keycloak OIDC，JSON 配置互斥） | ✅ 已实现 |
| Schema 发现组（`list_tables` / `describe_table` / `list_views`） | ✅ 已实现 |
| 只读查询组（`run_sql`，SELECT-only 守卫） | ✅ 已实现 |
| 只读导出组（`export_table_csv`，RFC 4180 + 公式注入中和） | ✅ 已实现 |
| 限流 + 审计（`ToolGuard`：滑动窗口 + 并发上限 + 结构化审计） | ✅ 已实现 |
| Supabase 专属组（Storage / Functions / 用户目录） | ✅ 已实现 |
| 迁移 SQL（白名单 / 只读角色 / RLS / `mcp_run_sql`） | ✅ `docs/migrations/` |
| NuGet 打包（`GenericMcp.Core` 0.1.0 nupkg + snupkg + README） | ✅ `dotnet pack` 通过 |
| 按表只读工具（自研生成器 `tools/GenericMcp.Generator` → `Supabase.Postgrest` 强类型） | ✅ 已产出 `orders` 4 个工具（`list_` / `get_` / `count_` / `export_..._csv`） |
| 按表写工具 + MRTR 确认流（`insert_` / `update_` / `delete_`，`allow_write=true` 才生成，每次写需用户确认） | ✅ 已产出 `orders` 3 个写工具，HMAC 令牌绑定用户/工具/参数/租户 |
| 容器镜像（`Dockerfile` + `.dockerignore`，多阶段构建、非 root、端口 8080） | ✅ 已提供 |
| Envoy AI Gateway 接入 | ⏳ 第二阶段 |

编译与测试：**全解 0 警告 0 错误，147 个测试通过**（含 MRTR HTTP 集成测试）。

## 目录结构

```
GenericMcp.slnx                # .NET 10 XML 解决方案（不使用 .sln），位于仓库根
Dockerfile                     # Host 多阶段镜像构建（sdk:10.0 → aspnet:10.0，非 root，8080）
.dockerignore
src/
  GenericMcp.Host/             # ASP.NET Core 宿主，MapMcp("/mcp") 无状态
  GenericMcp.Core/             # 纯能力层，不依赖 MCP，可给定开 MCP 复用
    Auth/                      # 双模式鉴权抽象与两个 Provider
    Confirmation/              # MRTR 确认令牌服务（HMAC-SHA256，绑定用户/工具/参数/租户，一次性消费）
    SqlGuard.cs                # 只读 SQL 守卫
    SchemaIntrospector.cs      # information_schema + pg_description + 白名单/allow_write
    SqlExecutor.cs             # PostgREST RPC / Npgsql 只读两种实现
  GenericMcp.Tools/            # [McpServerToolType] 工具集
    PostgrestTableGateway.cs   # 强类型数据通道抽象（Supabase.Postgrest，per-user JWT → RLS，含 insert/update/delete）
    WriteToolExecutor.cs       # MRTR 写操作确认执行器（首轮 input_required → 校验确认与令牌 → 执行 + 审计）
    Generated/                 # 自研生成器产物（模型 + 按表读写工具，见该目录 README）
tests/
  GenericMcp.Tests/            # 含 ConfirmationServiceTests / WriteToolExecutorTests / MrtrHttpIntegrationTests
docs/
  migrations/                  # Supabase 迁移 SQL（按编号顺序执行）
  MRTR-写操作确认流程.md       # 写操作确认协议、令牌设计与验证方式
  通用MCP与定开MCP系统化落地方案.md
tools/
  GenericMcp.Generator/        # 自研代码生成器：读 schema 白名单 → 产出 Postgrest 模型与按表工具
```

## 快速开始

### 1. 执行数据库迁移

在 Supabase 上按顺序执行 `docs/migrations/`：

```
001_exposed_tables.sql     # 暴露白名单表 + 示例登记
002_readonly_role.sql      # 只读角色 mcp_readonly
003_rls_policies.sql        # RLS 策略（数据权限兜底）
004_run_sql_function.sql   # run_sql 的 RPC 入口（SECURITY INVOKER）
```

> `001` 中的 `orders` 表为示例，请按实际业务表调整 `002`–`004`。

### 2. 配置

编辑 `src/GenericMcp.Host/appsettings.json`（或用环境变量覆盖）：

```jsonc
{
  "Auth": {
    "Mode": "Supabase"        // Supabase | Keycloak —— 单值即互斥
  },
  "Supabase": {               // 数据面配置，两种模式都需要
    "Url": "https://<project-ref>.supabase.co",
    "AnonKey": "<anon-key>"   // 严禁使用 service_role
  },
  "Database": {
    "ReadOnlyConnectionString": "Host=...;Username=mcp_readonly;Ssl Mode=Require"
  },
  "Confirmation": {           // MRTR 写操作确认（Secret ≥ 32 字符，生产用环境变量 Confirmation__Secret 覆盖）
    "Secret": "<至少 32 字符的随机密钥>",
    "TtlSeconds": 180         // 确认令牌有效期，30–900 秒
  }
}
```

**切换身份源**：只改 `Auth:Mode`，无需改代码。启动时强校验，非法值或缺失对应配置节直接 fail-fast。

- `Mode=Supabase` → 需 `Auth:Supabase`（Issuer / JwksUrl）
- `Mode=Keycloak` → 需 `Auth:Keycloak`（Authority 必须含 `/realms/` 段）

### 3. 运行

仓库自带占位配置，**无需改任何东西即可启动并列出工具**（数据类工具需真实配置，见下方说明）。

```bash
# 还原 → 编译 → 测试
dotnet restore GenericMcp.slnx
dotnet build   GenericMcp.slnx
dotnet test    GenericMcp.slnx

# 启动：固定端口，并绕开 launchSettings 的浏览器弹窗
dotnet run --project src/GenericMcp.Host --no-launch-profile --urls http://localhost:5180
```

另开一个终端验证（Git Bash / cmd 可直接执行；PowerShell 请把 `curl` 换成 `curl.exe`）：

```bash
# 健康检查：返回当前 authMode 与功能组开关
curl -s http://localhost:5180/healthz
```

```json
{"status":"ok","authMode":"Supabase","features":{"crudRead":true,"crudWrite":false,"runSql":true,"exportCsv":true,"adminTools":false}}
```

```bash
# MCP 握手：无状态 HTTP 传输，无需 session id
curl -s -X POST http://localhost:5180/mcp -H "Content-Type: application/json" -H "Accept: application/json, text/event-stream" -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"probe","version":"1.0"}}}'
```

```json
{"result":{"protocolVersion":"2025-06-18","capabilities":{"logging":{},"tools":{}},"serverInfo":{"name":"GenericMcp.Host","version":"1.0.0.0"}},"id":1,"jsonrpc":"2.0"}
```

- 健康检查：`GET /healthz`
- MCP 端点：`POST /mcp`（无状态 HTTP 传输）
- 列出工具：把上面握手请求的 `method` 换成 `tools/list`

> **占位配置能做什么**：服务正常启动，`/healthz` 与 `tools/list` 均可用（16 个工具已注册，含生成的 `orders` 4 个只读 + 3 个写工具）。
> **占位配置不能做什么**：`list_tables` / `run_sql` / `list_orders` / `insert_orders` 等数据类工具需要填入真实 Supabase 凭据
> 并执行 `docs/migrations` 后才能访问数据；按表工具还要求请求携带用户 `Authorization: Bearer <JWT>`。
> **写工具额外要求**：`Features:Crud:Write=true`、表 `mcp_exposed_tables.allow_write=true`、客户端支持
> MCP `2026-07-28` 的 MRTR（`elicitation` form）；缺任一项都会明确拒绝（详见 `docs/MRTR-写操作确认流程.md`）。

### 4. Docker 运行

```bash
docker build -t generic-mcp:latest .

# 通过环境变量覆盖配置（不要把真实 key 写进镜像或提交到仓库）
# 也可用 --env-file .env（.env 不入库）
docker run --rm -p 8080:8080 \
  -e Supabase__Url="https://<ref>.supabase.co" \
  -e Supabase__AnonKey="<anon-key>" \
  -e Auth__Supabase__Issuer="https://<ref>.supabase.co/auth/v1" \
  -e Auth__Supabase__JwksUrl="https://<ref>.supabase.co/auth/v1/.well-known/jwks.json" \
  -e Auth__Supabase__AdminServiceRoleKey="<service-role-key>" \
  -e Database__ReadOnlyConnectionString="Host=<db-host>;Port=5432;Database=postgres;Username=mcp_readonly;Password=<password>;Ssl Mode=Require" \
  -e Confirmation__Secret="<至少 32 字符随机密钥>" \
  generic-mcp:latest

curl -s http://localhost:8080/healthz
```

镜像：构建阶段 `mcr.microsoft.com/dotnet/sdk:10.0`，运行阶段 `mcr.microsoft.com/dotnet/aspnet:10.0`；
以非 root 用户 `app` 运行，`ASPNETCORE_URLS=http://+:8080`，MCP 端点仍为 `/mcp`。

## 已注册工具（16 个）

| 工具 | 功能组 | 默认 |
| --- | --- | --- |
| `list_tables` / `describe_table` / `list_views` | Schema 发现 | 开 |
| `run_sql` | 只读查询（限流 + 审计 + SELECT-only） | 开 |
| `export_table_csv` | CSV 导出（限流 + 审计 + 列/条件白名单） | 开（`Features:ExportCsv`） |
| `list_orders` / `get_orders` / `count_orders` / `export_orders_csv` | 自研生成器产出的按表只读工具（`Supabase.Postgrest` 强类型，走用户 JWT） | 开（`Features:Crud:Read` / `Features:ExportCsv`） |
| `insert_orders` / `update_orders` / `delete_orders` | 自研生成器产出的按表写工具（**每次需 MRTR 用户确认**，表需 `allow_write=true`） | **关**（`Features:Crud:Write`） |
| `list_buckets` / `list_files` | Storage | 开 |
| `invoke_function` | Edge Functions | 开 |
| `auth_list_users` | 管理员 | **关**（`Features:AdminTools`） |

功能组开关位于 `Features` 配置节，默认只读。限流参数位于 `RateLimit` 配置节
（`PermitsPerMinute` 每用户每分钟、`MaxConcurrent` 全局并发，超出即拒、不排队）。

## 两种鉴权模式与 RLS

| | Supabase Auth | Keycloak OIDC |
| --- | --- | --- |
| 验签 | `Supabase.Gotrue` + JWKS | `Keycloak.Admin.Sdk.Protocols` / JwtBearer + KC JWKS |
| 数据面 | `Supabase.Postgrest` + 用户 JWT | 同左（数据面始终是 Supabase） |
| RLS | 原生生效 | **需前置配置**：Supabase 信任 KC JWKS + protocol mapper 注入 `role=authenticated` / `sub` / `tenant_id` |
| 管理工具 | `Supabase.Gotrue.AdminClient`（需 `AdminServiceRoleKey`） | `Keycloak.Admin.Sdk.KeycloakAdminClient`（client credentials） |

> 严禁用 `service_role` 绕过 RLS。`SupabaseOptions.Validate()` 会在启动时拒绝含 `service_role` 的 anon key。
>
> **官方包收口**：Host 仅引用 `Supabase` 组合包（不再引用未使用的 `Supabase.Extensions.DependencyInjection`）。
> 数据面客户端按用户 JWT 每请求构造，通过 `SupabaseOptions.HttpClient` 复用 `IHttpClientFactory` 命名客户端
> `mcp-supabase` 的连接池（管理侧走 `mcp-admin`）；`auth_list_users` 在 Supabase 模式走
> `Supabase.Gotrue.AdminClient.ListUsersAsync`，Keycloak 模式走 `Keycloak.Admin.Sdk`（`ClientCredentialsTokenProvider`
> + `KeycloakAdminClient.Users.GetUsersAsync`），两侧均无手写 Admin HTTP。

## 按表 CRUD 工具（自研生成器）

外挂生成器实测不可用（详见 [`docs/外挂生成器评估.md`](docs/外挂生成器评估.md)：mcpify（PyPI）无 `-l csharp`；
mcpify（crates.io）能出 C# 但输入是 OpenAPI、产出 3 个通用工具；mcp-maker 产出 Python 且无法透传 JWT / 绕过白名单）。
因此按表工具由 **`tools/GenericMcp.Generator` 自研生成**：

- 输入：数据库只读连接 + `mcp_exposed_tables` 白名单（永不暴露表清单本身）
- 输出：`src/GenericMcp.Tools/Generated/` 下的 `Models/{Table}Row.cs`（`BaseModel` + `[Table]` / `[Column]` / `[PropertyName]` / `[PrimaryKey]`）与 `{Table}Tools.cs`（`list_` / `get_` / `count_` / `export_..._csv`）
- 数据通道：`IPostgrestTableGateway`（接口在 Core 之外的 `GenericMcp.Tools`，实现 `SupabaseTableGateway` 在 Host），
  用 `Supabase.Postgrest` 的 `client.From<T>()` 走用户 JWT，RLS 在 PostgREST 侧原生生效
- 写工具（仅 `allow_write = true` 的表生成）：`insert_`（至少一个字段）、`update_` / `delete_`（仅单列主键表，`update_` 至少一个非主键字段）
- 默认只读：`Features:Crud:Write` 默认 `false`；开启后写工具每次调用仍必须经 **MRTR 用户确认**（首轮返回确认表单，用户确认后客户端重试执行；令牌绑定用户/工具/参数/租户并一次性消费）
- 统一治理：全部经 `ToolGuard`（限流 + 审计），`export_..._csv` 与写工具 `rateLimited: true`；写操作审计带 `ConfirmationId`

重新生成（表变更后）：

```bash
dotnet run --project tools/GenericMcp.Generator -- \
  --connection "Host=localhost;Database=postgres;Username=mcp_readonly;Password=..." \
  --output src/GenericMcp.Tools/Generated
```

可选参数：`--namespace`（默认 `GenericMcp.Tools.Generated`）、`--table a,b`（只生成指定表）；
连接串也可用环境变量 `MCP_SCHEMA_CONNECTION_STRING` 提供。生成后 `dotnet build GenericMcp.slnx` 即生效，
产物纳入代码评审；新增表流程见 [`docs/SOP-新增暴露表.md`](docs/SOP-新增暴露表.md)。

> 写工具完整流程、令牌设计、配置与客户端要求见 [`docs/MRTR-写操作确认流程.md`](docs/MRTR-写操作确认流程.md)。
> 本地演示写工具：`update public.mcp_exposed_tables set allow_write = true where table_name = 'orders';`，
> 重新生成后把 `Features:Crud:Write` 置 `true`，并用支持 MCP `2026-07-28` 的客户端调用。

## 文档

| 文档 | 内容 |
| --- | --- |
| [`docs/通用MCP与定开MCP系统化落地方案.md`](docs/通用MCP与定开MCP系统化落地方案.md) | 总体方案（v1.4） |
| [`docs/SOP-新增暴露表.md`](docs/SOP-新增暴露表.md) | 新增暴露表 SOP（含写权限/确认流）+ 常见问题排查 |
| [`docs/外挂生成器评估.md`](docs/外挂生成器评估.md) | mcpify / mcp-maker 实测结论与自研生成器决策 |
| [`docs/MRTR-写操作确认流程.md`](docs/MRTR-写操作确认流程.md) | 写操作确认流程、令牌设计、配置与验证方式 |

## 后续（第二阶段）

- Envoy AI Gateway v1.x：`MCPRoute` 聚合 + `toolSelector` 过滤 + `MCPRouteSecurityPolicy` CEL 工具级授权。
- 第一个定开 MCP，复用 `GenericMcp.Core` 与 `IAuthProvider`。
- OTel、审计落库（`IAuditSink` 替换为持久化实现）。
