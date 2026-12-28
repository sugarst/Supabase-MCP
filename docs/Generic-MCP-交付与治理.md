# Generic MCP 交付与治理

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

> 当前独立 K3s 发布使用[独立部署输入与分批说明](../deploy/k3s/overlays/README.md)和[冷启动验收标准](Generic-MCP-数据库连接与K3s冷启动治理技术方案.md)。下文旧版脚本及升级步骤仅供追溯。

**本轮完成本地与离线验收，保留隔离 k3s 待验项。** 现有开发入口没有切换。第六阶段把一次变更分成候选生成、权限复核、独立审批、激活、运行时撤权和回退。每一步都要能关联到同一份发布记录。写入按[写入扩展指南](Generic-MCP-数据库基线与写入扩展.md)另行验收。

## 1. 从哪一步开始

| 任务 | 提交与复核内容 | 放行条件 |
| --- | --- | --- |
| 接一张表 | [表接入 SOP](SOP-新增暴露表.md)、数据库迁移、RLS、列授权、生成代码、SDK 快照与数据登记 | 目标库先关闭暴露，确认不同身份的读取结果和所有输出列 |
| 已有数据能力上接一个业务 MCP | [业务接入与退出](Generic-MCP-独立业务接入与退出.md)、独立服务、契约、授权映射和发布序列 | 只允许登记的下游查询。对照上一版复核公共镜像、业务身份与逐工具审计 |
| 临时撤权 | 选择主体、表、工具或服务，登记原因单号和当前代次 | 先阻断新增调用，再核对在途调用和缓存旧工具。解除禁用需另留记录 |
| 退回上一组能力 | 用已验证的制品和当前授权生成更高修订号，重新审批 | 保留现有撤权、数据、会话状态和全部审计历史，复核旧票不可复用 |

### 表和工具的登记

[独立库存](../catalog/business/inventory-only.json)和[组合示例](../catalog/business/services.json)分别登记数据和服务。`data.profile` 是 `catalog/` 下的只读投影文件名。`data.resources` 中的每个表都有 `table`、`snapshot`、`read` 和 `export`。例如 `stock_items` 使用 `stock` 快照、`inventory.read` 和 `inventory.export`。采集端将实际 SDK 的 `[{operation,sdk}]` 写到 `MCP_CATALOG_OUTPUT/stock.json`，审核基线在 [stock.v1.json](../catalog/business/stock.v1.json)。两者必须逐项相同。新增表应使用自己的快照名。

1. 在隔离生成库核对所有者、租户、缺失租户、列权限和白名单。按[统一授权与列投影](Generic-MCP-统一授权与列投影.md)生成并审查整个目标表集。将授权范围收窄到所需列。清理历史文件时使用独立输出目录。
2. 同步投影与数据登记。当前编译模板支持公开 schema 下的小写表名、单列 UUID 主键 `id` 和列表、单条、统计、CSV 四种只读操作。表集、操作、名称、只读提示、主键类型和权限下限必须相符。元数据至少要求入口与表读取 scope，导出另需独立 scope。任意视图、复合键和自由 SQL 不在此模板内。
3. 将新快照采集加入测试，执行离线复核。新表需要重新构建含生成代码的 Generic。已有表上新增业务服务只需登记 `contracts` 和新一版 `releases`、提供自身实现与证据。每版声明完整服务集合。隔离用的 `review` 业务不进入交付包。
4. 平台构建可指定已审查的生成目录。只从可信构建输入编译 C#，目录中不得混入旧文件。`McpGeneratedDir` 与旧样例开关 `IncludeStockExample=true` 不能同时使用。下例使用现有库存生成代码，默认兼容构建仍保留原有订单扩展。

```powershell
$generated = (Resolve-Path samples/InventoryMcp/Generated).Path
dotnet publish src/GenericMcp.Host -c Release -p:McpProfile=Platform "-p:McpGeneratedDir=$generated" -o artifacts/platform/generic
dotnet publish src/GenericMcp.Delegation.Host -c Release -p:McpProfile=Platform -o artifacts/platform/delegation
```

