# GenericMcp.Core

通用 MCP 的核心能力库。**定开 MCP Server 直接引用本包即可复用下列能力，无需重复实现。**

## 提供的公共 API

| 命名空间 | 类型 | 说明 |
| --- | --- | --- |
| `GenericMcp.Core` | `SqlGuard` | 只读 SQL 守卫：剥离字面量与注释后做词法检查，拒绝写操作、多语句与危险函数调用 |
| `GenericMcp.Core` | `ISqlExecutor` / `PostgrestRpcSqlExecutor` / `NpgsqlReadOnlySqlExecutor` | 用户态只允许单表 SELECT 子集，走 `mcp_select_rows` 结构化 RPC 和 RLS。运维态执行器不在 Host 注册 |
| `GenericMcp.Core` | `ISchemaIntrospector` / `SchemaIntrospector` | Schema 发现：读 `information_schema` + `pg_description`，按 `mcp_exposed_tables` 白名单过滤 |
| `GenericMcp.Core` | `ToolGuard` | 工具调用统一包装：限流 + 审计，工具方法只写业务逻辑 |
| `GenericMcp.Core.Auth` | `IAuthProvider` / `SupabaseAuthProvider` / `KeycloakAuthProvider` | 双模式鉴权，`Auth:Mode` 单值枚举保证互斥 |
| `GenericMcp.Core.Auth` | `AuthenticatedPrincipal` / `ICurrentPrincipalAccessor` | 与身份源无关的统一身份主体 |
| `GenericMcp.Core.RateLimiting` | `IRateLimiter` / `ToolRateLimiter` | 按用户分区的滑动窗口限流 + 全局并发上限 |
| `GenericMcp.Core.Auditing` | `IAuditSink` / `IDurableAuditSink` / `AuditRecord` | 守卫记录调用、跟踪标识及分类结果。日志排除用户、参数、确认值与异常原文 |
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
        parameters: arg,
        rateLimited: true,
        action: innerCt => DoWorkAsync(arg, innerCt),
        ct);
```

0.3.0 起，守卫保留 parameters 入参以兼容旧代码，但不会传给审计接收端。ConfirmationId 改为 SHA-256 摘要。实现 IDurableAuditSink 时，带确认值的操作先写 intent，失败则阻止执行。结果投递失败只计入 mcp.audit.failures，需独立核对未闭合意图。自定义接收端必须对身份字段脱敏，禁止直接序列化整个 AuditRecord。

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
| `005_read_only_launch.sql` | 撤销旧版自由 SQL 执行权，收紧订单读取策略。新部署跳过 `004` |
| `optional/006_select_rows.sql` | 启用结构化查询的实例使用。保留调用者身份，限制查询对象与超时 |
| `optional/007_order_writes.sql` | 提供跨副本确认流水与订单写策略 |
| `009_tool_rbac.sql` | 统一 Host 开启扩展时在 006、007 后执行。按签发方与主体分配工具角色，订单写入与两个 RPC 要求专用登录身份和对应角色 |

新增暴露表的完整流程见 `docs/SOP-新增暴露表.md`。
