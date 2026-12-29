# Generic MCP 业务解耦与统一工具登记授权技术方案

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

> **第 1 步已实施离线契约冻结与差异检查。** 参见 [验收指南](Generic-MCP-只读工具契约与差异检查.md) 和 [v1 登记清单](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/phase2-readonly.json)。代码基线为 [PR #7](https://github.com/sugarst/Supabase-MCP/pull/7) 合并后的 [`main · b740e5b`](https://github.com/sugarst/Supabase-MCP/commit/b740e5be8741182807e1ee5c8f98fc08d927ce8e)。现网行为见 [Generic MCP 专项介绍](Generic-MCP-专项介绍.md)。

> **第 2 步已实现 [Generic 统一授权与列投影](Generic-MCP-统一授权与列投影.md)。** 库存表使用编译测试样例，内部能力查询默认关闭。尚未切换线上配置。

> **第 3 步已实现[委托服务与网关联动](Generic-MCP-委托服务与网关联动.md)的本地候选版本。** 以 8 个既有工具生成发布包，提供影子比对和独立审批后的强制执行配置。已完成离线渲染，尚未进行真实集群流量比对或切换。

> **第 4 步已完成[独立业务接入与退出](Generic-MCP-独立业务接入与退出.md)的代码和本地验收。** Order 与 Inventory 共用接入机制，另用 review 验证多工具隔离。已检查离线镜像引用。集群内的镜像、双端审计落库和退出演练仍待验收。

> **第 5 步已实现[平台数据库基线与写入扩展](Generic-MCP-数据库基线与写入扩展.md)并通过本地验收。** 已在临时 PostgreSQL 验证无订单安装、原子写入与旧库升级。库存独立模板完成离线渲染，尚待集群联调和回退演练。

> **第 6 步已实施[交付与治理](Generic-MCP-交付与治理.md)并通过本地及离线验收。** 已复核权限与契约差异、发布台账、跨连接撤权、库存接入和退出、审计留存。隔离 k3s 的 A08、真实身份及客户端联调、独立团队签收仍待完成。以下现状分析保留原始设计基线。

## 1. 建议与完成标准

**保留强类型工具生成器，增加一套离线的工具登记、校验和发布流程。** 用获批清单生成各组件需要的配置。运行时由委托、网关、Generic 和业务服务各自执行相应检查，数据库继续决定实际行可见性。首期复用现有 .NET 10 服务、PostgreSQL 和 k3s，不增加在线工具中心。

第一批验证选择 `public.stock_items` 库存表和 `inventory__check_stock` 库存核对工具。只有订单环境能跑通，无法证明完成了解耦。最终必须在**没有订单表、Order 服务、订单凭据及订单配置**的全新环境中完成两种接入。

| 场景 | 允许新增或变更 | 不能要求接入方修改 |
| --- | --- | --- |
| 新增一张已支持类型的业务表 | 数据库迁移、列权限与 RLS、表登记、生成的模型与工具、Generic 构建产物和发布配置 | 公共 C# 执行逻辑、委托源码、网关程序、客户端源码 |
| 新增一个使用现有委托能力的业务 MCP | 自身代码与镜像、工具契约、身份和授权登记、获批的路由及网络等部署配置 | 任何公共组件的业务分支、公共镜像、审计表约束、客户端源码 |
| 撤销或移除 | 撤权记录、清单、服务和配套配置 | 重写历史迁移、清除审计记录、等待所有客户端清空缓存 |

新增表仍需生成、编译并滚动发布 Generic。新增业务 MCP 可以触发公共组件重新加载配置或滚动替换 Pod。**不要求零发布，要求每次接入都能说明新增了哪些权限，并能独立撤回。**

首期保持当前只读入口，保留既有工具名和参数。视图只做发现，联合主键不自动生成单条读取。跨表事务、批量委托、动态 SQL、第三方插件热加载和正式写入均独立评审。

## 2. 现有能力与真正需要改动的位置

| 链路 | 基线实现与限制 | 改造动作 |
| --- | --- | --- |
| 元数据与工具生成 | [SchemaIntrospector](https://github.com/sugarst/Supabase-MCP/blob/ede01ed7c5d54e07ae2898f3a8309a352335f5c4/src/GenericMcp.Core/SchemaIntrospector.cs) 检查 `public`、白名单、可见列和基础表 RLS。[生成器](../tools/GenericMcp.Generator/Program.cs) 生成强类型 C#，单列主键决定是否有 `get`。基线缺少共享的机器可读契约，现已冻结 8 项工具 | 保留生成流程，同时输出工具描述。把生成物视为可替换的业务产物 |
| 目录与授权 | [McpEndpoints](../src/GenericMcp.Host/McpEndpoints.cs) 分别注册发现、生成及扩展工具。改造前非扩展模式下调用过滤器直接进入工具，生成方法另查白名单。[ToolRoles](../src/GenericMcp.Host/ToolRoles.cs) 对生成读取默认允许，部分权限靠拼接名称判断 | 第 2 步已在 [CatalogAuthorization](../src/GenericMcp.Host/CatalogAuthorization.cs) 统一判定，保留执行前的实时校验 |
| 委托 | [Delegation](../src/GenericMcp.Delegation.Host/Delegation.cs) 固定 7 个读取名、3 个订单写入名和回执名。[Settings](../src/GenericMcp.Delegation.Host/Settings.cs) 单独处理 Order 密钥，按 `get_` 前缀及回执例外判定目标 | 将直接调用和业务委托都绑定到确切工具与策略版本。按服务解析密钥引用 |
| 网关与部署 | [route.yaml](../deploy/k3s/phase2/route.yaml) 重复列出后端选择和授权规则。[gateway.conf](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/phase2/gateway.conf)、[generic.conf](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/phase2/generic.conf)、[网络策略](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/phase2/policies.yaml) 和 [Kustomize](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/phase2/kustomization.yaml) 显式配置 Order | 保留默认拒绝，用同一发布清单渲染路由、精确身份匹配、网络边界和工作负载资源 |
| 业务审计 | [018](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/018_workload_audit.sql) 与 [021](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/021_workload_tools.sql) 已支持 `(service, tool)` 登记，[PostgresAuditSink](../src/GenericMcp.Host/PostgresAuditSink.cs) 已可写入多个服务。[入口](../src/GenericMcp.Host/WorkloadAuditIngress.cs) 仍兼容 `Audit:OrderIngressKey`，代理仍固定订单路径 | 复用现有表、触发器及事件格式，统一生成逐工具入口和登记差异，迁完再移除兼容分支 |
| WorkBuddy | [启动脚本](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/workbuddy/Start-WorkBuddy.ps1) 原先请求固定业务 scope，[转发程序](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/workbuddy/relay.mjs) 原先硬编码 8 个读取名 | 第 3 步已改为读取[客户端清单](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/releases/phase2-readonly-v1/workbuddy.json)，校验摘要后使用获批 scope、可转发工具及可重试子集 |
| 写入和回执 | [FeatureOptions](../src/GenericMcp.Core/FeatureOptions.cs)、[Host 启动](../src/GenericMcp.Host/Program.cs)、[写入执行器](../src/GenericMcp.Tools/WriteToolExecutor.cs) 与 [回执工具](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/samples/OrderExtension/Host/OrderReceiptTools.cs) 包含订单开关、表名、版本和 RPC | 公共层保留确认、授权和审计。订单版本、原子写入和回执移入订单专属模块 |
| 初始化与验证 | [bootstrap.sql](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/bootstrap.sql)、[unified.sql](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/unified.sql) 及部分历史迁移依赖订单。[实验脚本](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/k3s/lab.py) 已用 `review` 服务验证多工具，但仍手工拼装代理和规则 | 拆分平台基线与业务样例，复用实验断言，改为从生产同一套模板生成隔离配置 |

**需要区分的两类引用。** 生成的 `OrdersTools.cs`、订单示例、历史迁移及订单契约测试可以保留订单名称。只要新表或新服务还要在公共逻辑中追加一个名称判断、RPC 分支或特殊密钥名，就没有完成解耦。把常量挪到七份手写配置里也无法消除版本漂移。

## 3. 目标架构与职责

### 3.1 发布流程

```mermaid
flowchart TB
    DB["隔离库 · 白名单与已审核结构"] --> GEN["强类型生成器"]
    GEN --> CS["模型与表工具"]
    GEN --> CAT["登记校验与发布编译"]
    BIZ["业务 MCP · 版本化工具契约"] --> CAT
    POL["获批服务、授权和环境配置"] --> CAT
    CS --> HOST["Generic 构建"]
    HOST --> TEST["核对实际 SDK 工具描述"]
    CAT --> TEST
    TEST --> REL["不可变发布清单与差异报告"]
    REL --> A["Generic 与委托配置"]
    REL --> B["网关、代理与网络策略"]
    REL --> C["身份配置、审计登记与客户端清单"]
```

采用仓库内可评审的声明文件。**每一类事实只有一个维护入口**，发布编译器负责把它们关联起来。各组件只读取自己需要的产物。业务进程上报的 `tools/list` 用于核对实际实现，不能自动增加权限。

| 事实 | 维护人及来源 | 运行时约束 |
| --- | --- | --- |
| 表、列、键、类型和暴露状态 | DBA 维护迁移及 `mcp_exposed_tables`，在隔离库生成结构快照 | 实库白名单、列授权和 RLS 随时可收紧 |
| 工具实现及输入输出 | Generic 生成器、内置工具提供者或业务团队提交版本化契约 | 实际注册集合必须覆盖获批工具，未批准实现不可发布到目录 |
| 服务身份、工具发布范围和委托关系 | 平台维护者与数据负责人审核 Git 变更 | 只接受已激活的版本，运行时撤销优先 |
| 用户权限 | Keycloak 的 scope、受信声明，绑定后的 Supabase 身份与 `mcp_private.tool_roles` | 每次请求按对应身份来源复核，禁止用用户自填字段授权 |
| 运行环境 | 运维维护服务地址、证书身份、Secret 引用和开关 | 配置中只出现引用，密钥和令牌不得进入仓库、发布差异或客户端包 |

### 3.2 拟新增的工程边界

- `tools/GenericMcp.Catalog/` 负责离线校验、合并清单、生成部署配置、对比上一个发布版本。输出按稳定顺序序列化，相同输入应产生相同摘要。
- `src/GenericMcp.Contracts/` 提供小型 .NET 契约与纯授权函数。Host 和委托共用枚举、校验和测试向量，各自取得本层可信事实。业务服务可以只消费 JSON Schema，无需引用 Host。
- `catalog/` 按 `services/`、`resources/`、`policies/`、`profiles/` 分开维护。平台基础配置不引用订单。当前开发环境通过独立组合配置选择订单和 Order MCP。
- `deploy/k3s/phase2/` 保留通用模板。环境产物包括 Gateway 独立加载的路由文件、Kustomize 资源和数据库变更计划。路由文件沿用当前挂载方式，不直接把其中的对象提交给集群。
- `samples/OrderMcp/` 保存订单契约、业务实现和配套样例。测试数据、订单专属写入扩展及可选迁移单独随业务配置选择。

## 4. 登记契约与发布产物

### 4.1 用稳定标识连接各层

用 `(service, localName)` 唯一标识逻辑工具，外部名称统一生成 `service__localName`。例如 `generic__get_stock_items` 在 Generic 内部叫 `get_stock_items`。禁止靠拆分任意客户端字符串反推表名、操作类型或权限。已退休的名称不再赋予不同含义。

| 登记对象 | 核心字段 | 约束 |
| --- | --- | --- |
| 服务 | `service`、`owner`、`audience`、`endpointRef`、`peerIdentity`、`workloadKeyRef` | 服务名与受众唯一。地址只能引用获批的集群端点，证书身份与工作负载一一对应 |
| 资源 | `resource`、`kind`、`columns`、`primaryKey`、`schemaDigest` | 保存获批结构及列集合。列新增、类型或主键变化均产生差异，不能自动扩大可见字段 |
| 工具 | `service`、`localName`、`operation`、`resource`、`contractVersion`、`inputSchema`、`resultContract`、`readOnly` | 生成表工具由生成器提供。业务工具由业务团队提供。记录实际返回形态，兼容当前文本中承载 JSON 或 CSV 的实现 |
| 发布策略 | `tool`、`requiredScopes`、`requiredClaims`、`rolePolicy`、`features`、`visibility`、`retryOnSession404` | 缺失策略即拒绝。区分公开、仅内部、禁用。只读和允许重试是两个独立决策 |
| 委托关系 | `caller`、`target`、`mapping`、`maxUses` | 精确指向获批工具，确定来源参数、目标参数与类型。首期仅允许一次、单跳、只读 |
| 审计与发布 | `auditKeyRef`、`contractDigest`、`policyDigest`、`releaseId` | 每个业务工具有独立审计凭据引用。发布记录关联 Git 提交、镜像摘要、策略及生成器版本 |

操作枚举至少区分 `metadata`、`row.get`、`row.list`、`row.count`、`row.export`、`business.read`、`row.insert`、`row.update`、`row.delete`、`receipt.read`。回执即使只读也属于特权查询，不能作为普通单条读取的委托目标。导出需要明确批准，不能从列表权限推得。

### 4.2 库存示例

以下为拟议的**输入片段**。库存表由数据团队维护。用户归属列和租户列由 RLS 使用，示例只向 MCP 暴露三列。操作策略由平台审核，最终工具名、参数类型和摘要由生成器确定。

```yaml
apiVersion: mcp/v1
resource: public.stock_items
kind: table
columns: [id, sku, available]
primaryKey: {column: id, type: uuid}
metadataPolicy: inventoryReader
operations:
  row.get: inventoryReader
  row.list: inventoryReader
  row.count: inventoryReader
  row.export: inventoryExporter
```

`inventoryReader` 要求 `generic.read` 和 `inventory.read` 同时成立。`inventoryExporter` 在此基础上还要求 `inventory.export` 和导出开关。未列出的写操作不发布。

业务团队交付独立的库存核对服务。它接收商品 ID 和需求量，仅向 Generic 读取同一个 ID 的一行，返回库存是否足够。以下示例沿用现有 `pilot` 条件和受众命名方式。

```yaml
apiVersion: mcp/v1
service: inventory
owner: inventory-team
audience: inventory-mcp
endpointRef: inventory-https
peerIdentity: inventory
workloadKeyRef: inventory-workload
tools:
  - localName: check_stock
    operation: business.read
    contractVersion: 1
    inputSchema:
      type: object
      additionalProperties: false
      required: [itemId, quantity]
      properties:
        itemId: {type: string, format: uuid}
        quantity: {type: integer, minimum: 1}
    resultContract: contracts/check_stock.result.v1.json
    readOnly: true
    policy:
      visibility: public
      requiredScopes: [generic.read, inventory.read, inventory.check]
      requiredClaims: {pilot: enabled}
      exchangeScope: inventory.check
      rolePolicy: authenticated
      retryOnSession404: true
    delegation:
      target: generic__get_stock_items
      mapping: {from: itemId, to: id, type: uuid}
      maxUses: 1
    auditKeyRef: inventory-check-stock-audit
```

`visibility: public` 表示可经统一入口向获批用户发布，仍需认证。示例中的结果契约应覆盖 `sufficient`、`insufficient`、`not_visible` 和追踪标识。不存在与 RLS 不可见使用相同的 `not_visible` 结果。业务服务不能把 `quantity` 透传为额外过滤条件，也不能自行选择表名。

### 4.3 编译阶段必须拒绝的情况

1. 未知字段、重复键、保留服务名、重复外部名称、列名转换冲突或输出文件覆盖。沿用现有服务名和工具名字符限制，并检查组合长度、环境变量、端口和路由冲突。
2. 表不存在、RLS 未开启、申请列越权、返回列与批准集合不符、请求生成缺少单列主键的 `get`。关联到不支持类型的委托目标时直接报错。
3. 业务 MCP 声明的输入、结果样例、只读属性与隔离环境实际工具描述不一致。禁止按名称前缀或 `readOnlyHint` 推断安全性。
4. 委托指向未发布工具、回执、写入、任意列表或另一个业务 MCP，来源字段可选、类型不匹配、映射多余参数或存在循环。固定元数据查询仅允许登记的具体表。
5. 缺少授权、角色不识别、引用丢失、密钥复用、证书身份冲突、审计登记不完整，或某一层无法表示策略且没有对应的强制校验点。
6. 同名工具出现不兼容变更。新增必填参数、放宽数据范围或读改写须单独评审，破坏性契约使用新工具名并明确旧版退役计划。

### 4.4 从一份登记生成哪些内容

| 消费方 | 产物与核对方式 |
| --- | --- |
| Generic | 已编译描述与获批策略的交集、资源与列映射、允许的操作集合。启动检查缺失实现或摘要不符，拒绝就绪 |
| 委托 | 直接工具索引与逐工具规则，包含来源、目标、参数映射、受众、工作负载引用和版本。替换 [现有规则](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/phase2/rules.json) 之外的硬编码名单 |
| 网关与代理 | 从同一集合生成 `backendRefs`、`toolSelector.include`、授权目标、scope、声明条件和专属请求头，以及 mTLS 上游和 NetworkPolicy。只传递目标后端所需的凭据 |
| 身份系统 | 生成 Keycloak 客户端、可选 scope、受众映射和换票权限的变更计划。审批后由运维应用，发布前读取实际配置比对 |
| 审计 | 生成 `Audit:Workloads:<service>:Tools:<tool>` 配置、`/internal/<service>-audit/<tool>` 精确路径及 `audit_workloads` 的新增和撤回差异 |
| 客户端 | 输出按接入配置裁剪的 scope、可转发工具、重试名单及版本，随可信客户端包分发。不得包含工作负载凭据或把远程返回的任意新名字加入重试名单 |

差异报告至少给出新增、移除、权限扩大、权限收紧、契约变更和涉及的角色。任何自动生成文件发生手工漂移都应阻断发布。不同组件的清单无需等长，例如客户端可重试集合必须是已批准读取工具的子集，审计登记只列外部业务工具。

## 5. 统一授权如何在请求中生效

### 5.1 同一套规则，按可信事实分层执行

对同一个用户、会话、工具及资源，在授权事实不变时，目录和调用必须使用相同的工具级判断。调用时额外检查参数、一次性委托和数据库策略。**有权使用工具不保证查得到某一行。**

```text
可见工具 = 已激活工具 ∩ 实际实现 ∩ 当前入口允许 ∩ 用户有权使用 ∩ 资源有效
可调用   = 工具级判断通过 且 请求参数、会话与委托仍有效
可返回行 = 获批列投影下，数据库权限和 RLS 允许的行
可重试   = 本地获批重试清单 ∩ 当前可调用的只读工具 ∩ 可恢复的会话错误
```

| 检查点 | 必须取得的事实与处理 |
| --- | --- |
| 入口委托 | 延续 [Identity.Inspect](../src/GenericMcp.Delegation.Host/Identity.cs) 对令牌、签发方、客户端、受众、`sid` 和 `generic.read` 的要求。绑定与租户有效后，按完整工具名检查所有必需 scope、受信声明、服务状态和额度 |
| 统一网关 | 默认拒绝，限制精确后端、工具、scope 和声明。编译器要验证多个 scope 的“全部满足”语义，不能把多个允许分支的并集当成交集。不能表达的条件由入口强制验证并列入测试 |
| 业务 MCP | 独立校验换发票据的签发方、签名、受众、有效期、主体及对应工具权限。只处理登记过的契约。服务身份不得替代用户身份 |
| Generic | 用已验证的 Supabase 主体查询实时角色，结合注册方法、操作、功能开关、资源授权、列白名单和只读限制。调用过滤覆盖 `Extended=false`。对既有 `Reader = 0` 明确执行基础读取规则，禁止用零值旗标判断用户获得额外权限 |
| 数据库 | PostgREST 使用绑定用户身份。表授权、列授权、属主和租户 RLS 均须通过。内省账号、审计账号、委托状态账号不能代替用户读取业务数据 |

`generic.read` 继续作为当前接入的基础条件。让用户仅持业务 scope 登录属于后续身份策略变更，不能由接入某个新服务顺带放开。撤回 Keycloak 用户授权时，应验证令牌内省实际已反映变化。对于仍携带旧 scope 的有效令牌，立即撤销对应登录或在平台拒绝记录中按主体阻断，不能只等待 JWT 自然过期。

### 5.2 让目录、表结构与调用保持一致

现有 [委托转发](../src/GenericMcp.Delegation.Host/DelegationEndpoint.cs) 在兑换后只发送 Supabase Bearer 和可选的 `X-Mcp-Read-Only`。Generic 不能从这枚令牌恢复原 Keycloak 的所有 scope。只给各组件下发相同的静态名单，仍会出现表结构权限和外部目录相互矛盾。

建议采用以下接口，首期只用于第二阶段受信入口。

1. **传递限制上下文。** 委托在内部 mTLS 链路传入当前发布版本、获批策略标识集合、直接或嵌套调用类型和只读限制。用已验证会话派生这些值，绑定本次用户、工具与请求。外部同名头一律拒绝，代理只接受委托证书。缺失、越界或版本不符即拒绝，严禁缺省为全权限。上下文只能缩小 Generic 自身允许的集合。
2. **提供只读能力查询。** Generic 在专用内部监听器增加仅供委托调用的 `POST /internal/capabilities`。输入为当前用户身份和上述限制，返回工具标识、有效资源和版本，不返回业务行或完整用户资料。使用与实际调用相同的判定函数。这样委托无需获得业务表读取权或自行解释 Supabase 角色。
3. **过滤最终目录。** 委托处理 `tools/list` 时将网关聚合结果与用户有效集合相交，业务工具还检查依赖的 Generic 工具是否获批。发现阶段每服务的票据不代表全服务授权。保留 JSON-RPC 请求 ID、分页游标和协议通知，分别测试 JSON 与 SSE。对无法验证的响应拒绝返回目录，禁止把未过滤的上游结果直接透传。工具调用的流式响应沿用现有转发。
4. **约束元数据。** `list_tables`、`list_views` 只返回允许发现的对象。`describe_table` 对无权资源仍返回 `null`，只展示获批列。保留 `Permissions.TableAllowWrite` 与四项 `Can*`。按实际允许的操作投影权限，可新增 `AllowedOperations` 区分查询、统计和导出。允许看结构不自动获得数据读取权。
5. **拒绝旧目录绕行。** 客户端可以缓存展示结果，但服务端每次 `tools/call` 都重新判定。运行时权限源不可用时返回不可用错误，不回退到旧的肯定授权。现有独立 Host 模式使用显式独立配置，绝不能因网关请求缺少上下文而自动切入该模式。

### 5.3 一次库存核对的受限委托

```mermaid
flowchart TB
    C["客户端 · check_stock(itemId, quantity)"] --> D["委托入口 · 登录、绑定、策略"]
    D --> G["网关 · 精确匹配 inventory__check_stock"]
    G --> I["Inventory MCP · 验票和业务参数"]
    I --> X["委托兑换 · 核验调用者和唯一目标"]
    X --> H["Generic · get_stock_items(id)"]
    H --> R["PostgREST · 用户身份与 RLS"]
    I -.-> AU["业务审计入口"]
    H -.-> DB["审计事件"]
    AU -.-> DB
```

- **签发。** 将现有 [Grant](../src/GenericMcp.Delegation.Host/State.cs) 扩展为明确的直接、发现或业务委托。绑定会话、凭据代次、主体、调用服务、源工具、目标工具、策略版本、有效期和参数约束。直接调用保留参数指纹，业务调用把已校验的 `itemId` 固定到目标 `id`。发现票不得兑换业务调用。
- **兑换。** 只接受对应的工作负载证书和独立证明。复核当前策略、主体、租户、绑定、凭据代次与目标，只允许一个非空 UUID 参数。目标参数名来自生成契约，不能对所有表假定都是 `id`。沿用数据库的一次性消费和最终存活检查，嵌套请求强制只读。服务拿不到 Supabase 用户令牌。
- **多工具服务。** 每次调用按确切源工具选择规则。现有发现逻辑按服务去重，首期要求同一服务的发现票可覆盖本次获批工具所需的发现权限。若不同 scope 无法用现有换票方式安全表达，编译拒绝该组合，不能挑第一条规则后向用户放开整组工具。
- **审计。** 成功核对需以同一 `traceId` 找到 `inventory/check_stock` 和 `generic/get_stock_items` 两条对应结果，分别核对各自的 `callId`、阶段、结果和脱敏主体。不要假定两端的 `callId` 相同。拒绝发生在进入 Generic 前时，应有拒绝记录且没有下游成功记录。
- **重连。** WorkBuddy 只对明确允许重试的读取，在上游会话 404 时重新握手并最多重试一次。重试进入完整授权流程并获取新委托。403、未知执行结果和写操作均不自动重放。

### 5.4 审计与运行监控

继续使用 `(service, call_id, phase)` 去重，按本次调用的标识核对。对写入另以操作号关联确认、执行结果与回执。结果审计失败沿用 [ToolGuard](../src/GenericMcp.Core/ToolGuard.cs) 的失败指标与告警，残缺记录不能算验收通过。需要前置审计的操作在意图写入失败时停止执行。

从部署记录关联发布版本、策略版本和服务版本。监控目录差异、拒绝原因、版本不一致、不可用授权源、重复兑换及审计缺失。指标标签只取登记内的服务和工具名，未知统一归类。不得记录 Bearer、委托原文、密钥、完整参数或业务行。

## 6. 两条接入流程

### 6.1 新增业务表

以库存表为例，参考现有 [新增暴露表 SOP](SOP-新增暴露表.md)，改造后按下列顺序交付。

1. **数据负责人准备迁移。** 在隔离库创建 `public.stock_items`，设置 UUID 单列主键、属主、租户和业务约束。明确租户缺失时拒绝访问。检查全部 SELECT 和 ALL 策略及默认授权，分别测试拥有者、同租户他人、跨租户和匿名用户。
2. **批准可见列。** 控制内省角色和 PostgREST 的列权限。生成器、查询、筛选、结构描述和 CSV 采用相同的列清单。显式查询批准列，不能先读取全部字段再依赖客户端丢弃。用额外的 `private_note` 验证所有出口都没有泄露该列。
3. **生成并审查。** 隔离库白名单设 `exposed=true`、`allow_write=false`，目标库保留关闭状态。使用现有生成器做定向预览，连接由环境变量 `MCP_SCHEMA_CONNECTION_STRING` 注入。

```powershell
dotnet run --project tools/GenericMcp.Generator -- --catalog catalog/stock-items.example.json --table stock_items --output artifacts/preview/stock
```

4. **按批准的完整表集重建。** 预览不会清理旧表产物。正式构建从干净目录全量生成，核对模型、四个读取契约和列集合。禁止在只装有一张表的环境直接覆盖其他业务的生成目录。将工具与现有发现能力一起编译到 Generic，提交可复现的差异报告。
5. **受控开放。** 先部署兼容制品及候选配置，再按第 7 节激活。用不同身份核对 `list_stock_items`、`get_stock_items`、`count_stock_items` 与 `export_stock_items_csv`，验证分页、RLS、禁用导出及白名单撤销。
6. **单独撤回。** 关闭该资源的暴露和委托依赖，同时阻断新调用。下一次构建移除失效工具。保留原始表和数据，不能以删表代替下线。

### 6.2 新增业务 MCP

1. **业务团队**提交独立镜像、版本化工具描述、请求与响应样例、错误语义和契约测试。库存核对只使用获批的单次单条读取能力，无需共享数据库账号。
2. **数据负责人**审核读取目的、具体目标、参数映射和授权交集。未支持的参数类型或操作先扩展通用能力，再接入业务，不在委托中加库存特判。
3. **运维**按生成计划创建服务身份、受众映射、独立证书、工作负载证明和逐工具审计凭据。验证出站访问仅限必要的身份服务、委托、审计和基础设施。
4. **流水线**生成路由、代理、网络策略、审计登记和客户端权限配置。在隔离环境比对真实 `tools/list`，验证错误受众、错误参数、跨用户、审计冒用与旧票据。
5. **发布负责人**先开放指定测试身份，确认库存核对的正常与不足结果、不可见结果及双端审计。公共镜像摘要必须与接入前一致。
6. **移除服务**时先撤销源工具和未消费委托，再撤掉目录、换票、路由与网络访问。完成在途审计核对后撤去写入登记、凭据和工作负载。已退休服务无法继续写入，历史审计仍可查。库存表通用读取可独立保留。

## 7. 发布、撤权与回退

### 7.1 发布状态与数据库职责

使用现有 PostgreSQL 保存少量运行状态。[023](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/023_catalog_governance.sql) 已建立发布和撤权对象。数据库不再维护第二份完整工具定义。

| 对象 | 最少内容 | 写入方 |
| --- | --- | --- |
| `mcp_private.catalog_releases` | 环境、发布 ID、清单摘要、上版 ID、审批记录、状态和激活时间。每环境仅一个活动版本 | 受控发布作业 |
| `mcp_private.catalog_heads` | 每环境的活动版本和统一授权代次，串行处理发布、禁用和恢复 | 受控数据库函数 |
| `mcp_private.catalog_blocks` | 服务、工具、资源或主体的拒绝记录，含生效时间、原因和撤销代次 | 授权管理员或应急作业，恢复需留痕 |
| 既有 `mcp_private.audit_workloads` | 逐工具审计准入 | 发布作业只处理当前发布管理的记录 |
| 既有委托状态 | 增加策略摘要和撤销代次校验。对已有密封委托定义兼容读或明确拒绝旧格式 | 委托状态函数 |

委托和 Generic 仅通过受限查询函数读取活动版本及相关拒绝状态。保留委托数据库角色与业务数据的隔离。紧急禁用记录独立于发布，回退不得清除。角色、白名单和会话本身仍以原有存储为准。

### 7.2 发布顺序

1. **生成与比较。** 固定生成器版本、结构快照、Git 提交和镜像摘要。输出可复现的发布包及权限变化。授权扩大需要业务及数据负责人明确批准。
2. **准备。** 先做向后兼容迁移，准备逐工具审计入口、网络、身份及候选制品。新资源未激活前不可经外部目录访问。避免直接修改正在使用的挂载文件。
3. **预检。** 在隔离环境使用相同模板。对候选版本检查所有副本、后端工具契约、证书映射、网关选择和授权集合。健康检查通过不等于工具可用。
4. **切换。** 对新增工具先让下游具备能力，入口最后放行。对移除或缩权先设拒绝记录。发布作业在事务中比较上版 ID，再切换活动版本与相应白名单。各组件按同一发布 ID 处理请求。无法同时加载两版时采用独立候选部署和入口切换，不假设 ConfigMap 更新能跨服务原子生效。
5. **复核。** 新旧副本混跑时，找不到匹配版本的请求拒绝或返回暂不可用，不能回退到更宽松规则。保留上一版制品和配置。确认旧请求排空后再撤除旧资源。

### 7.3 运行时撤权

- 拒绝记录生效后，目录、签发、兑换和执行前检查都读取当前状态。可分别禁用服务、工具、资源和主体。每个环境共享一个单调递增的授权代次，任一变更都会使该环境所有旧票失效。解除禁用也不能使旧票复活。
- 将最后一次权限检查作为请求放行边界。在撤权提交之后才进行该检查的请求必须拒绝。已送往数据库的请求可能完成，应保留审计，不承诺撤回已经返回的数据。
- 委托消费时在同一数据库事务检查当前代次与可消费状态。消费后再核对会话存活、绑定、凭据代次和执行权限。状态源故障时不得用缓存放行。
- 业务服务下线后拒绝旧凭据。需要处理在途结果时，先停止新增调用并排空，再移除审计登记。紧急吊销凭据导致未交付的审计事件必须告警并对账。

### 7.4 失败回退

| 触发条件 | 处理 | 恢复证据 |
| --- | --- | --- |
| 候选清单或实际契约不一致 | 停在预检，保持旧版本活动 | 旧用户目录与调用结果不变 |
| 新表导致查询异常或暴露多余字段 | 立即禁用该资源和依赖工具，恢复上一版 Generic 制品和配置 | 新旧会话均看不到该资源，其他工具可用 |
| 新业务服务或审计链路异常 | 阻断该服务，恢复旧路由、委托和审计配置，独立回退业务镜像 | 旧票、旧证书与缓存工具均不可继续调用，其他服务可用 |
| 多组件版本不一致 | 停止放量，切回已验证的完整发布包，按新代次重新激活 | 各副本报告一致的版本，重新握手和权限矩阵通过 |

回退保留已生效的撤权、审计、业务数据及兼容数据库结构。不得恢复被撤销的密钥、覆盖用户最新授权或把历史镜像的默认权限直接当作当前权限。

## 8. 如何彻底移出订单特例

| 当前特例 | 迁移路径 | 删除旧分支的条件 |
| --- | --- | --- |
| 固定读写工具名及回执排除项 | 将现有 7 项 Generic 读取、1 项业务核对和独立写入能力分别建模。委托按操作类型和目标记录判断 | 新旧规则对已批准案例决策一致，所有未知和未启用工具拒绝 |
| Order 独有的 `WORKLOAD_KEY`、`Audit:OrderIngressKey` 和旧路径 | 迁到逐服务证明、逐工具审计配置及 `/internal/order-audit/check_order`。更新 Order 发送端和代理，旧格式仅在受控迁移期兼容 | 所有副本切换，旧入口无流量且旧凭据撤销。新旧配置冲突时拒绝启动 |
| `AtomicOrderWrites`、`mcp_order_revision`、`mcp_apply_order`、`mcp_order_receipt` | 定义通用的写入策略接口，分别提供版本读取、确认后原子执行和回执查询。订单适配器及其注册由独立业务包提供，公共库不引用订单类型。构建时显式选择获批适配器，不从清单执行任意 RPC | 订单专属环境通过确认、并发版本冲突、回执归属、结果丢失和逐笔对账。无适配器时保持禁用，异常不得降级为普通 DML |
| 订单建表、策略、示例登记和可选 RPC | 新装使用独立平台基线，按需叠加订单示例。将 [001](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/001_exposed_tables.sql)、[005](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/005_read_only_launch.sql)、[009](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/009_tool_rbac.sql) 及审计演进中的通用定义与订单数据分离。旧库通过向前迁移对齐，保留历史脚本 | 空库无需创建占位订单表。旧库升级后角色、会话、委托与历史审计满足兼容要求 |
| 订单专用部署与固定数量断言 | 生成配置按组合选择服务。保留原始订单环境作为固定回归样例，通用测试按身份对比确切工具集合 | 无订单配置可以单独构建、部署和验证。加入或移除业务服务无需修改通用测试逻辑 |

**写入能力独立放行。** 只读版本不能因为拆出订单适配器而开放新增、修改、删除或回执查询。已有扩展环境要保留原工具名及确认语义，确认首轮与执行轮都重新授权。旧确认在策略切换后必须失效。写入功能可以晚于只读版本验收，但公共组件仍含订单特判时，不能宣布整个解耦专项完成。

## 9. 分步实施与交付物

| 顺序 | 建议拆分的 PR | 评审与退出条件 |
| --- | --- | --- |
| 1 | **冻结现有契约，生成只读登记快照**。新增 Schema、订单样例、工具描述导出和差异报告 | 不改变运行行为。对照实际 SDK、委托、网关和 WorkBuddy。能有意删掉一条路由或篡改一个字段使 CI 失败 |
| 2 | **[统一 Generic 授权](Generic-MCP-统一授权与列投影.md)**。改造生成器、列投影、目录、调用过滤、表权限和内部能力查询 | 增加库存表无需新增手写运行时代码。非扩展模式、缓存工具及隐藏列测试通过 |
| 3 | **[委托与网关联动](Generic-MCP-委托服务与网关联动.md)**。发布编译器生成直接和嵌套规则、代理、身份配置与客户端清单 | 先并行计算旧、新决策并记录差异，仍由旧规则执行。差异归零或逐项批准后切换，禁止将两套允许集合取并集 |
| 4 | **[业务接入与审计](Generic-MCP-独立业务接入与退出.md)**。迁移 Order，复用 `review` 多工具用例，加入 Inventory，验证服务独立退出 | 接入前后公共镜像摘要不变。跨服务凭据、双端审计、撤销和回退验证通过 |
| 5 | **[拆分数据库和订单专用写入](Generic-MCP-数据库基线与写入扩展.md)**。建立无订单基线，完成独立扩展包与旧配置迁移 | 无订单构建及全新部署通过，旧库可升级。公共代码中的订单专用路径清零，原可选写入单独验收 |
| 6 | **[交付与治理](Generic-MCP-交付与治理.md)**。检查清单漂移，完善接入 SOP、发布记录、撤权和整体回退演练 | 新接入仅改业务资产和获批配置。清理兼容入口，归档下表证据 |

第 1 步使用当前 8 个工具冻结基线。CI 核对两种 Generic 配置、Order 下游调用、委托、网关和客户端。后续步骤仍需验证在线授权、真实部署以及业务独立接入能力。

## 10. 验收矩阵

以下是完整改造的验收要求。第 1 步仅覆盖 A01 中现有工具的离线校验与部分反例，第 2 步已使用生成的库存测试样例验证 Generic 单表和多表组合。第 6 步已在本地 PostgreSQL 核验库存表及 RLS，使用测试身份和模拟 PostgREST 传输。完整集群演练尚未执行。数量用于辅助核对，验收应逐项比较工具名、参数、权限和结果。

### 10.1 示例身份与目录

假定各身份已绑定、均有 `generic.read`、订单环境基线包含 7 项 Generic 读取，未单列的权限均未授予。库存核对还要求 `pilot=enabled`，表读取开关及导出开关均开启。

| 部署与身份 | 预期目录 | 必须验证的拒绝 |
| --- | --- | --- |
| 原订单环境，基础用户 | 7 项 Generic 读取 | 手工调用订单核对或任何写入均拒绝 |
| 原订单环境，加 `order.check` 与 pilot | 原有 8 项 | 不增加回执或写工具 |
| 叠加库存，基础用户仅加 `inventory.read` | 7 + 库存单条、列表和计数，共 10 项 | 不可导出库存，不可调用库存核对 |
| 叠加库存，仅加 `inventory.check` 与 pilot | 仍为 7 项 | 缺少库存读取权，不能通过业务工具绕过，元数据不可见 |
| 叠加库存，拥有以上全部读取、导出、两种核对和 pilot 权限 | 8 + 4 + 1，共 13 项 | 不得读取他人或跨租户记录 |
| 无订单全新环境，拥有全部库存权限及 pilot | 3 项发现 + 4 项库存读取 + 1 项库存核对，共 8 项 | 逐名检查无任何订单工具、路由、凭据和表依赖 |

### 10.2 必须保留的证据

| 编号 | 测试与通过条件 | 交付证据 |
| --- | --- | --- |
| A01 | 用相同输入生成两次，摘要相同。故意引入漏配、同名、错误参数、权限扩大、错误委托目标，校验按预期拦截 | 契约快照、差异报告及反例日志 |
| A02 | 空库仅安装平台与库存。先上表、再上业务 MCP、再撤业务 MCP。全程不创建订单对象 | 数据库对象清单、Git 差异、公共镜像摘要及各步工具集合 |
| A03 | 逐个调用已批准工具。验证同租户不同用户、跨租户、缺失租户、脱敏列、单条不可见、分页、计数及 CSV 内容一致 | 目录、只读提示、脱敏返回和同批次数据对账 |
| A04 | 分别撤销角色、scope、表白名单、业务服务和导出权限。同会话、缓存旧名字、旧委托和重连后均不再放行。重新授权后旧票仍无效 | 撤权生效时刻、授权代次、每次调用结果和拒绝记录 |
| A05 | 错误受众、跨用户会话、错误证书、错误参数映射、冒用审计工具均拒绝。对同一张票用同步屏障同时发起 100 个独立兑换请求，恰好一个成功 | 发起与到达时间、成功数、拒绝原因、单次消费记录和下游执行次数 |
| A06 | 使用本次请求的 `traceId` 和各端 `callId` 核对成功、差异、拒绝及审计故障。写操作另核对 `operationId` | 双端记录与缺失告警，禁止用历史总量代替 |
| A07 | 同服务两个工具使用不同授权时不串权。测试 JSON 与 SSE、游标、令牌续期、会话 404、403 和策略切换 | 两身份协议记录、重试次数和真实桌面客户端复核记录 |
| A08 | 从 PR #7 基线升级，在隔离 k3s 演练候选失败、混合版本、状态源故障、业务独立移除和整体回退 | 发布前后版本、撤销保留证明、历史审计可查及恢复后的逐项调用结果 |

将契约校验、限定范围的订单依赖检查、自动化回归和文档构建纳入 [CI](../.github/workflows/ci.yml)。依赖检查覆盖公共源码、通用模板及客户端执行逻辑，排除历史迁移和明确的业务样例。识别确切工具名、开关、密钥分支、RPC 和类型引用，避免把 SQL 的 `ORDER BY` 误报成订单依赖。

**最终签收以一次独立接入为准。** 由未参与公共框架实现的业务团队按照 SOP 完成新表和新服务的接入、授权、审计、撤权与移除。评审人只需核对变更范围、发布差异和以上证据，即可判断下一项业务能否沿用同一路径。