## 2. 本地复核与候选证据

按[契约检查指南](Generic-MCP-只读工具契约与差异检查.md)准备 .NET 10、PowerShell 7、Node.js 24、锁定依赖和带 Kustomize 的 kubectl。数据库检查另需本机 PostgreSQL 的 `initdb` 和 `pg_ctl`。在仓库根执行。下面的 `run-XXXXXX` 替换为本次命令打印的目录。离线演练不需要 kubeconfig。

```powershell
npm --prefix tools/GenericMcp.Catalog run verify
node tools/GenericMcp.Catalog/check-overlays.mjs
$env:MCP_CATALOG_OUTPUT = (Resolve-Path 'artifacts/catalog/run-XXXXXX').Path
$env:MCP_PG_BIN = (pg_config --bindir)
dotnet restore tests/DatabaseChecks/DatabaseChecks.csproj --locked-mode -p:McpProfile=Platform -p:IncludeStockExample=true
dotnet run --project tests/DatabaseChecks -c Release --no-restore -p:McpProfile=Platform -p:IncludeStockExample=true
```

[采集脚本](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/GenericMcp.Catalog/capture.mjs)运行 SDK 快照测试和反例。[离线演练](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/GenericMcp.Catalog/rehearse.mjs)使用合成镜像摘要，执行 `kubectl kustomize`，比较部署集合、容器、镜像、工具名、权限与文件摘要。每次采集目录仅留一次演练，避免误用历史报告。完整单元测试、业务测试、治理检查与文档构建按 [CI](../.github/workflows/ci.yml)执行。

| 离线样例 | 完整权限下的工具上限 | 核对内容 |
| --- | --- | --- |
| `inventory-only` | 7 → 8 → 7 | 新增和移除 `inventory__check_stock`，保留三项发现与四项库存读取。三版共校验 59 个清单内文件 |
| `business` | 12 → 13 → 12 → 13 | 保留订单与库存读取，在新代次恢复库存核对。四版共校验 88 个清单内文件 |
| `rehearsal-*/review.json` | 逐版列出精确工具名 | `offlineOnly=true`，`sourceBase` 只表示当前 Git 基点。计划强制标记 `dirty=true`，禁止直接激活 |

[数据库检查](../tests/DatabaseChecks/Program.cs)仅在临时目录创建三个回环 PostgreSQL 实例，不接受现有业务库连接串。[库存计划检查](../tests/DatabaseChecks/DeliveryCheck.cs)将本次离线报告中的三版数据参数化传给临时库，审批编号和审计事件均为测试样本。它不执行报告里的脚本。未设置 `MCP_CATALOG_OUTPUT` 时仅运行内置数据库场景，不验证生成报告。

## 3. 准备可审批的发布计划

1. 从干净的受审提交重新采集证据。将 `MCP_CATALOG_IMAGES` 指向外部复核的 JSON 镜像锁。键含 `generic`、`delegation`、`gateway`、`edge`、`postgrest` 及该序列的全部业务服务，值为 `sha256:` 加 64 位小写十六进制。已由镜像锁生成过的目录不可覆盖。
2. 指定本次采集目录，执行以下操作。下例选择纯库存，组合候选省略 `--inventory-only`，目录为 `business-pinned`。`request.json`、审批文件、报告和 SQL 存放在候选目录外的受控位置。示例路径位于 Git 已忽略的本地制品目录。

```powershell
$env:MCP_CATALOG_IMAGES = (Resolve-Path 'artifacts/approval/images.json').Path
node tools/GenericMcp.Catalog/business.mjs --inventory-only
node tools/GenericMcp.Catalog/delivery.mjs plan artifacts/approval/request.json
```

首次受控发布的请求示例如下。路径相对执行目录，替换采集路径、环境和修订号。`visibility` 仅列实际需要翻转的只读白名单项。已有可见表保持不变时传 `{}`。

