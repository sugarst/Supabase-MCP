# GenericMcp — Supabase 数据面的通用 MCP 底座

依据 [`docs/通用MCP与定开MCP系统化落地方案.md`](docs/通用MCP与定开MCP系统化落地方案.md) 落地的**第一阶段**产物：
通用 MCP + 双模式鉴权 + 外包工具生成接入位。

目标形态：`1 个通用 MCP + 1 个网关（Envoy AI Gateway，第二阶段）+ N 个定开 MCP`。

## 当前状态（第一阶段）

| 能力 | 状态 |
| --- | --- |
| `.slnx` 解决方案（.NET 10） | ✅ `GenericMcp.slnx`（仓库根） |
| 双模式鉴权（Supabase Auth / Keycloak OIDC，JSON 配置互斥） | ✅ 已实现 |
| Schema 发现组（`list_tables` / `describe_table` / `list_views`） | ✅ 已实现 |
| 只读查询组（`run_sql`，SELECT-only 守卫） | ✅ 已实现 |
| Supabase 专属组（Storage / Functions / 用户目录） | ✅ 已实现 |
| 迁移 SQL（白名单 / 只读角色 / RLS / `mcp_run_sql`） | ✅ `docs/migrations/` |
| 按表 CRUD 工具 | ⏳ 外包生成器产出，落 `src/GenericMcp.Tools/Generated/` |
| Envoy AI Gateway 接入 | ⏳ 第二阶段 |

编译与测试：**全解 0 警告 0 错误，29 个测试通过**。

## 目录结构

```
GenericMcp.slnx                # .NET 10 XML 解决方案（不使用 .sln），位于仓库根
src/
  GenericMcp.Host/             # ASP.NET Core 宿主，MapMcp("/mcp") 无状态
  GenericMcp.Core/             # 纯能力层，不依赖 MCP，可给定开 MCP 复用
    Auth/                      # 双模式鉴权抽象与两个 Provider
    SqlGuard.cs                # 只读 SQL 守卫
    SchemaIntrospector.cs      # information_schema + pg_description + 白名单
    SqlExecutor.cs             # PostgREST RPC / Npgsql 只读两种实现
  GenericMcp.Tools/            # [McpServerToolType] 工具集
    Generated/                 # 外挂生成器产物（见该目录 README）
tests/
  GenericMcp.Tests/
docs/
  migrations/                  # Supabase 迁移 SQL（按编号顺序执行）
  通用MCP与定开MCP系统化落地方案.md
tools/                         # 外挂生成器配置（不属于解决方案）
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
{"status":"ok","authMode":"Supabase","features":{"crudRead":true,"crudWrite":false,"runSql":true,"adminTools":false}}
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

> **占位配置能做什么**：服务正常启动，`/healthz` 与 `tools/list` 均可用（8 个工具已注册）。
> **占位配置不能做什么**：`list_tables` / `run_sql` / `list_buckets` 等数据类工具需要填入真实 Supabase 凭据
> 并执行 `docs/migrations` 后才能访问数据。

## 已注册工具（8 个）

| 工具 | 功能组 | 默认 |
| --- | --- | --- |
| `list_tables` / `describe_table` / `list_views` | Schema 发现 | 开 |
| `run_sql` | 只读查询（限流 + 审计 + SELECT-only） | 开 |
| `list_buckets` / `list_files` | Storage | 开 |
| `invoke_function` | Edge Functions | 开 |
| `auth_list_users` | 管理员 | **关**（`Features:AdminTools`） |

功能组开关位于 `Features` 配置节，默认只读。

## 两种鉴权模式与 RLS

| | Supabase Auth | Keycloak OIDC |
| --- | --- | --- |
| 验签 | `Supabase.Gotrue` + JWKS | `Keycloak.Admin.Sdk.Protocols` / JwtBearer + KC JWKS |
| 数据面 | `Supabase.Postgrest` + 用户 JWT | 同左（数据面始终是 Supabase） |
| RLS | 原生生效 | **需前置配置**：Supabase 信任 KC JWKS + protocol mapper 注入 `role=authenticated` / `sub` / `tenant_id` |
| 管理工具 | Gotrue Admin API（需 `AdminServiceRoleKey`） | Keycloak Admin REST API（client credentials） |

> 严禁用 `service_role` 绕过 RLS。`SupabaseOptions.Validate()` 会在启动时拒绝含 `service_role` 的 anon key。

## 按表 CRUD 工具（外包生成）

第一阶段不自研生成器，用 `mcpify -l csharp` / `mcp-maker` / MCP Toolbox for Databases 产出，
落到 `src/GenericMcp.Tools/Generated/`，`dotnet build` 即生效。
约束见 [`Generated/README.md`](src/GenericMcp.Tools/Generated/README.md)。

## 后续（第二阶段）

- Envoy AI Gateway v1.x：`MCPRoute` 聚合 + `toolSelector` 过滤 + `MCPRouteSecurityPolicy` CEL 工具级授权。
- 第一个定开 MCP，复用 `GenericMcp.Core` 与 `IAuthProvider`。
- MRTR 确认流、OTel、审计日志。
