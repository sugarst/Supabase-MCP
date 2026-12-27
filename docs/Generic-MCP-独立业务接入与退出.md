# Generic MCP 独立业务接入与退出

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

第三方团队请先读 [业务 MCP 定开接入指南](业务MCP定开接入指南.md)。本文说明平台侧的接入和退出流程。

第四阶段把业务工具和底层数据能力分开管理。已有库存读取能力的环境，接入 Inventory 只增加一个核对工具。撤掉 Inventory 后，具有相应权限的用户仍能读取库存。默认构建和[已冻结的八项工具](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/phase2-readonly.json)保持原样。

**交付状态**为本地候选。本文的目录数字来自本机 HTTP 测试和离线模板。现有 k3s、Keycloak、Supabase 与桌面客户端均未切换。

## 1. 先确定业务边界

| 工具 | 调用条件 | 允许的下游调用 |
| --- | --- | --- |
| `order__check_order` | `generic.read`、`order.check`、`pilot=enabled` 和订单读取权 | 将 `orderId` 映射到 `get_orders(id)` |
| `inventory__check_stock` | `generic.read`、`inventory.read`、`inventory.check`、`pilot=enabled` 和库存读取权 | 将 `itemId` 映射到 `get_stock_items(id)` |
| `review__visible` | 仅隔离测试，要求 `generic.read`、`review.read`、pilot 和订单读取权 | 将 `item` 映射到 `get_orders(id)` |
| `review__schema` | 仅隔离测试，同一服务，要求目标表的元数据权限 | 仅允许 `resource=lab_inventory` 映射到 `describe_table(tableName=lab_inventory)` |

[Inventory](../samples/InventoryMcp/InventoryMcp.Host/Program.cs) 接收非空 UUID 和正整数数量。一次核对至多发出一次单行查询。只向下游传主键，数量仅在业务服务内比较。成功响应只含 `result` 和 `traceId`。库存正好够用返回 `sufficient`，不足返回 `insufficient`，记录缺失和 RLS 不可见都返回 `not_visible`。错行、数量格式异常或下游出错均视为错误。参见 [SDK 输入与调用样例](../catalog/business/inventory.v1.json) 和 [结果契约](../catalog/business/check_stock.result.v1.json)。

[生成的库存读取代码](../samples/InventoryMcp/Generated/StockItemsTools.cs)只选择 `id,sku,available`。测试会逐字比对生成器输出，防止 `private_note` 出现在结构、筛选或导出中。业务服务只引用打包的 Core 和[公共接入代码](../sdk/GenericMcp.Business.Hosting/WorkloadHost.cs)，不持有数据库账号、Supabase 访问令牌或 Generic 管理凭据。

## 2. 登记和验证

1. 先按[统一授权与列投影](Generic-MCP-统一授权与列投影.md)准备获批的通用读取能力。示例用 `-p:IncludeStockExample=true` 编译数据工具。新表涉及生成、构建和列权限审查。已有表上新增业务服务可复用同一份 Generic 制品。
2. 业务团队提交独立服务及版本化契约。在 [services.json](../catalog/business/services.json) 的 `contracts` 中填写服务名、换票 scope、工具本地名、来源参数和获批目标。按发布顺序向 `releases` 追加递增的 `revision` 与完整服务集合。将未接入的工具留在登记之外。同一服务发现目录时只换一张票，各工具需共用受众和换票 scope。调用时按精确规则、参数和服务证明校验。
3. 新服务测试把实际 SDK 结果写到 `MCP_CATALOG_OUTPUT/<service>.json`。其中 `workload` 包含服务名与 scope，`tools` 包含完整 SDK 描述，`samples` 按工具名记录输入、结果及实际的 `lookup`。提交经审核的 `catalog/business/<service>.v1.json`。Order 沿用原有八项契约的核验。登记新服务时把它的证据采集接入 CI。
4. [编译器](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/GenericMcp.Catalog/business.mjs)拒绝重名、保留名称、跨服务 scope、未登记的工具、非只读声明、错误映射和额外下游参数。采用单次 UUID 查询或固定元数据查询。业务输入、结果语义及错误分支仍由各业务自己的契约测试验收。

按[契约检查指南](Generic-MCP-只读工具契约与差异检查.md)准备三个解决方案，使用 .NET 10、PowerShell 7、Node.js 24 和带 Kustomize 的 kubectl。在仓库根执行以下命令。

```powershell
npm --prefix tools/GenericMcp.Catalog run verify
node tools/GenericMcp.Catalog/check-overlays.mjs
dotnet publish src/GenericMcp.Host -c Release --no-restore -p:IncludeStockExample=true -o artifacts/stock-generic
dotnet publish src/GenericMcp.Delegation.Host -c Release --no-restore -o artifacts/delegation
dotnet publish samples/OrderMcp/OrderMcp.Host -c Release --no-restore -o artifacts/order
dotnet publish samples/InventoryMcp/InventoryMcp.Host -c Release --no-restore -o artifacts/inventory
```

