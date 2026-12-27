# Generic MCP 只读工具契约与差异检查

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

本页对应[业务解耦技术方案](Generic-MCP-业务解耦与统一工具登记授权技术方案.md)的第一个实施步骤。基线来自 [PR #7 合并提交](https://github.com/sugarst/Supabase-MCP/commit/b740e5be8741182807e1ee5c8f98fc08d927ce8e)。冻结版本为 `phase2-readonly-v1`，适用于第二阶段开发环境的只读入口。

**变更工具前先检查 [统一登记清单](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/phase2-readonly.json)。** 清单给开发者和 CI 提供可审查的预期值。线上仍由各服务和网关独立执行原有授权。修改清单不会注册工具、授予角色或重新部署。

[第三步的候选发布编译器](Generic-MCP-委托服务与网关联动.md)复用这份登记和同一组证据。普通检查还会比较所有生成文件并阻止未批准的手工漂移。

## 1. 已冻结的八项契约

| 外部名称 | 输入与限制 | 返回内容 |
| --- | --- | --- |
| `generic__list_tables` | 无参数 | 表名、Schema、注释与列数列表 |
| `generic__list_views` | 无参数 | 白名单视图名称列表 |
| `generic__describe_table` | 必填 `tableName` | 列定义及 `Permissions`，不可见时为 `null` |
| `generic__get_orders` | 必填 UUID `id` | 单行或 `null` |
| `generic__list_orders` | `limit` 默认 20，范围 1 至 1000，`offset` 默认 0 且非负。可筛选 `id`、`userId`、`tenantId`、`status`、`amount` 和 `createdAt` | 可见订单数组 |
| `generic__count_orders` | 无参数 | 含数字字段 `count` 的对象 |
| `generic__export_orders_csv` | `limit` 默认 1000，范围 1 至 1000 | CSV 文本，固定核对表头、列顺序、值和换行 |
| `order__check_order` | 非空 UUID `orderId`。至少提供 `expectedAmount` 或 `expectedStatus` 之一 | `result`、`checked`、`differences` 与 `traceId` |

每个工具均声明 `readOnlyHint: true`。各工具返回一个文本块，CSV 以外的样例按 JSON 解析比较。登记中的 `sdk.inputSchema` 忠实保存 SDK 公开的参数类型、格式、必填项和默认值。分页边界、金额格式等由工具执行的限制另以 `rejectedArguments` 验证，不给 SDK 虚构额外声明。

- 所有入口调用都要求 `generic.read`。Order 核对还要求 `order.check` 和 `pilot=enabled`，换票受众为 `order-mcp`。单次核对仅能以原 `orderId` 调 `get_orders(id)` 一次。
- WorkBuddy 的 `desktop` 默认获得 `generic.read`，脚本再请求 `openid order.check`。实际可见目录取决于登录身份。本机允许转发的上限为清单内 8 项，只在上游会话 404 时重新握手并重试一次。
- [默认 Host 配置](../src/GenericMcp.Host/appsettings.json) 的 `Extended` 为假。[第二阶段模板](../deploy/k3s/phase2/generic.yaml) 为真，`Crud.Write` 为假。两种只读设置都导出并检查 7 个 Generic 工具，不能由表的 `TableAllowWrite` 推断调用者具备写权限。

## 2. 如何本地复现

使用 .NET 10 SDK、Node.js 24 和 PowerShell 7，在仓库根目录执行。首次准备依赖需要可用的软件包源或完整的本机缓存。Order 与 Inventory 两个独立解决方案都使用本地打包的 Core。第四步的部署检查还需要带 Kustomize 的 kubectl。

```powershell
dotnet restore GenericMcp.slnx --locked-mode
dotnet pack src/GenericMcp.Core -c Release --no-restore -o artifacts/phase2/feed
./tests/phase2/Restore-Order.ps1
./tests/phase2/Restore-Order.ps1 -Solution InventoryMcp
npm --prefix tools/GenericMcp.Catalog ci --ignore-scripts --no-audit --no-fund
```

完成依赖准备后运行以下命令。无需连接数据库、Keycloak 或 k3s。测试仅在本机回环地址上临时启动 MCP 服务。

```powershell
npm --prefix tools/GenericMcp.Catalog run verify
```

[本地验收程序](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/GenericMcp.Catalog/capture.mjs) 为每次运行新建 `artifacts/catalog/run-*` 目录，打印完整路径，执行三套解决方案中名称包含 `CatalogSnapshot` 的测试，再运行比对、反例和[业务接入与退出](Generic-MCP-独立业务接入与退出.md)的离线模板检查。它适合开发时复核，完整回归由 [CI](../.github/workflows/ci.yml) 中的全部测试承担。

| 文件 | 数据来源和用途 |
| --- | --- |
| `generic.json`、`generic-extended.json` | [Generic HTTP 测试](../tests/GenericMcp.Tests/ReadOnlyHttpIntegrationTests.cs) 经真实注册、过滤和序列化得到两套工具描述、样例及实际授权映射 |
| `stock.json`、`inventory.json` | 额外比对库存表的四个生成工具和独立库存服务的实际 SDK 输入、结果、身份及单次读取参数。原有八项基线不变 |
| `order.json` | [Order 测试](../samples/OrderMcp/OrderMcp.Tests/CatalogTests.cs) 复用服务的注册入口，通过 SDK 取目录并调用工具，捕获发往模拟下游的实际工具名和参数 |
| `delegation.json` | [委托测试](../tests/GenericMcp.Delegation.Tests/ContractTests.cs) 从运行中的 .NET 代码导出直接读取名单。[HTTP 测试](../tests/GenericMcp.Delegation.Tests/HttpContractTests.cs) 另核对签发、兑换、入口 scope 和 pilot 限制 |
| `report.json` | 校验器输出状态、清单摘要及差异。通过时列出全量工具名和无效参数样例数，失败时命令返回非零状态 |

CI 设置绝对路径 `MCP_CATALOG_OUTPUT`，让两套完整测试在同一作业的干净目录中生成四份证据。若只复查已有证据，可将此变量设为该目录后执行 `node tools/GenericMcp.Catalog/check.mjs`。证据缺失时检查失败。修改了任何 .NET 源码后必须重新采集。

## 3. 自动检查什么

[结构定义](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/GenericMcp.Catalog/schema.mjs) 与[登记 JSON Schema](../catalog/registry.schema.json) 必须一致。[比对程序](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/GenericMcp.Catalog/verify.mjs) 使用登记的服务名和 SDK 本地名复核对外名称，按名称匹配，不依赖上游返回顺序。

| 检查范围 | 拦截示例 |
| --- | --- |
| 清单与 SDK | 重复名称、漏项、新工具、参数类型或默认值变化、只读提示变化、样例输出或拒绝用例变化 |
| [Generic 授权](Generic-MCP-统一授权与列投影.md) | 两种配置下的授权证据缺失、操作与登记不符、资源指向其他表 |
| 身份委托 | 直接名单不一致、错误受众或 scope、目标未获批、来源与目标不是必填 UUID、订单 ID 与下游请求不符 |
| 网关 | `toolSelector` 与授权目标不一致、默认拒绝被移除、重复授权、pilot 条件放宽、转发头变化 |
| 部署及审计 | 规则挂载错误、写入开关变化、旧版业务审计入口的路径或证书名称与登记不一致、018 初始化登记缺失 |
| WorkBuddy | 允许集增减、请求的 scope 改变。另用本机转发测试对八项工具逐个模拟一次会话丢失 |

例如删除 CSV 路由时，报告会指出 `gateway.backends.generic.toolSelector.include.export_orders_csv: missing`。将列表默认页长从 20 改为 99 时，会指出 `sdk.generic.tools.list_orders.inputSchema.properties.limit.default` 的预期值和实际值。[反例测试](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/GenericMcp.Catalog/catalog.test.mjs) 使用内存副本和临时目录，不改动登记或部署文件。

## 4. 如何处理差异

1. 先定位差异来自工具实现、部署配置、委托规则还是客户端。误改时修复对应来源，重新采集。不得把失败的实际输出直接覆盖到清单。
2. 对有意变更，提交工具契约、变更前后权限、受影响客户端、对应正反例和回退说明。新增写操作、扩大委托或开放新资源需要独立审批。破坏性变更使用新版本并保留旧版兼容验证。
3. [摘要文件](../catalog/phase2-readonly.sha256) 固定 v1 内容。摘要按对象键排序、保留数组顺序后对紧凑 UTF-8 JSON 计算。校验器只报告实际摘要，不自动批准变更。摘要用于发现无意改动，审核责任仍在代码评审和仓库权限控制。
4. 更新结构定义时同步导出 JSON Schema，检查差异后再提交。以下命令只生成结构文件，不更改工具登记或摘要。

```powershell
node --input-type=module -e "import {jsonSchema} from './tools/GenericMcp.Catalog/schema.mjs'; import {writeFileSync} from 'node:fs'; writeFileSync('catalog/registry.schema.json', JSON.stringify(jsonSchema,null,2)+'\n')"
```

## 5. 验证边界

数据、用户、凭据和下游响应均为测试替身。订单样例只使用固定合成值，追踪标识先校验格式，再统一替换为占位符。结果样例覆盖代表性成功路径，完整业务分支仍由现有单元与集成测试覆盖。

本阶段只静态核对仓库内的部署模板、审计种子和 WorkBuddy 登录脚本约定。检查不能证明实际集群配置、实时 RLS、证书、工作负载身份或生产授权正确。新增业务时仍需同步维护各层。自动生成配置和切换运行时授权属于后续步骤。
