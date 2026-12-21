# Generated 目录

本目录存放**外挂生成器**产出的按表 CRUD 工具代码，纳入版本管理，`dotnet build` 即生效。

## 为什么是外包生成

第一阶段不自研生成器（见方案 4.3）。理由：现成工具已能产出 C# 工程，
自研会拖慢"跑通"节奏。.NET 通用 MCP 只负责 **聚合 + 鉴权 + 工具筛选**。

## 生成方式（择一）

| 工具 | 命令 / 用法 | 说明 |
| --- | --- | --- |
| mcpify | `mcpify -l csharp` | 首选：语言一致，接入成本最低 |
| mcp-maker | `mcp-maker --consolidate-threshold 20` | 表多时自动切 3 通用工具模式 |
| MCP Toolbox for Databases | 配置式工具定义 | 作为通用层参考或外挂 |

## 约束（生成产物必须满足）

1. **只暴露白名单表**：生成前先按 `public.mcp_exposed_tables` 过滤 `exposed = true` 的表与列。
2. **描述取自 DB 注释**：`COMMENT ON TABLE/COLUMN` 即工具 docstring，生成后抽检。
3. **默认只读**：写工具（insert/update/delete）是否注册由 `Features:Crud:Write` 决定，默认关闭。
4. **命名空间前缀**：工具名统一 `generic__xxx`，由 Envoy AI Gateway 按 backend 前缀路由。
5. **数据访问走官方包**：统一注入 `IPostgrestGateway` 或 `ISqlExecutor`，不自拼 HTTP。

## 表数量阈值

- 表 ≤ 20 张：生成 `5N` 个按表工具（list/get/insert/update/delete）。
- 表 > 20 张：改用 3 个通用工具 `query_database` / `get_record` / `search_records`，
  把表名与字段当参数，避免工具目录膨胀导致 Agent 选择准确率下降。