```json
{
  "environment": "lab",
  "profile": "inventory-only",
  "revision": 1,
  "directory": "artifacts/catalog/run-XXXXXX/inventory-only-pinned/r1",
  "previous": null,
  "visibility": {"stock_items": true}
}
```

后续 `previous` 必须指向实际在用的归档目录，格式为 `{"directory":".../r1","manifestSha256":"..." }`，摘要从活动台账读取。不能直接信任待验目录里自行计算的值。[计划工具](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/GenericMcp.Catalog/delivery.mjs)重编两次，按预期摘要校验文件和目录边界，拒绝额外文件、非普通文件、内容漂移、错误退役计划和修订号倒退。仅改变业务接入集合且数据投影不变时，公共镜像摘要必须一致。

- `changes.before/after` 给出各工具的必要权限，含依赖的 Generic 操作。`expanded` 表示减少必要条件，`restricted` 表示增加条件。替换一个条件可能同时出现在两栏。
- `added/removed`、`remapped`、`contracts` 分别标出工具增删、映射变化和 SDK 描述变化。`resources` 列出列增删和元数据条件差异。结合前后投影、实际 RLS、身份系统配置与授予记录评估影响。静态比较不能推导具体用户能看见多少行。
- `generic.json.releaseId` 标识数据投影，`manifest.json.releaseId` 还带 `-rN`。检查 `record` 中的环境、前版、修订号、源码提交、投影、策略和清单摘要。归档 `planSha256`、镜像锁、渲染结果和业务身份变更计划。
- 业务和数据负责人分别核准同一份计划，提供 `{"planSha256":"...","businessApproval":"BUS-123","dataApproval":"DATA-456"}`。两个引用必须不同。工具检查引用格式和计划一致性，审批人身份、职责分离和授权有效性由外部审批流程核实。

```powershell
node tools/GenericMcp.Catalog/delivery.mjs activation artifacts/approval/request.json artifacts/approval/approval.json
```

命令仅打印事务 SQL。它会重新规划并拒绝脏工作树、过期批准或相同的审批编号。不得把输出直接串接到目标库。仅在下节预检完成后，由受控发布作业核验审批记录并应用。示例镜像仓库和域名为占位值。环境覆盖层、Secret 引用、实际仓库和最终渲染摘要需另行核对，不能手工改写候选内容。

## 4. 准备数据库和工作负载

- 新库使用[平台安装入口](migrations/platform/install.sql)，已含治理对象。完成 021 的旧库依次执行 [022](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/022_platform_upgrade.sql)、[023](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/023_catalog_governance.sql)、[024](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/024_identity_guard.sql)、[025](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/025_personal_tokens.sql) 和 [026](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/026_portal_sessions.sql)，仅补缺失版本。[M2 的令牌开关](MCP-统一认证-M2-个人访问令牌.md)与目录发布分开控制。启用主体撤权另按 [M1 切换步骤](MCP-统一认证-M1-身份状态与撤权.md)执行。迁移与首次激活分开。治理、身份与表登记在同一库中。环境名只隔离治理台账，白名单仍是库级共享数据，独立环境应隔离数据库。
- `mcp_catalog_publisher` 通过 `publish_catalog` 激活，`mcp_catalog_operator` 通过 `set_catalog_block` 变更禁用状态，`mcp_audit_reader` 查询历史。分别委派给受控账号，不向业务 Pod 授予管理角色。`mcp_readonly` 通过 `catalog_state` 取得匹配摘要的代次和适用拒绝项，委托登录通过 `mcp_identity.apply` 访问状态。
- 按 [身份与网络准备步骤](Generic-MCP-独立业务接入与退出.md)准备业务配置和证书。部署角色复核 `prepare.sql` 的逐工具登记。核对真实身份系统、镜像、证书、客户端 scope、数据库出站、工具和审计路由。`catalog-approval` 提供 `environment` 和 `delegationSha256`。`catalog-verification` 提供 `delegationCertificateSha256`。在隔离候选副本上加载完整且不可变的配置。
- 委托使用 `CATALOG_MODE=enforce` 和正修订号，`CATALOG_ENVIRONMENT`、`CATALOG_GENERIC_SHA256` 分别绑定环境和投影。`CATALOG_SHA256`、`CATALOG_APPROVED_SHA256` 均匹配本版委托策略。Generic 设置 `Catalog__Environment`、`Catalog__DelegationSha256`、`Catalog__Sha256`，使用 `Catalog__DelegatedOnly=true` 和 `Catalog__ComparisonOnly=false`。影子比对及无修订号的兼容设置不参与本次激活。

