# Generated 目录

本目录存放**按表 CRUD 工具**（如 `list_orders` / `count_orders` / `export_orders_csv`），纳入版本管理，
`dotnet build` 即生效。

## 当前状态（2026-12-21 实测）

**本目录暂时为空**。外挂生成器评估结论见 `docs/外挂生成器评估.md`：现有工具都不产出 C# 代码，
且 mcp-maker 的产物存在两个架构级问题（会把 `mcp_exposed_tables` 白名单表也暴露成工具；
用单个 DB 连接直连、不透传用户 JWT，导致 RLS 失效或永远 0 行）。

第一阶段读场景由 `src/GenericMcp.Tools/` 的通用工具覆盖，无需按表生成：

| 工具 | 作用 |
| --- | --- |
| `list_tables` | 列出白名单表 + 注释 |
| `describe_table` | 查看列、类型、主键、注释 |
| `run_sql` | 只读 SQL（SELECT / WITH），RLS + 限流 + 审计 |
| `export_table_csv` | 单表导出 CSV（列/where/orderBy/limit） |

## 何时需要按表工具

表少、但 Agent 经常要查固定几张表时，按表固定命名的工具可以减少写 SQL 的步骤。模板参照 mcp-maker 的形态：

| 生成形态 | 说明 |
| --- | --- |
| `list_{table}` | 分页列表（limit/offset/排序/字段裁剪） |
| `count_{table}` | 计数 |
| `search_{table}` | 关键字搜索 |
| `export_{table}_csv` | 导出 CSV |

**落地要求（缺一不可）**：

1. **必须走 `ISqlExecutor`**：用户态 RLS 依赖 `mcp_run_sql` RPC 透传 JWT，禁止自行开 Npgsql 连接。
2. **表名必须过白名单**：`ISchemaIntrospector.DescribeTableAsync` 返回 null 就抛错。
3. **列名只能来自元数据**：不接受用户传入的任意标识符；过滤条件按 `ExportQueryBuilder` 的片段白名单校验。
4. **默认只读**：写工具（insert/update/delete）由 `Features:Crud:Write` 控制，默认关闭。
5. **统一经 `ToolGuard`**：限流 + 审计。
6. **命名统一 `generic__xxx`**（由 Envoy AI Gateway 按 backend 前缀路由）。

## 表数量阈值

- 表 ≤ 20 张：可以按表生成（`5N` 个工具，读 4 + 写 1）。
- 表 > 20 张：保持通用工具形态，把表名/字段当参数，避免工具目录膨胀导致 Agent 选择准确率下降。

## 参考（已实测的限制）

- `mcpify`（PyPI 0.1.4）：只能分析 Python 项目源码，无 `-l csharp`，已弃用。
- `mcpify`（crates.io 0.11.8）：输入 OpenAPI 规范，输出含 C#，需 Rust 工具链；待接入真实 PostgREST 后评估。
- `mcp-maker`（0.2.7）：能直连 Postgres，但产出 Python FastMCP 服务且不满足上述第 1/2 条。
- MCP Toolbox for Databases：配置式工具定义，可作为通用层参考。
