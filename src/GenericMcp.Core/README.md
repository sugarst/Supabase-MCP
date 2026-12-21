# GenericMcp.Core

通用 MCP 的核心能力库。**定开 MCP Server 直接引用本包即可复用下列能力，无需重复实现。**

## 提供的公共 API

| 命名空间 | 类型 | 说明 |
| --- | --- | --- |
| `GenericMcp.Core` | `SqlGuard` | 只读 SQL 守卫：剥离字面量与注释后做词法检查，拒绝写操作、多语句与危险函数调用 |
| `GenericMcp.Core` | `ISqlExecutor` / `PostgrestRpcSqlExecutor` / `NpgsqlReadOnlySqlExecutor` | 只读查询执行：用户态走 `mcp_run_sql` RPC（RLS 生效），运维态走只读角色 |
| `GenericMcp.Core` | `ISchemaIntrospector` / `SchemaIntrospector` | Schema 发现：读 `information_schema` + `pg_description`，按 `mcp_exposed_tables` 白名单过滤 |
| `GenericMcp.Core` | `ToolGuard` | 工具调用统一包装：限流 + 审计，工具方法只写业务逻辑 |
| `GenericMcp.Core.Auth` | `IAuthProvider` / `SupabaseAuthProvider` / `KeycloakAuthProvider` | 双模式鉴权，`Auth:Mode` 单值枚举保证互斥 |
| `GenericMcp.Core.Auth` | `AuthenticatedPrincipal` / `ICurrentPrincipalAccessor` | 与身份源无关的统一身份主体 |
| `GenericMcp.Core.RateLimiting` | `IRateLimiter` / `ToolRateLimiter` | 按用户分区的滑动窗口限流 + 全局并发上限 |
| `GenericMcp.Core.Auditing` | `IAuditSink` / `AuditRecord` / `LoggingAuditSink` | 工具调用审计：谁调了什么、参数摘要、耗时、成功与否 |
| `GenericMcp.Core.Csv` | `CsvWriter` / `JsonToCsv` / `ExportQueryBuilder` | CSV 导出：RFC 4180 转义、公式注入中和、导出 SQL 安全拼装 |

## 快速接入

```csharp
// 1) 配置绑定
services.Configure<AuthOptions>(config.GetSection(AuthOptions.SectionName));
services.Configure<DatabaseOptions>(config.GetSection(DatabaseOptions.SectionName));
services.Configure<RateLimitOptions>(config.GetSection(RateLimitOptions.SectionName));

// 2) 鉴权：按 Auth:Mode 条件注册唯一实现
services.AddSingleton<IAuthProvider, SupabaseAuthProvider>();   // 或 KeycloakAuthProvider

// 3) 能力层
services.AddSingleton<ISchemaIntrospector, SchemaIntrospector>();
services.AddSingleton<ISqlExecutor, PostgrestRpcSqlExecutor>();
services.AddSingleton<IAuditSink, LoggingAuditSink>();
services.AddSingleton<IRateLimiter, ToolRateLimiter>();
services.AddSingleton<ToolGuard>();
```

工具方法接入 `ToolGuard`：

```csharp
[McpServerTool]
public Task<string> MyTool(string arg, CancellationToken ct = default) =>
    guard.RunAsync(
        toolName: "my_tool",
        principal: await principalAccessor.GetRequiredAsync(ct),
        parameters: arg,
        rateLimited: true,
        action: innerCt => DoWorkAsync(arg, innerCt),
        ct);
```

## 依赖

`Npgsql`、`System.Threading.RateLimiting`、`Microsoft.IdentityModel.*`、`Microsoft.Extensions.*`。

**不依赖** `supabase` 组合包：PostgREST / Storage / Functions 访问通过 `IPostgrestGateway` /
`IStorageGateway` / `IFunctionsGateway` 抽象，具体实现由宿主项目提供。这样定开 MCP
可以只引用本包，不被 Realtime 等重量依赖拖累。

## 前置数据库对象

使用前需在目标库执行 `docs/migrations/` 下的脚本：

| 脚本 | 作用 |
| --- | --- |
| `001_exposed_tables.sql` | 暴露白名单表 `public.mcp_exposed_tables` |
| `002_readonly_role.sql` | 只读角色 `mcp_readonly`（仅用于 Schema 内省与运维态查询） |
| `003_rls_policies.sql` | RLS 策略示例（数据权限的最终兜底） |
| `004_run_sql_function.sql` | `mcp_run_sql` 函数（SECURITY INVOKER + 二次守卫 + 超时 + 行数上限） |

新增暴露表的完整流程见 `docs/SOP-新增暴露表.md`。