**首次激活是兼容边界。** 同一身份库一旦有活动发布，所有无环境和代次的旧委托签发、兑换与存活检查都会被拒绝。预先验证支持治理的回退制品。首次切换前暂停旧入口并排空，禁止假设旧版和受控版本可在同一活动库同时放行。保留兼容代码供尚未迁移的环境使用。清理旧凭据、挂载和路由需等流量归零并完成审计核对。

### 激活与复核

1. 先准备后端。新增能力入口最后开放，缩权先禁用相应对象。受控作业核对本次计划和独立审批，再应用上一步输出。发布事务锁定环境头，复核前版 ID 和清单摘要、修订号及白名单状态。目标表须存在、`allow_write=false` 且可见性确实发生变化。任一条件失败整笔回滚。
2. 发布成功后核对 `catalog_heads`、`catalog_releases` 和各副本加载的实际摘要。数据库原子切换不包含网关、证书和身份系统。候选未就绪时保持入口关闭。状态缺失、摘要错配或代次过期时拒绝请求，不沿用旧许可。
3. 仅向获批测试用户开放。核对新旧会话、真实工具目录、直接调用和嵌套调用。每次成功调用按同一 `traceId` 及两端不同 `callId` 对账，入口拒绝不能有下游成功记录。写操作另核对 `operationId`。缺失、迟到、重复和待定结果要保留并处置。日志不写令牌、凭据、完整参数或业务行。

在隔离环境运行 `tests/k3s/lab.py contracts` 时，按部署模式预先指定审计链。启用委托能力查询的治理部署将环境变量 `LAB_EXPECT_CAPABILITY_AUDIT` 设为 `1`。每次订单核对应有 `generic/internal/capabilities`、`generic/get_orders`、`order/check_order` 各一条成功结果，三条记录的 `traceId` 相同、`callId` 各异。旧部署未启用能力查询时保持默认值 `0`，严格检查后两条。测试仅核对本轮返回的八个追踪号，缺失、额外事件或重复调用号均判失败。

```sql
select h.environment, h.epoch, r.release_id, r.revision, r.previous_id,
       r.manifest_sha256, r.plan_sha256, r.policy_sha256, r.generic_sha256,
       r.source_commit, r.business_approval, r.data_approval, r.activated_at
from mcp_private.catalog_heads h
join mcp_private.catalog_releases r using (environment, release_id)
where h.environment='lab' and r.retired_at is null;
```

## 5. 撤权、退出和回退

每个环境维护一个递增的 `epoch`。激活、禁用和恢复都会令该环境的所有旧票失效，包括未直接受影响的工具。未被禁用的用户可以重新获取委托。业务身份授权、scope、数据库 RLS、白名单和账号撤销继续独立生效。需要立即阻断已有令牌时，先登记禁用，再处理身份系统变更。

| kind | target 示例 | 影响 |
| --- | --- | --- |
| `service` | `inventory` | 该服务全部工具，保留直接库存读取。禁用 `generic` 会阻断整个受控数据入口 |
| `tool` | `generic__get_stock_items` | 指定工具及依赖它的业务核对 |
| `resource` | `public.stock_items` | 表的发现、数据读取与依赖工具 |
| `subject` | 64 位小写十六进制摘要 | 对已验证的 Supabase 用户 ID 转小写后取 UTF-8 的 SHA-256。禁止使用令牌、邮箱或 Keycloak 用户名 |

