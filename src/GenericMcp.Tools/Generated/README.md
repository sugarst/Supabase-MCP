# Generated 目录

本目录存放**自研生成器 `tools/GenericMcp.Generator` 产出**的按表只读工具与对应 `Supabase.Postgrest` 模型，
纳入版本管理，`dotnet build` 即生效。

## 当前产物（示例表 `public.orders`）

```
Models/OrdersRow.cs   # BaseModel + [Table("orders")] / [Column] / [JsonPropertyName] / [PrimaryKey]
OrdersTools.cs        # list_orders / get_orders / count_orders / export_orders_csv
```

| 工具 | 说明 |
| --- | --- |
| `list_{table}` | 分页列表（`limit` 默认 20 上限 1000、`offset`，每列一个可空过滤参数，等值过滤） |
| `get_{table}` | 按单列主键取单条；无单列主键的表不生成 |
| `count_{table}` | 精确计数（`Constants.CountType.Exact`） |
| `export_{table}_csv` | 导出 CSV（`limit` 默认 1000 上限 10000，走 PostgREST 原生 `text/csv`，`rateLimited: true`） |

**不生成** `insert_` / `update_` / `delete_`：写场景待 MRTR 确认流设计，`Features:Crud:Write` 开启也不暴露写工具。

## 重新生成

```bash
dotnet run --project tools/GenericMcp.Generator -- \
  --connection "Host=localhost;Database=postgres;Username=mcp_readonly;Password=<pwd>" \
  --output src/GenericMcp.Tools/Generated
```

可选：`--namespace`（默认 `GenericMcp.Tools.Generated`）、`--table a,b`；连接串也可用环境变量
`MCP_SCHEMA_CONNECTION_STRING`。生成器只遍历 `mcp_exposed_tables` 白名单（`exposed = true`），
永不生成白名单表自身；表/列注释原样进入模型与工具的 XML 注释与 `[Description]`。

## 约束（修改生成器或手写产物时必须遵守）

1. **数据通道走 `IPostgrestTableGateway`**：`Supabase.Postgrest` 的 `client.From<T>()` + 用户 JWT，
   RLS 在 PostgREST 侧原生生效；禁止自行开 Npgsql 连接或使用 `service_role`。
2. **表名只能来自白名单**：生成器只读 `mcp_exposed_tables`；`export_*` 工具还会在运行时再次校验表是否存在。
3. **过滤参数类型化**：每列过滤参数用强类型可空参数（非字符串拼接），不存在 SQL 注入面。
4. **默认只读**：读取类工具检查 `Features:Crud:Read`，导出检查 `Features:ExportCsv`。
5. **统一经 `ToolGuard`**：限流 + 审计；导出工具 `rateLimited: true`。
6. **命名统一 `generic__xxx`**（由 Envoy AI Gateway 按 backend 前缀路由时再加前缀）。
7. **分页上限校验**：`limit` 必须在 `1..MaxLimit`，`offset >= 0`，越界抛 `ArgumentOutOfRangeException`。

## 生成器实现要点（已踩坑并加回归测试）

- 主键内省查 `pg_index` / `pg_attribute` / `pg_class` / `pg_namespace`，**不查** `information_schema.table_constraints`
  （只读角色下该视图返回空，导致 `get_` 工具被误跳过）。
- 生成文件头显式 `#nullable enable`（否则自动生成代码报 `CS8669`）。
- 模型用 `BaseModel` 子类 + 可无参构造（`Supabase.Postgrest` 的泛型约束）；表名来自 `[Table]`，
  用 `client.From<T>()` 而非 `From<T>(tableName)`。
- 列名/参数名去重并避开 `limit` / `offset` / `ct`。

## 表数量阈值

- 表 ≤ 20 张：按表生成（当前每表最多 4 个只读工具），Agent 体验最好。
- 表 > 20 张：保持通用工具形态（`list_tables` / `describe_table` / `run_sql` / `export_table_csv`），
  避免工具目录膨胀导致 Agent 选择准确率下降。