纯库存环境另见[无订单发布与验证](Generic-MCP-数据库基线与写入扩展.md)，使用 `Platform` 构建与 `inventory-only` 候选。

每次采集都会打印一个新的 `artifacts/catalog/run-*` 路径。其下的 `business/r1` 到 `business/r4` 是四个独立目录。编译器拒绝覆盖已有文件。以下数量表示全权限用户的工具上限。

| 版本 | 业务服务 | 工具数 | 验收重点 |
| --- | --- | ---: | --- |
| r1 | Order | 12 | 已有 7 项通用读取、4 项库存读取、1 项订单核对 |
| r2 | Order、Inventory | 13 | 新增库存核对，验证受众、权限交集、单次兑换和双端审计 |
| r3 | Order | 12 | 移除库存服务的目录、换票、路由、审计入口与网络访问。保留库存读取 |
| r4 | Order、Inventory | 13 | 按新代次恢复服务，拒绝 r2 未消费票据 |

仅有基础读取权时可见 7 项。仅增加 `inventory.read` 时可见 10 项。库存 CSV 还需 `inventory.export`。单独授予 `inventory.check` 和 pilot 无法看到库存工具或库存表。用于多工具隔离测试的 [review](https://github.com/sugarst/Supabase-MCP/blob/2b3030bfea751f849765dcb482fede4c44d34b9c/tests/k3s/review.mjs) 不进入这四个发布包。

### B15 业务并发与共享资源预算

每个业务服务须由平台负责人在 [隔离档位登记](../catalog/business/isolation-services.json) 中独立批准 `read-v1`。这项登记与授权、工具 Schema 和业务实现分开。业务 AI 只修改获批领域规则和指定测试，不得调整限额、修改 Secret、增加请求、并行查找、后台工作或重试。遇到容量不足应返回 BLOCKED。定开约束由 NuGet 模板中的 `SPEC.md` 交付，源文件位于 `templates/content/{single,dual,isolated}/SPEC.md`。

[受保护的预算文件](../catalog/business/isolation.v1.json) 给出每项数值。现行读服务每 Pod 1 个执行名额、每用户每分钟 12 次、主容器最多 1 CPU 和 512 MiB。多个工具共享服务名额。业务边车另对委托读取设置并发上限 1、连接超时 2 秒、读取空闲超时 8 秒，禁止代理重试。只挂载准入所需的身份键，避免后加载的 KeyPerFile 改写限额。订单旧入口另保留两个历史凭据键。

| 核算项 | 现行受治理双业务配置 |
|---|---|
| 每服务峰值 Pod 数 | 1 个副本 + 1 个滚动额外副本 |
| 业务并发峰值 | 两个服务全部滚动时总计 4。按单个 Generic 热点核算，禁止用 Generic 副本数乘大容量 |
| 连接池和执行名额 | 单个 PostgREST 池 6，Generic 执行上限 16。两者取小，业务峰值后余量至少 2 |
| 每用户每分钟 | 4 × 12 = 48，Generic 上限 60。业务限额只约束业务工具，发现、授权与直读也会使用独立或共享配额 |
| 新增、替换和退出 | 对前后版本服务并集算峰值。第三项同时在线会超标，必须先完成退出与排空或单独做平台容量评审 |

[发布检查](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/GenericMcp.Catalog/isolation.mjs) 核对最终 Kustomize 产物，预算写入归档、计划和台账。部署器调用 [台账控制器](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/business_release.py) 时，除 status 外均须由可信采集器提交同一命名空间的 `objects` 快照，包括 Deployment、Pod、HPA 和所引用的配置映射，禁止提交 Secret 内容。平台计划与平台 begin 另带 `candidateObjects`。R 的 deployment 必须与快照内目标相同。拒绝缺项、超额、未经核算的 HPA、身份挂载越界及镜像以外的漂移。禁止将旧版缺少预算的状态直接补字段放行。先走平台升级、独立审批及现场复验，保留原始台账和历史归档。

首次启用前确认数据库可承受每个 Generic 副本 6 个池连接，加上滚动副本、身份、审计及其他客户端的占用。该余量是受控并发下的容量核算，不提供物理专池。共享库整体故障、代理外的直接访问、非受控可执行代码或超出已测规模的流量须另做隔离与演练。不得依据静态检查给任意业务程序作可用性承诺。

## 3. 部署前核对

- **镜像**　默认模板使用示例仓库和候选标签。正式制品准备好后，将 `MCP_CATALOG_IMAGES` 设为受控 JSON 文件的绝对路径。键为 `generic`、`delegation`、`gateway`、`edge`、`postgrest` 和各业务服务名，值为各自完整的 `sha256:` 摘要。重新运行验收会生成 `business-pinned`。四个版本共用这份锁。替换环境仓库名后，再核对渲染结果与实际仓库的摘要。离线 CI 使用合成摘要检验规则，集群验收须核对实际 Pod 的 `imageID`。
- **审批**　`generic.json` 的 `releaseId` 标识编译的数据投影，服务增减不改变它。委托策略的 `revision` 进入整份文件的 SHA-256，旧票绑定旧摘要。核对 `manifest.json` 后，由独立审批流程提供 `catalog-approval.delegationSha256`、`catalog-approval.environment` 和 `catalog-verification.delegationCertificateSha256` 三个 ConfigMap 键。Generic 只接受委托证书和绑定请求正文的只读上下文。严格执行模式不能单独开放普通监听器。
- **身份与网络**　按 `identity-plan.json` 配置桌面客户端、可选 scope、换票受众和 pilot。每个业务服务使用独立的 `<service>-tls`，证书 CN 与 DNS SAN 都必须匹配服务名。`<service>-env` 提供 `Delegation__Issuer`、`Delegation__JwksUrl`、`Delegation__ExchangeClient`。按[第三阶段指南](Generic-MCP-委托服务与网关联动.md)替换域名、公开 JWKS、外部 Secret 并补齐环境限定的身份和数据库出站规则。业务服务需要访问指定的 JWKS 地址，禁止授予数据库出站。网关加载挂载的 `route.yaml`，不要单独向集群提交该文件。
- **凭据**　每个 `<service>-proof` Secret 含 `workload` 和每个工具独立的 `audit-<tool>`，使用各自随机的 32 字节小写十六进制值。委托仅引用工作负载键，Generic 仅引用审计键。不得将原始凭据放在登记、日志或 Git 中。
- **Order 迁移**　新候选使用 `ORDER_WORKLOAD_KEY`、发送端 `Audit:Tools:check_order:Key`、接收端 `Audit:Workloads:order:Tools:check_order:Key` 和 `/internal/order-audit/check_order`。旧版使用 `WORKLOAD_KEY`、`Audit:OrderIngressKey` 与旧路径。准备独立候选环境，清除候选挂载目录中的旧键，禁止两种格式为同一工具同时登记。不要直接在旧副本上替换单侧凭据。
- **数据与审计**　验证库存表白名单、属主与租户 RLS、列级权限和单列 UUID 主键。新库按[平台基线](Generic-MCP-数据库基线与写入扩展.md)安装。历史审计库须按顺序完成 [018](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/018_workload_audit.sql)、[021](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/021_workload_tools.sql)、[022](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/022_platform_upgrade.sql) 和 [023](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/023_catalog_governance.sql)。由部署角色审查并执行 `prepare.sql`，只补登记。审计接收端依次检查证书、精确路径、独立凭据与事件字段，拒绝调用方指定服务名或工具名。
- **客户端**　同一版本的 `Start-WorkBuddy.ps1`、`relay.mjs`、`workbuddy.json` 和 `manifest.json` 一起分发。客户端按本地清单申请 scope 和限制重试。实际可调用范围仍由服务端依据当前身份决定。

## 4. 退出、回退与验收证据

先停止目标工具接收新请求，阻断旧副本签发和兑换，排空在途调用。按本次 `traceId` 核对 `inventory/check_stock` 与 `generic/get_stock_items` 两条结果，分别核对各自的 `callId`、脱敏主体、阶段和结果。读取审计交付故障会计入失败指标，不能仅凭业务请求成功判断审计落库。

切换到只保留获批服务的候选环境，核查旧工具、旧票和旧审计入口被拒绝。确认在途审计已对账后执行该版本的 `after-drain.sql`，它只删除前一版本已移除的登记对。撤销对应身份、证书和凭据，显式清理旧工作负载、Service、ConfigMap 和 NetworkPolicy。单纯应用新清单不会自动移除旧资源。保留通用库存读取、数据库表及历史审计。

失败回退需用新代次、重新审批的凭据与当前授权。编译器在同一发布序列中检查代次递增，运行时按活动摘要拒绝旧票。禁止重新激活旧摘要。[交付治理](Generic-MCP-交付与治理.md)已提供持久化代次和前版校验。真实副本切流仍待隔离集群验收。

**本地证据范围**包括真实 MCP SDK 目录和调用、带模拟外部依赖的委托 HTTP、回环审计收发、模拟下游的两端事件关联、四版离线渲染和旧票回退反例。真实集群中的 mTLS、Keycloak 换票、Supabase RLS、PostgreSQL 审计记录、镜像拉取和副本切流需在隔离环境逐项复核。无订单数据库基线与写入扩展拆分属于[第五阶段](Generic-MCP-业务解耦与统一工具登记授权技术方案.md)。