以下仅示意操作顺序。执行前从台账读取当前代次，替换示例中的 `6`。原因填无敏感信息的工单引用。若其他操作先提交，旧代次将被拒绝，须重新复核。恢复时经独立确认后用 `false`、最新代次和新工单追加记录。

```sql
select mcp_private.set_catalog_block(
  'lab','service','inventory',true,'INC-123',6
);
select distinct on (kind,target) kind,target,blocked,epoch,reason_ref,changed_at
from mcp_private.catalog_blocks
where environment='lab'
order by kind,target,epoch desc;
```

委托消费与撤权通过环境头上的数据库锁协调。签发和兑换均校验当前状态。Generic 复核主体、环境、来源、摘要和代次。目录返回前再校验代次。已在最终检查通过后送出的请求可能完成，须核对结果。

- **独立退出**。先禁用目标服务，关闭新请求并排空。发布移除服务的版本，核对目录、缓存旧调用、客户端与网关。审计补齐后按 `after-drain.sql` 仅撤指定服务和工具的登记，再撤换票、凭据、网络和工作负载。历史审计应仍可查。仅在重新审批并验证后解除禁用。
- **失败回退**。激活前失败保持当前版本。激活后失败先限流或封闭相关入口，选择已验证的完整制品，使用当前前版摘要和更大的修订号重新生成、审批与激活。恢复旧能力时保留最新拒绝记录。禁止重放旧策略摘要、恢复旧凭据或覆盖身份库。若回退需要改动表可见性，显式写入 `visibility`。再次握手并逐项核对后恢复入口。

## 6. A01～A08 验收范围

依据[技术方案](Generic-MCP-业务解耦与统一工具登记授权技术方案.md)区分证据来源。以下结果仅覆盖当前工作区的本地和离线验证。

| 编号 | 本轮已核验 | 放行前仍需补充 |
| --- | --- | --- |
| A01 | 8 项冻结契约、双次生成、文件校验、权限与列变化、过期审批和错误授权反例 | 以干净提交和真实镜像锁重建候选，独立审批 |
| A02 | 空库无订单，库存三版计划在临时库切换，七版模板离线渲染。第二张表使用合成 SDK 快照验证登记 | 实际 Pod 镜像及新表、独立业务服务的完整接入与退出 |
| A03 | 本机 HTTP 逐项调用 7 个库存通用工具，测试身份、Supabase SDK、模拟 PostgREST 传输与真实 PostgreSQL RLS。核对同租户他人、跨租户、缺失租户、隐藏列、分页和 CSV | 真实身份、PostgREST 和网关下复核各权限组合 |
| A04 | 服务、工具、资源、主体禁用，真实数据库并发撤权，缓存旧调用被拒，解除禁用后旧票仍无效 | 多副本及真实角色、scope、导出权撤销，旧会话和重连复核 |
| A05 | 认证、映射、审计反例，100 个进程内兑换上下文同步放行，1 次成功、99 次拒绝、1 次下游能力查询 | 多副本网络请求的到达时间、单次消费与下游执行记录 |
| A06 | 真实审计账号写入测试事件，按追踪号与两端调用号核对成功、拒绝和退役留存。写入对账覆盖提交后丢响应 | 跨服务真实调用、差异和故障告警逐笔核对 |
| A07 | 多工具隔离、JSON、SSE、游标、续期、404、403 与在途目录切换自动化 | 用两种身份和真实 WorkBuddy 客户端复核 |
| A08 | 临时库升级、失败事务回滚、旧策略拒绝、状态源故障反例、回退保留撤权与历史审计 | **隔离 k3s 待验**。从 PR #7 对应部署升级，演练候选失败、混合副本、独立移除、状态源中断和整体回退 |

集群验收应归档环境与命名空间、提交、前后发布记录、实际镜像摘要、各副本状态、脱敏目录和调用记录、拒绝与恢复时间、逐笔审计、回退后复测结果。由未参与公共框架实现的业务团队按本文独立接入并签收。保留现有入口和兼容路径直到完成这些检查。
