# GenericMcp.Core

当前包版本为 **0.6.0** (Apache-2.0)。供通用 Host 和独立定开服务复用身份验证、工具守卫、限流、审计契约、确认令牌和数据访问抽象。订单服务通过 NuGet 消费本包，只调用受限的通用工具，不直接访问业务库。

## 提供的公共 API

| 命名空间 | 类型 | 说明 |
| --- | --- | --- |
| `GenericMcp.Core` | `SqlGuard` | 只读 SQL 守卫：剥离字面量与注释后做词法检查，拒绝写操作、多语句与危险函数调用 |
| `GenericMcp.Core` | `ISqlExecutor` / `PostgrestRpcSqlExecutor` | 用户态只允许单表 SELECT 子集，走 `mcp_select_rows` 结构化 RPC 和 RLS。运维态执行器不在 Host 注册 |
| `GenericMcp.Core` | `ISchemaIntrospector` | Schema 发现：读 `information_schema` + `pg_description`，按 `mcp_exposed_tables` 白名单过滤 |
| `GenericMcp.Core` | `ToolGuard` | 工具调用统一包装：限流 + 审计，工具方法只写业务逻辑 |
| `GenericMcp.Core.Auth` | `IAuthProvider` / `SupabaseAuthProvider` / `KeycloakAuthProvider` | 由宿主按模式注册一个实现。Supabase 和 Keycloak 均使用 JWKS |
| `GenericMcp.Core.Auth` | `AuthenticatedPrincipal` / `ICurrentPrincipalAccessor` | 与身份源无关的统一身份主体 |
| `GenericMcp.Core.RateLimiting` | `IRateLimiter` / `ToolRateLimiter` | 按用户分区的滑动窗口限流 + 全局并发上限 |
| `GenericMcp.Core.Auditing` | `IAuditSink` / `IDurableAuditSink` / `AuditRecord` | 守卫记录调用、跟踪标识及分类结果。日志排除用户、参数、确认值与异常原文 |
| `GenericMcp.Core.Csv` | `CsvWriter` / `JsonToCsv` / `ExportQueryBuilder` | CSV 导出：RFC 4180 转义、公式注入中和、导出 SQL 安全拼装 |
| `GenericMcp.Core.Confirmation` | `IConfirmationService` / `ConfirmationService` | 确认令牌签发、绑定校验及进程内防重放。跨副本共享消费由扩展 Host 通过数据库 RPC 完成 |
| `GenericMcp.Core` | `IPostgrestGateway` / `IStorageGateway` / `IFunctionsGateway` / `IUserDirectory` | 数据和目录接口，宿主负责具体实现与授权 |

## 快速接入

以下为 Supabase JWKS 的依赖注入片段。示例假设宿主已配置日志，在启动时验证配置并实现 `IPostgrestGateway`。仅复用工具守卫时不需要注册数据库或 SQL 执行器。

```csharp
// 1) 配置绑定
services.Configure<AuthOptions>(config.GetSection(AuthOptions.SectionName));
services.Configure<DatabaseOptions>(config.GetSection(DatabaseOptions.SectionName));
services.Configure<RateLimitOptions>(config.GetSection(RateLimitOptions.SectionName));

// 2) 鉴权：按 Auth:Mode 条件注册唯一实现
services.AddSingleton<IAuthProvider, SupabaseAuthProvider>();   // 或 KeycloakAuthProvider

// 3) 能力层
// 仅平台端引用 GenericMcp.Tools 后注册 SchemaIntrospector。
// 使用执行器需先注册宿主的 IPostgrestGateway 实现、ISchemaIntrospector 与 DatabaseOptions。
services.AddSingleton<ISqlExecutor, PostgrestRpcSqlExecutor>();
services.AddSingleton<IAuditSink, LoggingAuditSink>();
services.AddSingleton<IRateLimiter, ToolRateLimiter>();
services.AddSingleton<ToolGuard>();
```

工具方法接入 `ToolGuard`：

```csharp
[McpServerTool]
public async Task<string> MyTool(string arg, CancellationToken ct = default) =>
    await guard.RunAsync(
        toolName: "my_tool",
        principal: await principalAccessor.GetRequiredAsync(ct),
        rateLimited: true,
        action: innerCt => DoWorkAsync(arg, innerCt),
        ct);
```

0.5.0 移除守卫的 `parameters` 入参、`AuditRecord.Parameters` 和摘要辅助方法。使用新包需重新编译，禁止向审计传入原始参数。`ConfirmationId` 保存 SHA-256 摘要。使用 `IDurableAuditSink` 时，带确认值的操作先写 `intent`，失败则阻止执行。结果投递失败会增加 `mcp.audit.failures` 并记录诊断信息，不改变业务返回值。需独立核对未闭合意图。自定义接收端必须对身份字段脱敏，禁止直接序列化整个 `AuditRecord`。

宿主可选择订阅名称同为 `GenericMcp.Core` 的 ActivitySource 与 Meter。工具 span 为 `mcp.tool`，耗时直方图 `mcp.tool.duration` 使用毫秒及 tool、outcome 两个维度。另有 `mcp.audit.failures` 计数器。OpenTelemetry 导出器、HTTP 监听、数据库审计实现和工具角色判定由宿主提供。

## 依赖

0.6.0 将 SchemaIntrospector、NpgsqlReadOnlySqlExecutor 和 Npgsql 驱动移至平台 GenericMcp.Tools。业务应用只消费契约、认证、守卫与限流能力。依赖包括 `System.Threading.RateLimiting`、`Microsoft.IdentityModel.*`、`Microsoft.Extensions.*`。

**不依赖** `supabase` 组合包：PostgREST / Storage / Functions 访问通过 `IPostgrestGateway` /
`IStorageGateway` / `IFunctionsGateway` 抽象，具体实现由宿主项目提供。这样定开 MCP
可以只引用本包，不被 Realtime 等重量依赖拖累。

## 前置数据库对象

仅消费本包不会自动迁移数据库。新平台以数据库所有者身份在空库执行 `docs/migrations/platform/install.sql`，按部署指南分离内省、委托、审计和管理角色。业务表、数据和写入扩展不在平台基线内。
