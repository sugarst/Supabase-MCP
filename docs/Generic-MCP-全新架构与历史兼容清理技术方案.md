# Generic MCP 全新架构与历史兼容清理技术方案

**状态**　C0 仓内盘点和 C1 已提交，[C2～C5 首批实现](https://github.com/sugarst/Supabase-MCP/commit/ab86eaa)已提交，并已补充离线验证。C6 真实环境暂跳过，C7 禁止发布。基线为 [main 的 0020a08](https://github.com/sugarst/Supabase-MCP/commit/0020a08621229d6687fc116809a7e40421748a86)，已包含 .NET 10 工具迁移 PR #14。下文的现状描述以该提交为准。执行记录单独列出，未取得证据的验收项均保持待确认。

## 本轮执行记录

| 阶段 | 已核验内容 | 未闭合事项 |
| --- | --- | --- |
| C0、C1 | [09ec4fa](https://github.com/sugarst/Supabase-MCP/commit/09ec4fa79c352092597bdab890809e96d0561cb3) 覆盖仓内处置清单、单一 SDK 和模板契约。31 个项目核验 MCP 三包精确版本，覆盖重复包名、缺包及多目标框架错版反例。 | 外部消费仓、存量发布和数据清单仍需责任人签收。 |
| C2 | 空平台仅有三个发现工具。独立登记测试在无订单输入时生成八个工具并生成发布计划。仅复制 Core、Tools、Host 三个项目即可独立发布，空目录在本机及断网运行时容器中均验证为三个工具。带批准投影的 Host 已发布到本地临时目录。拒绝旧构建属性、额外文件、摘要错配、重复登记及快照漂移。发布前由编译出的 Host 复核投影，已验证摘要匹配但列不一致时不会交付。 | 正式镜像需按目标库重新生成投影并复核最终镜像内容。 |
| C3 | 只读宿主、内部独立签发、受保护的状态入口、逐工具审计和空库模块已接入。断网 PostgreSQL 18 临时容器已运行空平台、库存和订单扩展的 SQL 回归，包括租户隔离、撤权、令牌、门户和审计。 | 完整 DatabaseChecks 已在本机断网容器通过。真实身份提供方、目标库与集群链路待 C6。 |
| C4 | 规范化候选重放、镜像与副本漂移拒绝、全新账本、Windows 自包含包及清单与策略同时替换的拒绝测试。移除固定订单部署和影子覆盖。十组归档按批准策略核对签发端、接收端与每个工作负载的逐工具凭据。 | 桌面端真实登录、证书及自动续期待 C6。 |
| C5 | 限制 PATH 的离线流程、清单退役门禁、M0～M4 实际归档渲染模拟、F4 合成场景、账本竞争与中断恢复。断网容器执行及清理通过，集群命令以替身核对目标、命名空间所有权和失败清理。M4 已复跑离线审批预检与计划漂移反例。 | 集群运行还依赖环境侧预审的基础资源和探针镜像。缺少这些输入时不得宣告真实编排通过。 |
| C6、C7 | 保留验收门禁及发布核对清单。 | 本轮不操作外部环境、不切流、不发布包或镜像。 |

历史章节中的文件名、示例版本和风险描述用于说明原始基线。旧报告链接固定到清理前提交，仅供追溯。当前命令、审批输入和业务撤出检查见第 5.2～5.4 节。

## 1. 决策摘要

建议把下一次平台交付作为新的起点。允许破坏预览版接口，业务仓按新 SDK 重编，使用新配置、新审批和空库安装。生产交付只有一条路径，不提供旧命令别名、旧包加载、兼容构建、双读双写或检测失败后自动降级。历史事实保留在 Git 和受控档案中，常规构建不依赖历史提交。

| 需要决定的问题 | 建议与直接影响 |
| --- | --- |
| 已有业务能否原样接入 | 取消这一承诺。旧 DLL、旧源码、旧模板锁、旧审批及旧配置都不作为新版本验收输入。需要的业务用当前模板重建或显式改造，重新测试、签发和登记。 |
| 通用宿主是否自带订单 | 取消默认注入，删除两个构建模式的分叉。空平台不声明订单、库存或任何客户工具。示例作为独立消费者和可选测试数据存在。 |
| 如何处理写入 | 当前治理目录为只读，首个新基线继续只读。保留通用写入保护和独立扩展验证，业务写入须有单独获批的写契约和执行边界。切换前若仍需在线写入，必须先补齐该能力并通过验收。 |
| 数据和桌面客户端怎么办 | 仅支持全新安装和当前客户端。需要保留的数据须另做一次性、可对账的导入。旧终端须换包，旧授权重新建立。本文不授权清库、撤销线上凭据、下架已发布包或改动现网。 |
| 是否去掉所有版本与历史记录 | 保留当前契约版本、审计留存、审批链、密钥轮换、已批准制品回退和协议协商。取消为旧实现提供服务的执行分支。 |
| MCP 版本 | **ModelContextProtocol 系列 NuGet 必须为 2.5.0**。C1 已在声明、锁、打包和消费端加入独立校验。 |

### 1.1 三种验证分别怎么处理

1. **删除跨历史预览版兼容验证。** [Test-PreviewCompatibility.ps1](https://github.com/sugarst/Supabase-MCP/blob/0020a08621229d6687fc116809a7e40421748a86/tests/phase2/Test-PreviewCompatibility.ps1) 取出 `3b5d7d2`，重建 F1 的 Contracts、Client、Hosting，检查 API、旧 Host 不重编换 DLL、旧源重编和冻结输出。[B12 记录](业务MCP定开框架-F0-F3实施与验收.md) 涉及同为 `preview.1` 的两份快照。当前 [CI](../.github/workflows/ci.yml) 没有执行该脚本。取消这项约束，无需为了旧二进制保留重载。
2. **保留独立消费验证。** [Test-Standalone.ps1](../tests/phase2/Test-Standalone.ps1) 把当前订单和库存示例复制到临时目录，用当前包锁定还原并测试。继续要求离开主仓即可运行，移除固定历史快照和旧模板依赖。
3. **结束迁移期的双实现对照。** 现有 Python、Node.js 与 .NET 并跑、旧账本互读、历史回执复核属于迁移证据。将有效断言转为独立的当前契约测试，历史结果不再决定新接口。既有报告不改写为新架构的验收结果。

### 1.2 目标调用链

- **构建**　受信 NuGet 源 → .NET 10 与 `.slnx` → 独立业务仓 → 当前 SDK 契约采集 → 服务及工具登记 → 单一目录编译器 → 不可变候选与审批。
- **运行**　客户端 → 统一入口与委托认证 → 内部网关 → Generic 或独立业务 MCP。业务访问数据须按已登记规则经委托调用 Generic。业务 Pod 无数据库凭据、无数据库出口。身份绑定、工具权限、资源投影与 RLS 同时生效。
- **发布**　当前空库基线 → 准备工作负载与审计登记 → 校验策略、镜像和渲染摘要 → 发布当前目录 → 激活、对账、排空和撤出。每个目标只有一个写入方。
- **测试**　订单、库存、合作方、双工具和隔离部署均作为独立输入。换成未在源码出现的服务名也能完成整条链。

以下以 C0～C7 标识本次清理阶段，区别于原工具迁移 P0～P6、SDK F0～F4 和统一认证 M0～M4。各阶段在隔离分支上推进，中间产物禁止上线。旧产品留在原发行边界，新产品不引入临时兼容开关。

### 1.3 审查修订与阶段界限

- 将 C0 分为可从 Git 验证的工程盘点和外部资产确认。离线开发可按“全新消费仓、只读基线、不迁入线上数据”的假设推进。该假设不能作为现场结论，外部资产未核实前阻断切换、撤除线上依赖和正式发布。
- C1 改动公共签名，必须分配新的自有包版本并重建第一方锁，禁止拿历史哈希替代新包。SDK、CLI、模板按同一发行清单交付。单工具和双工具使用统一任务契约，由已批准的能力锁确定领域数量，任务不能选择更宽松的校验分支。
- 删除历史库存模板前，迁移库存阈值向量、合作方可见性快照及跨工具反例。保留独立订单、库存示例和现有目录行为。逐工具审计入口与配套凭据的切换留到 C3，避免仅修改发送端。
- C1 交付当前依赖和消费边界。C2～C5 所需的旧目录、平台用例与部署输入由对应阶段清理，禁止提前改写历史报告或删除生产接口。真实发布必须满足 C6、C7。

### 1.4 C0 仓内决定与切换阻断项

[处置清单](../tests/architecture/Disposition.csv) 按责任域记录删除、重构、保留、替代目标和拒绝用例。[检查入口](../tests/architecture/Test-Architecture.ps1) 校验清单及 C1 退役文件，检查通过只代表该次检出的仓库。脚本迁移逐文件分类继续使用 [Inventory.csv](../tests/migration/Inventory.csv)。下列决定适用于本轮隔离工作。

| 对象 | 当前决定 | 放行前还需要的独立证据 |
| --- | --- | --- |
| 订单、库存 | 用新 SDK 重编两个独立仓，保留业务快照与订单规则 A/B 验证，生产写入边界不变 | 业务负责人确认在用版本、实际写入依赖及停写窗口 |
| 合作方、合成规则和隔离工具 | 从当前三类模板重建，只验证合成输入，历史报告保持原提交语义 | 外部仓清单、每个使用方升级或退出确认、发布签收 |
| 平台、发布链和桌面 | 保留现行服务，不执行切流、撤销或发布 | 运行镜像、受信源、已分发版本、证书和身份源清单，平台及运维负责人确认 |
| 持久数据 | 本轮只操作测试工作目录，不迁移在用库 | 数据负责人确认保留期限、审计和未决账本、备份恢复与导入对账结果 |

C1 采用 Core `0.5.0` 和 Business 全系列 `1.0.0-preview.3` 本地候选，任务规范统一为 `1.2`。版本与第三方包哈希见[发行清单](../templates/tests/Release.json)。新旧规则格式不混用。单工具、双工具、独立部署仍分别执行各自的领域约束。旧模板命令、预览换 DLL 脚本和审计参数退出当前交付。自有包尚未发布，外部清单和实机验收均未签收。

从仓库根目录运行 `./tests/architecture/Test-Architecture.ps1` 可检查仓内静态基线。按 CI 还原、构建、打包、还原示例并发布测试宿主后，追加 `-Feed artifacts/phase2/feed -PublishedHost artifacts/stock-generic` 复核还原图、候选包依赖和发布图。生成仓运行 `Import-Module ./eng/McpPackages.psm1` 和 `Assert-McpConsumer 项目名`。外部验收方仍须独立核对发布方签发的包摘要。

## 2. MCP NuGet 2.5.0 专项核查

### 2.1 实施前仓库事实（0020a08）

检查 Git 跟踪的全部 31 份 `packages.lock.json`，按目标框架遍历 `dependencies`。11 份含 MCP 依赖，合计 29 条，每个包 ID 只有一个内容哈希。按这 31 个项目路径检查本地已有的 `obj/project.assets.json`，同样得到 29 条 2.5.0 记录。此处没有重新还原或重新打包。统计不包含外部仓、现场镜像或未提交的临时锁。

| NuGet 包 | 声明和使用位置 | 锁内记录 | 实际 resolved |
| --- | --- | ---: | --- |
| `ModelContextProtocol.AspNetCore` | GenericMcp.Host、Business.Hosting、GenericMcp.Tests 等直接引用 | 9 | 2.5.0 |
| `ModelContextProtocol` | 由依赖图传递引入 | 9 | 2.5.0 |
| `ModelContextProtocol.Core` | GenericMcp.Tools、Business.Client 等直接引用 | 11 | 2.5.0 |

覆盖 [宿主](../src/GenericMcp.Host/packages.lock.json)、Tools、Business.Client、Hosting、Sdk、两个示例的 Host 与 Tests、GenericMcp.Tests、DatabaseChecks。[第三方清单](../third-party.csv) 三项均为 2.5.0。根 [Directory.Packages.props](../Directory.Packages.props) 声明 AspNetCore 和 Core 为 `2.5.0`，未启用中心传递固定。直接依赖的锁内 `requested` 为 `[2.5.0, )`，重新解析时允许更高版本。模板 `read`、`dual` 和待移除的 `legacy-inventory` 已将 AspNetCore 声明为 `[2.5.0]`。

[模板验证](../templates/tests/Test-Templates.ps1) 已比较消费方和宿主的包集合、解析版本及哈希。若双方一起漂移，仅比较相等仍可能通过。`GenericMcp.Core`、`GenericMcp.Business.*`、.NET SDK、MCP 协议日期及 npm 客户端均有独立版本，禁止统一改成 2.5.0。

### 2.2 强制执行方式

1. 根项目和独立消费项目将三项 MCP 依赖声明为精确区间 `[2.5.0]`。模板与独立消费仓使用同一个受审版本清单产生各自可独立使用的声明。只需 Core 的库不引入 AspNetCore。完整宿主直接引用三项，其他项目按实际依赖图约束，不给无关项目增加引用。
2. 在主仓和生成仓分别检查直接版本、`VersionOverride`、传递依赖、候选包 `.nuspec`、各 TFM/RID 的锁文件、还原资产和发布 `.deps.json`。有完整 MCP 宿主的应用应包含三项，仅需 Core 的项目按实际子集校验。拒绝缺项、额外未评审的同系列包、非 2.5.0 和同 ID 不同哈希。哈希锚定受审清单，禁止只互相比较。
3. 一次性审核更新锁文件和许可证清单，常规 CI 使用 `--locked-mode`。打包后用空缓存、独立目录、受信包源还原真实消费仓。传递依赖若能被消费方提升，在最终应用增加精确约束并验证冲突时还原失败。不得用忽略降级告警、强刷锁或修改第三方哈希解决冲突。
4. 反例至少包含单项目升级、宿主与模板同步升级、传递包升版、模板生成后覆盖、锁文件被删、同版本包内容改变。即使所有测试通过，任一反例未被拦截也不得发布。

下面的 PowerShell 仅复核已提交锁的解析值，不写文件。它不能替代上述消费端和发布验证。

```powershell
$rows = foreach ($path in (git ls-files '*packages.lock.json')) {
    $lock = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
    foreach ($tfm in $lock.dependencies.Keys) {
        foreach ($id in $lock.dependencies[$tfm].Keys) {
            if ($id -notmatch '^ModelContextProtocol(\.|$)') { continue }
            $entry = $lock.dependencies[$tfm][$id]
            [pscustomobject]@{ Path=$path; Target=$tfm; Id=$id; Version=$entry.resolved; Hash=$entry.contentHash }
        }
    }
}
$rows | Group-Object Id, Version | Select-Object Count, Name
if (!$rows -or @($rows | Where-Object { $_.Version -cne '2.5.0' -or !$_.Hash }).Count) {
    throw 'MCP NuGet version or content hash check failed'
}
```

## 3. 平台、身份和数据层处置清单

表中“删除”表示从活跃源码、构建、发布、示例命令和自动化调用中一并移除。“重构”表示保留职责并替换实现，必须先落实替代契约和正反测试。“保留”要求继续有独立验收，不能仅把文件留在仓库。

### 3.1 构建、宿主和订单扩展

| 位置与现状 | 处置 | 目标及依赖 |
| --- | --- | --- |
| [Directory.Build.targets](../Directory.Build.targets) 默认 `Compatibility`，`Platform` 需显式指定 | 删除双模式 | 以纯平台为唯一构建语义，移除 `McpProfile` 分支、导入和脚本参数。旧属性不能悄悄产生不同制品。提交的构建与发布命令只接受受审参数。 |
| [OrderExtension](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/samples/OrderExtension/OrderExtension.targets) 将代码编进两个宿主 | 拆分后删除整个目录 | 订单读模型和投影转为显式登记的样例输入，业务规则留在 `samples/OrderMcp`。将写适配器、回执、订单专用 SQL 和对账用例拆到独立测试扩展。不得把数据库权限交给 OrderMcp。 |
| 根 [Dockerfile](../Dockerfile)、[委托镜像](../src/GenericMcp.Delegation.Host/Dockerfile)、`.dockerignore` | 重构 | 去除对 OrderExtension 的 COPY 和例外。检查 `deploy/k3s/Runtime.Dockerfile` 的发布目录、缓存及镜像内容。干净上下文中无 samples 也能构建平台。 |
| [BuildProfile.cs](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/src/GenericMcp.Host/BuildProfile.cs)、`Host/Registration.cs`、`Delegation/Registration.cs` | 删除 | 移除静态订单工具表、`Features:AtomicOrderWrites` 映射、旧凭据注册、`Migrate`、`AddLegacyAudit`。如仍需扩展注册，只允许编译期受审清单，不从请求或自由配置加载代码。 |
| `IncludeStockExample`、`McpGeneratedDir`、`tools/GenericMcp.Generator`、`src/GenericMcp.Tools/Generated` | 重构 | 取消示例注入捷径和默认把业务生成物写入公共源码的工作流。保留生成器，显式指定隔离输出和受审输入清单，校验发布标识、列投影、主键、操作和摘要，拒绝额外文件。 |
| [ToolCatalog.cs](../src/GenericMcp.Host/ToolCatalog.cs)、`Program.cs`、`CapabilityEndpoint.cs`、[CatalogGate.cs](../src/GenericMcp.Host/CatalogGate.cs) | 重构 | 移除无目录时的生产注册回退、`ComparisonOnly`、可不注册 Gate 的分支、普通监听器直达业务和旧 `/extended` 暴露方式。固定生产 `/mcp`、受信委托证书及独立内部审计端口。缺少批准目录、环境、证书绑定或活动策略时启动失败或保持未就绪。 |
| `Core/ToolGuard.cs`、`Core/Auditing/AuditSink.cs` | 删除兼容 API | 去掉两个 `RunAsync` 的闲置 `parameters`、`AuditRecord.Parameters`、仅供旧摘要的 `Summarize` 及长度常量。同步改所有手写调用、生成器、测试和包。保留关联 ID、脱敏主体、耗时、结果、确认摘要及持久审计语义。 |

**写入边界。** 当前 [ReleasePolicy](../src/GenericMcp.Delegation.Host/ReleasePolicy.cs) 只接受指定元数据与行读取操作，并拒绝同时启用 `ENABLE_MRTR`。移除旧工具表时不能直接让写入进入读目录。将通用 `IWriteAdapter`、`WriteToolExecutor`、确认、幂等、原子提交、意图/结果审计及回执对账保留在隔离的写扩展验证链。若产品需要写入，新增明确的写操作类型、授权、二次确认、状态机及独立验收后才可曝光。SQL、管理、Storage、Functions 等独立能力按产品用途单独评审，未登记时不向公众开放，不因去兼容而默认启用或无评估删除。

### 3.2 委托、认证和审计

| 现有入口 | 删除或重构 | 必须保留的行为 |
| --- | --- | --- |
| [Compatibility.cs](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/src/GenericMcp.Delegation.Host/Compatibility.cs)、[Settings.cs](../src/GenericMcp.Delegation.Host/Settings.cs)、`Delegation.cs` | 删除 `RULES`、固定读写/回执集合、`DefaultKey` 和旧 `WORKLOAD_KEY`。批准规则显式给出服务、受众、来源、目标、参数和 `<SERVICE>_WORKLOAD_KEY`。对旧配置报错，不能与新配置混用。 | 目标必须属于当前登记的只读操作。保留来源、作用域、字段映射、参数类型及次数限制。不能仅凭名称以 `get_` 开头即允许回执或写工具。 |
| `ReleasePolicy.Load`、`Settings.Enforce/Governed`、`DelegationEndpoint.cs` | 删除无策略、`shadow`、`revision=0` 和空 epoch 的运行路径。当前 `enforce` 与 `Governed` 仍有差别。目标要求已批准策略、正 revision、有效环境和当前 epoch，离线差异分析移到工具端。 | 请求、枚举、签发、兑换、嵌套调用都取同一授权交集。策略、投影、身份、环境或 epoch 不符即拒绝。保留撤权、退役工具拒绝及并发一致性。 |
| `Identity.cs`、`IdentityGuard.cs`、`State.cs`、`Program.cs` | 移除生产可绕过 `IDENTITY_GUARD` 的路径和 `apply` 降级。绑定、撤权及读取状态使用唯一受保护入口。 | 事件陈旧、身份不可验证或数据库不可用时拒绝授权。保留绑定恢复、会话续期、一次性票据和委托预留及释放。 |
| `SignGateway`、`GatewayTokens`、`OAuthDiscovery` | 删除 `signer == null` 时将外部令牌用作内部网关凭据的分支。将内部签发配置与是否公开 OAuth 发现分开，关闭发现也不能回退。 | 保留 M4 发现、OAuth、PAT、门户、明确的签发与接受开关、独立受众、资源绑定、内部证书及令牌轮换。验证关掉发现、门户或 PAT 后其他边界依然成立。 |
| [AuthOptions.cs](../src/GenericMcp.Core/Auth/AuthOptions.cs)、`SupabaseServerAuthProvider.cs`、[SupabaseOptions.cs](../src/GenericMcp.Core/SupabaseOptions.cs) | 计划移除旧 HS256 用户令牌的 `AuthServer` 分支及旧 `role=anon` JWT 应用键格式。新环境先验证 JWKS 和 publishable key 在数据、认证及所需服务上可用。改造部署配置、`ANON_KEY` 消费者及本地替身，无法满足的环境不接入。 | 区分用户令牌验签与项目访问键。保留明确选定的 Supabase JWKS、Keycloak OIDC、必要的 claim 映射与 `scope/scp` 解析。禁止管理员密钥代替用户访问，保持租户隔离和 RLS。 |
| [WorkloadHost](../sdk/GenericMcp.Business.Hosting/WorkloadHost.cs)、[WorkloadAuditSink](../sdk/GenericMcp.Business.Hosting/WorkloadAuditSink.cs)、`WorkloadAuditIngress.cs`、`OrderMcp.Host/Program.cs` | 删除 `legacyKey`、`legacy` 参数和无工具名的 `/internal/order-audit`。删除 `Audit:OrderIngressKey`。收发双方及清单同时换代。 | 发送端 `Audit:Tools:<tool>:Key`，接收端 `Audit:Workloads:<service>:Tools:<tool>:Key`，路径 `/internal/<service>-audit/<tool>`。工具间及工作负载间凭据不可混用。验证证书、调用方、路径、事件和脱敏。 |

**明确保留**　`PREVIOUS_SEAL_KEY` 与 `PAT_PREVIOUS_HMAC_KEY` 只用于有时限的轮换，前序凭据退役后须验证拒绝。会话刷新、幂等防重、旧票失效、JSON 与事件流响应、MCP 协议协商均有当前用途。不能用删除所有含 `previous`、`old` 或 `v1` 的符号来代替判定。

### 3.3 空库安装和状态

现有 [platform/install.sql](migrations/platform/install.sql) 已声明只面向空库，但仍串联 `optional/006`、`011～015`、`017`、`020`、`022～027` 等脚本。[027](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/027_delegation_reservations.sql) 同时保留 `guarded_before_reservations` 和 `legacy_before_reservations` 的调用链。只删名为 upgrade 的文件会破坏新安装。

| 分组 | 处置和验收重点 |
| --- | --- |
| `platform/001_registry.sql`、`009_permissions.sql`、`010_audit.sql`、`install.sql` | 重构成唯一可从空库安装的模块入口。按角色、权限、数据投影、审计、身份、会话、目录、个人授权、门户、预留的依赖顺序执行。预检目标库和所有者，非空或混有旧应用对象时在写入前停止。 |
| 根目录 `000～005`、`009～010`、`018`、`021` 与 `optional/007、008、016、019` | 删除历史安装顺序、旧授权及订单默认种子。当前仍需的读权限、工具审计登记、示例数据、存储和订单测试 SQL 分别迁入平台最终定义或隔离夹具。禁止恢复自由 SQL 执行权。 |
| `optional/006`、`011～015`、`017`、`020`、`022～027` | 逐项提取最终对象与约束，折叠 `apply_v*`、`cleanup_v*`、历史重命名和过渡包装。保留必要的受保护分发、专用 portal 入口、清理、目录发布/拒绝、令牌及预留事务。直接定义最终权限、函数所有者及搜索路径。 |
| [DatabaseChecks](../tests/DatabaseChecks/Program.cs) | 移除 `upgrade`、`before-upgrade.sql`、`after-upgrade.sql` 及 `historical-table.sql`，同步去掉 `tests/k3s/m1.py` 的升级依赖。把 `extension` 改成独立扩展契约。保留 `inventory`、`governed` 与非空库拒绝测试。当前 `governed` 也会装入订单写 SQL，须解除这一隐式依赖。`PlatformCheck.cs` 改为验证实际程序集与注册清单，不再引用待删的 `Compatibility` 集合。按实际角色核查表、函数、索引、约束、授权、RLS 和并发行为，不能只检查安装成功。 |
| `tools/GenericMcp.Release/Ledger.cs`、`GenericMcp.Governance` | SQLite 发布账本与 PostgreSQL 业务库分开。取消 Python 库互读要求和历史格式解释器。保留初始化、序号、前序摘要、审批、单写、崩溃恢复及待处理对账。`migrate` 如承担首次观测建账，先以明确初始化操作接替，再删除旧命令。 |

**存量处理与止损。** 新基线不在旧库上运行。实施前清点业务记录、审计、审批、对象存储、未完成写入及发布。需要保留的数据先只读归档并验证恢复，再在独立新库按批准的字段映射导入，核对行数、主外键、租户、摘要与权限。令牌、会话、审批状态和旧密钥不得直接转为有效新授权。若无存量依赖，记录依据后跳过导入。未完成对账不得切流，归档清理需另行授权。新基线之后的正常模式演进仍需版本管理。

## 4. 业务 SDK、模板、目录与交付链

### 4.1 一个 SDK 发行清单，三个独立模板

| 对象 | 处置 |
| --- | --- |
| [Business.Hosting.csproj](../sdk/GenericMcp.Business.Hosting/GenericMcp.Business.Hosting.csproj) 与 `MultiReadPreview` | 目前同项目按参数打出 `preview.1` 和 `preview.2`。取消按开关变更版本，统一 Hosting 能力和受审版本图。不同自有包可独立编号，每个 ID 在同一交付中只允许一个批准版本和哈希。不得覆盖已发布的同版本。 |
| `Contracts / Client / Hosting / Sdk / Testing / Analyzers / Cli` | 保留职责和 NuGet 分界。合并单读与多读的共用启动、审计和认证逻辑。保留工具级能力、独立领域边界、调用预算、可见性、规则校验与测试契约。移除仅为预览 API 保留的参数和签名。 |
| [模板包项目](../templates/GenericMcp.Business.Templates.csproj) | 删除 `content/legacy-inventory`、`genericmcp-business` 命令、打包项和库存特定替换。保留 `common`、`read` 共享源及 `mcpbiz`、`mcpbiz-dual`、`mcpbiz-isolated`。不为老命令注册别名。全部新建 `.slnx`，独立还原。 |
| `Test-BusinessSdk.ps1`、[Test-Partner.ps1](../tests/f4/Test-Partner.ps1)、`Test-AiMatrix.ps1`、`New-MultiRuleSample.ps1` 及后续 F4 验证 | 用现行模板生成真实消费者。Partner 改用双工具或两份独立部署模板，替换目前基于库存模板复制文件、字符串修改 csproj 和强插 Hosting 版本的做法。重新设计测试路径和已批准基线，不做纯命令替换。 |
| `samples/OrderMcp`、`samples/InventoryMcp`、`Restore-Order.ps1` | 保留两份独立解决方案。测试只接收当前候选包和独立缓存。将脚本中的项目列表、预览号和旧路径改为经审核的消费清单。候选本地哈希仅在临时锁中使用，正式交付用不可变包、正式锁及内容校验。 | `Build-RulePair.ps1`、`Build-ApprovedConsumers.ps1` 保留同一当前契约下的 A/B 变更范围验证，业务特定断言放在夹具内。
| `spec.lock.json`、`capabilities.lock.json`、规则任务和快照 | 保留单工具、双工具及隔离工具真实存在的不同规则约束。统一当前格式定义，按显式工作负载类型校验。禁止自动猜测旧格式、未知版本回落和重生成快照掩盖差异。 |
| [CLI 任务分发](../sdk/GenericMcp.Business.Cli/Program.cs) 与 [Suite.Load](../sdk/GenericMcp.Business.Cli/Suite.cs) | 当前 `1.0` 与 `1.1` 分别承担不同领域边界，后者还写死 SDK 的 `preview.1` 和 Hosting、Verifier 的 `preview.2`。迁入统一任务模式，包版本来自受信发行清单。单工具与多工具都须拒绝修改未授权领域，不能删掉严格分支后按宽松分支执行。 |

单工具旧库存用例中的等值边界、越权读、错误工具、超量调用、源码越界及规则变更须在新模板有对应反例。双工具验证不能跨领域调用或共用凭据。隔离模板要求独立仓、独立进程和独立回退。

### 4.2 解除新业务对冻结订单目录的依赖

当前 [Business.cs](../tools/GenericMcp.Catalog/Business.cs) 只有 `inventory-only` 走独立发现起点，普通与合作方路径仍读取 `catalog/phase2-readonly.json` 和 `catalog/releases/phase2-readonly-v1`。仅删除订单扩展会连带破坏候选生成、发布计划、客户端打包及集群演练。

1. **重构输入。** 从当前数据投影、实际 SDK 工具清单、服务登记、允许操作及隔离策略统一编译。生成器不能预置订单工具或要求存在库存表。保留只含发现工具的空业务平台、仅库存、订单加库存、合作方、一个全新服务五类场景。场景名属于测试，正式入口接收显式登记文件。
2. **拆除固定分支。** 迁出 `FrozenProfile.cs`、`ReadOnlyRelease.cs`、`Overlays.cs`、`Candidate.Frozen`、`Catalog.Baseline` 和 `Capture.cs` 中针对固定服务、路径、摘要、快照的假设。`Registry.cs` 的模式校验和防篡改须保留，改为校验当前批准模式。`catalog/business/*.json` 按正式模式、样例和只读证据分类，原始冻结目录退出编译和交付。
3. **重构输出。** `Manifests.cs` 改读平台资源基座，动态派生路由、NetworkPolicy、身份、权限、逐工具审计、桌面策略及部署文件。将 `check`、`release`、`business`、`baseline` 等仍有用途的能力收敛到当前输入契约，删除专为旧档案存在的命令。审批后不允许自动重写摘要。
4. **保留治理。** `Delivery.cs`、`Governed.cs`、`Observation.cs` 继续校验真实渲染结果与输入一致，包括 B15 隔离约束、Pod 与工作负载绑定、镜像摘要、凭据数量、所有者、修订号、epoch、排空和退役。独立期望由审阅者确认，避免生成器和校验器共用同一个错误结果。
5. **更换基线。** 逐项列出工具、参数、读写标注、数据列、作用域、路由、SQL 和制品差异，记录新增、移除及原因。用新标识、新 revision 和新审批发布。不可用“重新冻结”跳过差异评审。旧授权和旧工具缓存不能继续调用。

### 4.3 部署、桌面与集群

| 当前依赖 | 目标动作 |
| --- | --- |
| [第一阶段部署说明](../deploy/k3s/README.md)、根 `kustomization.yaml`、`workload.yaml`、旧路由、`unified.sql`、`bootstrap.sql` | 移除能恢复历史部署的入口。将仍需要的网络、网关、TLS、存储、角色和数据库准备职责拆入唯一平台基座或可选模块。核对 `route-rbac.yaml` 和网关所有者，禁止旧资源接管 `/mcp`。 |
| `deploy/k3s/phase2`、`phase2-enforce`、`business`、`Set-McpTelemetry.ps1` | 先提取现行证书、代理、网关、审计、清理、遥测及网络隔离定义，再删旧 `rules.json`、硬编码订单 Deployment、双覆盖和老选择器。保留参数化业务工作负载。渲染结果不依赖任何旧目录，不复用原生产资源名做测试。 |
| [Provision.cs](../deploy/k3s/Provision.cs) 与 `deploy/docs/Release.cs` | 保留 .NET 10 单文件应用。Provision 当前会展开 `unified.sql`，须更换安装入口与资源清单，区分基础设施和应用安装。保留显式上下文、标准输入、取消、超时、审批及失败停止。文档站发布独立处理。 |
| `tools/workbuddy`、`Business.cs`、[新桌面项目](../tools/GenericMcp.WorkBuddy/GenericMcp.WorkBuddy.csproj) | 当前业务包仍嵌入四个旧脚本，新项目还复制冻结版 `workbuddy.json` 和 `manifest.json`。[ClientPolicy.Load](../tools/GenericMcp.WorkBuddy/Program.cs) 还固定检查 `phase2-readonly-v1` 和策略哈希。改为按当次获批策略构建、验证并绑定 `releaseId`、RID、程序和策略摘要。清除字符串替换和旧策略路径，删除旧启动器、`relay.mjs`、`discover.mjs`。 |
| `GenericMcp.WorkBuddy/Login.cs`、`Bridge.cs`、两个同名启动器 | 仅分发新自包含桌面包。以标准自动发现为唯一默认登录，删除固定旧登录流程和冗余 `-AutoDiscover` 参数，同步站点检查与说明。保留发现元数据校验、PKCE、回环、刷新、注销、协议版本和受控重试。原生 OAuth 与 PAT 仍为独立接入方式。 |
| `Integration.Runner/ContainerLab.cs`、`p0-pins.json`、`K3s.Runner/LabDeployment.cs`、`LabPlan.cs`、[Stage.cs](../tests/GenericMcp.K3s.Runner/Stage.cs) | 移除固定 M0 归档和旧源文件白名单。M0～M2 目前走历史 SQL，M3/M4 虽读平台入口仍追加订单 SQL。统一空库安装，示例数据由测试按需装配。保留可信输入哈希、隔离目录和不执行提交包的限制。 |
| `LabSimulation`、`LabEvidence`、`Trial`、`Lifecycle`、`Receipts` | 将历史回执样本换为当前格式的合成输入。保留 M0～M4 身份、撤权、门户和 OAuth 场景，保留 F4 注册、升级、回退、撤出和错误顺序反例。模拟、只读复核、真实执行分别标记，历史成功记录不能充当本轮上线许可。 |

**桌面包信任边界。** 由受控打包方把审批后的策略摘要和发布标识绑定到当前应用或独立可信发布记录。启动时验证实际策略、清单和批准值一致。仅让两个同目录 JSON 互相校验会失去原有保护。验收须包含同时替换两份 JSON、混装其他发布的程序与策略、作用域扩大和重试集合扩大。`BridgeTests.cs` 改用本轮合成策略。若发现功能关闭，新桌面入口应清晰报错，不自动改用旧登录。

### 4.4 结束 .NET 迁移双轨

按 [Inventory.csv](../tests/migration/Inventory.csv) 逐条登记替代入口、调用者和验收证据。下表覆盖原迁移分组。最终架构不在运行时调用原工具，也不在 CI 要求用旧脚本生成标准答案。

| 原阶段 | 删除 | 重构或保留 |
| --- | --- | --- |
| P0、P1 | `tools/licenses.py`、`review-history.py` 及双跑比较 | 保留 `tools/scripts/Licenses.cs`、`ReviewHistory.cs`、Git 索引和历史检查、Gitleaks。改用合成仓库和已审许可清单。Git 历史扫描仍是独立能力。 |
| P2 | `deploy/k3s/provision.py`、`deploy/docs/release.py` | 保留 .NET 单文件应用、`deploy/Command.cs` 和模拟外部命令的失败测试。 |
| P3 | 旧 PowerShell 和 Node 桌面发行物、专测旧代理的 `workbuddy.test.mjs` | 将有用断言迁入 `GenericMcp.WorkBuddy.Tests`，保留跨语言原生客户端 `native.mjs`、`oauth.mjs`，不嵌入桌面包。 |
| P4 | `tools/business_release.py`、Catalog 下原 JS 实现、旧测试和两个 npm 清单、`governed-release.mjs` | 保留 .NET Catalog、Governance、Release、SQLite 事务与受控发布。将模式、错误输入、对账和隔离断言转入 .NET 测试。清理 `--compare-node`、`--compare-python` 和历史账本测试。 |
| P5 | 清单中 `tests/governance`、`tests/p0`、`tests/phase2`、`tests/k3s` 的 Python 旧驱动与测试，`phase1/run.mjs`、`gate*.mjs`、`realm.mjs`、`window.mjs` | 保留两套 .NET Runner。对仍需要的容器启动、集群执行、并发、恢复与清理补全真实执行器。仅为旧架构存在的场景直接退休，保留有效行为断言。禁止把离线规划器当成可用执行器。 |
| P6 | 旧版切换说明、回退命令、旧环境依赖和兼容例外 | 更新 `Test-Baseline.ps1`、`Test-Retirement.ps1`、`Test-Tools.ps1`、`Test-Candidates.ps1`、`Test-Offline.ps1`、`Licenses.cs`、第三方许可与 CI。退役清单单独保留待禁路径，不能清空清单制造通过。 |

**继续使用现有技术栈的部分。** Astro 站点及验证、门户脚本、Edge 示例、浏览器测试、MCP 跨语言客户端、协议探针、负载测试仍有独立用途。逐项复核 `Keep` 分组是否调用旧路径。保留 PowerShell 作为薄包装或验收入口。Catalog npm 清单退役后继续检查 `site/package-lock.json`。纯平台与 .NET 运维工具的构建和使用不应要求安装 Python、Node 或 npm，站点与跨语言作业独立声明依赖。

**文档与分发。** 更新中英文 README、CONTRIBUTING、Core 与模板说明、部署指南、统一认证 M0～M4、`docs/access.md`、业务接入、数据库、发布及迁移方案。旧报告标明适用提交，删除当前操作指南的旧入口。归档链接指向不可变提交，历史报告中的相对路径不得因删文件破坏站点。同步 `site/check.mjs` 的参数断言和 `site/src/documents.mjs` 的入口映射。保留 LICENSE、NOTICE、第三方归属和历史授权证据。

## 5. 分阶段实施与验收

阶段完成以可复核证据为准。每个阶段提交变更清单、通过与拒绝用例、制品摘要、剩余引用及责任人。先解除调用依赖，再物理删除。涉及多个模块的删除必须和替代入口、测试在同一次集成中落地，不允许中间状态进入主线发布。

| 阶段 | 前置与责任范围 | 实施内容 | 通过标准 |
| --- | --- | --- | --- |
| C0 基线及决策 | 平台、业务、发布、数据负责人 | 盘点跟踪文件及外部构建、镜像、包源、部署参数、数据库和桌面分发。建立每个待删项到调用方、替代项和反例的映射。确定写入需求、身份源和数据保留范围。 | 每个命中有归类；仓内各业务有重建、退出或阻断决定，外部未知项登记为切换阻断；空库、写入、身份源、客户端和受影响使用方有明确结论。未知依赖不能标成已退役。 |
| C1 包和消费边界 | C0 仓内清单，SDK 与构建 | 完成第 2 节精确锁定和一致性检查。移除 B12 兼容门槛与闲置审计参数。统一 Hosting 打包，迁移三个模板、F4 和两个示例，删除旧模板。 | 受信源空缓存还原成功；三种命令均产出独立 `.slnx`；旧命令在全新模板环境不可用；两个示例及三个模板脱仓测试通过；普通和双工具包图唯一；全部版本漂移反例被阻断。 |
| C2 目录与纯平台编译 | C1，平台与目录 | 先建立平台基座和当前登记输入，替换冻结目录、示例硬编码、生成代码导入和隐式工具集。分离订单读写夹具，更新 Docker 构建。 | 移走所有业务样例后平台仍可独立编译；镜像、发布目录、工具枚举、默认策略均不含订单。仅库存和全新业务可在无订单输入下编译。缺失登记、列或工具冲突必须失败。 |
| C3 数据、身份和审计闭环 | C2，数据库、委托、宿主、SDK 联合交付 | 建立最终空库基线，切换唯一受保护数据库入口。统一目录强制执行、内部签发、逐工具审计和当前身份配置。移除旧配置、双模式、旧 SQL 链和生产构建对 OrderExtension 的引用。 | 全新 PostgreSQL 安装和最小权限测试通过；无旧函数入口及遗留授权；未受保护连接与旧键均被拒绝。签发、兑换、刚撤权、并发、错误 epoch、跨工具审计和异常断连均有通过记录。 |
| C4 候选、部署和客户端 | C3，交付、客户端 | 改造部署清单、Provision、桌面策略和发布账本，清除旧打包脚本及冻结路径。完成站点入口调整。 | 五类当前场景可重复生成；输入相同的确定性内容摘要一致；受控时间或路径明确列举。渲染后错副本、错镜像、错凭据、旧审批被拒。新桌面包脱仓运行，无 Node 和旧策略依赖。 |
| C5 测试与工具退役 | C4，工具和质量 | 将仍需要的断言、容器与集群执行能力转入新工具，更新 Stage 输入、回执、模拟器及客户端。完成源文件与调用者清理，隔离站点和跨语言作业。 | .NET 路径在无 Python、Node、npm 的环境运行；M0～M4、F4 正反模拟及账本恢复通过。所有需真实执行的动作有明确实现、超时、取消和清理测试。旧路径及运行时回调为零。此阶段只证明离线完成。 |
| C6 隔离环境验收 | C5，运维、业务、数据与发布 | 全新隔离部署，核实镜像、认证、数据库、桌面、真实网关、审计、业务注册和撤出。验证首次安装、重启、滚动、恢复与回退，按需完成数据导入预演。 | 使用本轮制品的真实凭据引用、镜像 ID、策略及数据库状态可对账。业务无越权、无残留工作负载，故障能停止并清理。若要求写入，独立写契约与对账通过。真实环境缺失则保持待验收。 |
| C7 新基线发布 | C6，发布负责人 | 冻结受审包、镜像和安装清单，完成消费者重建与切流清单、发布文档、独立归档及退役复核。 | 第 6 节全通过。仅交付当前路径，旧入口不可访问，回退演练和数据核对有记录。禁止将未完成的真实验收标为可正式发布。 |

### 5.1 删除顺序和失败处理

- `genericmcp-business` 的消费者先换模板。`OrderExtension` 的 SQL、生成模型和写入测试先迁出。`phase2-readonly-v1` 必须在 Catalog、WorkBuddy、容器、M0～M4 和 F4 不再读取后删除。C2 先解耦生产路径，C3 移除平台对旧扩展的引用，C4～C5 同步清理最后一处测试或打包依赖。依赖未解除时不能先删目录。
- 数据库状态、委托、业务 SDK 和审计接收端以整组版本验证。切换前新旧环境禁止共用写账本或向同一数据库并发执行升级。历史脚本若仍用于原环境，只能留在其原发行档案。
- 发布前失败直接丢弃候选并保留原环境。首次切换失败时停止新流量和写入，先对账再根据事先批准的恢复方案处置。不得在新库启动旧二进制。若首次发布没有可回退的同代制品，应停止服务并恢复经验证的整套快照或修复前进。
- 后续同代回退只选已批准、满足当前数据和工具契约的制品。策略回退使用新 revision、当前审批和新 epoch，不重放旧令牌、旧批准或旧账本。产品代码不实现回退到历史架构的分支。

### 5.2 当前候选与演练入口

1. 以 [registry.schema.json](../catalog/registry.schema.json) 为准。登记文件包含 `snapshots`、`isolation`、`registration`。快照键为文件名，值为原始文件字节的小写 SHA-256。发现快照必填，业务快照、隔离配置和资源输入必须与本次登记一一对应。表清单内联在 `registration.data.profile` 下，当前仅允许只读操作。示例配置与当前登记输入分开，现有示例的 `business` 命令只用于演练。
2. 登记文件的批准摘要从独立审批记录取得。运行 `dotnet run --project tools/GenericMcp.Catalog -c Release -- compile REGISTRY SHA256 EVIDENCE NEW_DIR`。空平台使用空表、空视图、空资源、空业务契约和正 revision 的空服务列表。生成目录不得事先存在。[投影与登记回归](../tests/architecture/Test-Projection.ps1) 展示了空平台、新服务登记、计划生成及负例。
3. 要生成可审计划，先将 `MCP_CATALOG_IMAGES` 指向镜像锁 JSON，各项值为 `sha256:` 加 64 位小写十六进制摘要，覆盖 generic、delegation、gateway、postgrest、edge、psql 和已选服务。编译、计划、激活使用同一份锁与快照。设置 `MCP_CATALOG_OUTPUT` 为证据目录。计划请求使用 `profile=registered`、`registry`、`registrySha256`、`directory`、`revision`、`previous`、`environment` 与 `visibility`。调用 `plan REQUEST` 复算归档及前序版本。未锁镜像或未绑定 `runtime` 的候选只供检查。常规激活必须绑定已就绪的独立 Supabase、按需选用的 Keycloak 及对应前置检查证据，详见[平台与单业务发布流程](../deploy/k3s/overlays/README.md)。只有 `IsolatedLab` 自建验收底座。工作树有修改、业务与数据审批不独立、计划摘要不匹配时不得激活。
4. 根据候选的 `generic.json` 生成投影。按[投影发布说明](../src/GenericMcp.Tools/Generated/README.md)复核列、主键和操作，再使用独立批准的 `projection.json` 摘要。表投影只编入隔离发布副本。通用数据调用和能力检查均走 8445 的双向 TLS，逐工具审计经 8444。桌面端用 `Publish.ps1 -Bundle <目录> -ManifestSha256 <审批摘要>` 打包并执行 `--check-policy`。
5. 断网数据库回归可用 `dotnet run --project tests/GenericMcp.Integration.Runner -c Release -- database-container <本机镜像名@sha256:摘要>`。要求 Docker 本地已有镜像，仅使用新建临时容器，禁用网络和主机挂载。完整 .NET 进程级回归可设置本地 `MCP_PG_BIN` 运行 [DatabaseChecks](../tests/DatabaseChecks/Program.cs)，也可按 5.3 节在断网临时容器运行。
6. [集群 Runner](../tests/GenericMcp.K3s.Runner/Program.cs) 的 `simulate PROFILE INPUTS ARCHIVE --approved SHA256` 仅做本地渲染与状态机检查。五个场景均从经过批准的镜像启动设计，不再装载本地 DLL 覆盖镜像。真实执行使用独立的 `execute` 子命令，额外要求 `--lab`、`--lab-sha256` 和 `--kubeconfig`。只允许在 C6 隔离目标运行。
7. [集群执行器](../tests/GenericMcp.K3s.Runner/ClusterTarget.cs) 的环境输入绑定 profile、archive、images、planSha256、server、configSha256、dns、clusterDomain、publicJwks 和 resources。资源按 `动作/目标` 分组，每组有计划输入的规范化摘要 input 和 objects 数组，覆盖测试证书、realm、基础服务、保护策略及合成数据。含合成密钥的文件留在仓外。受控客户端镜像需提供 `/lab/check`，从标准输入读取运行命名空间、UID、步骤和前序摘要，返回请求摘要、通过状态与收集结果。此镜像由隔离环境提供，未随仓库交付。缺少探针、返回错误、命名空间 UID 变化或清理未确认均不得签收。集群端完整回执、浏览器和回退行为仍须独立核验。

### 5.3 补充验证与集群审批输入

**C2 发布**　[发布脚本](../tools/GenericMcp.Generator/Publish-Projection.ps1)先输出到临时目录，再调用 `dotnet GenericMcp.Host.dll --verify-projection CATALOG SHA256`。此处 SHA256 是 `generic.json` 原始字节的摘要，区别于脚本接收的 `projection.json` 审批摘要。Host 校验编译标记、发布标识、表集合并构造实际工具目录，检查投影列和工具数量。任何一步失败均不得创建最终交付目录。纯平台没有编译标记，目录中不得包含表。

**C3 本机复跑**　准备 PowerShell 7.4 及以上、本地 Linux 容器引擎和已缓存的两份同架构 Alpine 镜像。使用本次快照和镜像锁，在同一 `MCP_CATALOG_OUTPUT` 下通过 Catalog 的 `business --inventory-only` 生成 `inventory-only/r1` 至 `r3`，通过 `rehearse` 生成唯一的 `rehearsal-*/review.json`。先完成依赖还原，再从仓库根目录运行。以下摘要为本次通过的组合。

```powershell
dotnet restore tests/DatabaseChecks/DatabaseChecks.csproj --locked-mode
$pg = 'postgres:18.0-alpine3.22@sha256:48c8ad3a7284b82be4482a52076d47d879fd6fb084a1cbfccbd551f9331b0e40'
$runtime = 'mcr.microsoft.com/dotnet/aspnet:10.0.16-alpine3.24@sha256:9dd98219c969bce690111b002347724bbcb903c4604ec3bd09b452ed640b816a'
./tests/DatabaseChecks/Test-Container.ps1 -Postgres $pg -Runtime $runtime -Evidence $env:MCP_CATALOG_OUTPUT
```

[脚本](../tests/DatabaseChecks/Test-Container.ps1)只复制运行时、测试发布物、SQL 与选定证据。容器使用 `--pull=never --network none`，不映射端口、不挂载宿主目录、不接入既有数据库，结束后按本次创建的 ID 清理。四组独立数据库覆盖库存、业务扩展、受治理平台及非空库拒绝。断言包括 HTTP 发现工具从 7 个收缩到 3 个、旧调用拒绝、RLS、分页与 CSV 对账、并发撤权与消费、响应丢失后审计留存、激活与回退。

**C4 归档**　渲染后以批准策略为准，逐服务核对工具与凭据集合。每个工具的证明必须指向对应 Secret 和键。缺失、额外、复用、明文或可选引用均不得通过。检查同时覆盖签发端、平台接收端和业务工作负载，避免只验证示例服务。

**C5 预检**　以下为 Runner 子命令，前两条可离线运行。第三条仅列出 C6 授权后使用的入口，本轮未执行。

```text
simulate PROFILE INPUTS ARCHIVE --approved ARCHIVE_SHA
verify-lab PROFILE INPUTS ARCHIVE --approved ARCHIVE_SHA --lab LAB --lab-sha256 LAB_SHA
execute PROFILE INPUTS ARCHIVE --approved ARCHIVE_SHA --lab LAB --lab-sha256 LAB_SHA --kubeconfig FILE
```

1. `PROFILE` 取 `m0`～`m4`。`INPUTS/images.json` 保存完整镜像摘要引用。`ARCHIVE_SHA` 是归档清单的审批摘要。审阅模拟输出的步骤、超时、渲染资源、SQL 与客户端摘要后，将 `planSha256` 写入 LAB。计划摘要排除每次随机生成的命名空间名称。对 LAB 原始字节独立审批得到 `LAB_SHA`。
2. `resources` 必须恰好覆盖 `certificate`、`configuration`、`foundation`、`guard` 与 `fixture` 步骤，以 `action/target` 为键，`input` 取对应步骤的 `sha256`，即使步骤数据为 null 也使用其规范化摘要。`objects` 非空，禁止预设命名空间、重名或覆盖计划资源。公钥集只接受至少 3072 位的 RSA 签名公钥，键标识必须唯一并包含 `lab-1`。若提供 `alg`、`use`，分别须为 `RS256`、`sig`。离线预检不读取 kubeconfig，不验证资源能否启动或探针是否可用。
3. 执行时核对 kubeconfig 摘要、目标 HTTPS 地址、命名空间归属和 UID。探针响应使用 `request` 绑定本次请求并返回 `passed=true`。收集结果同时提供 `prior` 与 `evidence`。每份回执绑定同一命名空间与 UID，涉及运行镜像的回执还要核对镜像摘要。M0 使用 `result`，上游账号恢复后旧会话访问平台必须返回 403。M1、M2 使用 `checks` 和 `result`。M3、M4 使用 `checks`、`regression`、`browser` 和 `rollback`，M4 还要求 `native`。缺项、多项、跨运行拼接或清理失败均拒绝签收。

### 5.4 同一业务的登记与撤出

使用现有 Catalog、投影发布和 WorkBuddy 打包入口。[登记回归](../tests/architecture/Test-Projection.ps1)用合成服务 `orchid` 核对三个连续版本。此处的七个工具由三个发现工具和四个已批准的库存读取工具组成。

| 版本 | 目录及客户端 | 交付核对 |
| --- | --- | --- |
| r1 | 已有库存读取，共 7 项 | 首次安装的 `previous` 为 null，没有业务工作负载 |
| r2 | 增加 `orchid__check_stock`，共 8 项 | 工作负载、逐工具审计引用、`orchid.check` 及对应重试项一起加入 |
| r3 | 撤出该服务，恢复 7 项 | 新清单无该工作负载，桌面端移除该权限和重试项。核对 `retired` 与 `after-drain.sql` 中的服务和工具 |

- `compile` 和示例 `business` 在同一文件系统暂存整组版本，全部写入成功后才交付新目录。已存在的目录不会覆盖。投影发布也在自检与复制完成后才交付目标目录。
- `plan` 将批准的 `registrySha256` 纳入登记计划摘要。变更登记文件后须重新审阅计划。同一登记序列的后续版本必须提交紧邻的前一版本目录和清单摘要。跳过 r2 直接用 r1 作为 r3 前序会被拒绝。
- 归档核验从委托策略重算可选权限，核对身份计划和客户端请求范围。撤出后，即使同步改写客户端文件及清单摘要，也不能通过含过期权限的归档。打包使用同一版本的 `manifest.json` 与 `workbuddy.json`，解压核对文件集合和摘要。Windows 还会隔离 PATH 运行自检，全部通过后才生成最终 ZIP。
- 撤出时先停止新流量并排空在途调用，复核审计对账后再执行当次清理 SQL。仅生成清单不会删除集群中已有资源或注销数据库授权。实际清理、旧会话拒绝及运行状态对账仍需 C6 留证。

## 6. 最终验收与证据

### 6.1 必须覆盖的反例

| 维度 | 输入或操作 | 预期结果 |
| --- | --- | --- |
| 构建和消费 | 传入旧构建参数、旧模板短名、未批准的生成目录、不同版本的 MCP 依赖 | 构建入口或制品检查拒绝；不能生成第二套行为。纯平台产物不含样例类型或配置。 |
| 空平台与新业务 | 空业务目录启动，再登记从未出现的服务、撤出后用缓存工具重试 | 平台只暴露已批准能力。登记无需修改平台源码，撤出后旧凭据和缓存不能调用。 |
| 委托和身份 | 仅配 `RULES`、`shadow`、零 revision、缺摘要、关闭 Guard、旧会话、不同环境的授权 | 启动失败、保持未就绪或请求被拒；工具调用计数为零。关闭公开发现仍要求内部签发。 |
| 审计 | 旧无工具名路径、双配置、同服务错工具、复用工作负载键、缺审计回执 | 无旧路径可用，不可冒记其他工具。记录中无明文参数、令牌和异常原文。 |
| 数据和写入 | 非空目标库、跨租户请求、旧函数权限、重复提交、确认过期、结果回执丢失 | 无覆盖安装、越权或重复 DML。只读目录不可写，隔离写扩展可凭关联编号对账。 |
| 候选和发布 | 合法源文件在渲染后变更副本、镜像或路由，计划生成后发生状态变化，写入途中崩溃 | 在审批或执行前拒绝偏差；未完成状态只允许恢复、对账或人工处理，禁止重复执行。 |
| 客户端 | 全新 Windows 环境、旧策略、错误回调、刷新失败、无权限、旧本地会话 | 当前包独立运行。来源或摘要不符拒绝，登录与刷新不降级，写入和未授权操作不自动重试。 |
| 集群 | 跳过重启、漏做回退、错误命名空间、其他所有者资源、清理中断 | 验收失败且不处置非本次资源。历史回执、离线模拟和真实结果不能混用。 |

### 6.2 CI 与复核流程

[ci.yml](../.github/workflows/ci.yml) 已拆分为主验证、客户端与站点、Windows 工具及仓库扫描四个作业。下面仅列关键命令，完整执行顺序还需包含候选打包、受信源配置、独立还原和各类夹具准备。

```powershell
dotnet restore GenericMcp.slnx --locked-mode
dotnet build GenericMcp.slnx -c Release --no-restore -warnaserror
dotnet test GenericMcp.slnx -c Release --no-build --no-restore
```

- **依赖与消费**　核对 2.5.0、锁文件、发布资产和第三方清单。用本次打出的包测试两个独立示例及三种模板，覆盖单读、多读、独立工具、合作方登记和规则变更。模板测试必须在独立 NuGet 缓存和模板目录执行。
- **无历史依赖**　新检出仅有当前提交也能完成常规构建、目录编译和测试。独立的 Git 历史审查作业可获取完整历史。扫描生产源码、MSBuild 导入、包内容、生成文件、镜像、SQL、部署渲染、CLI 帮助、CI、示例和当前指南。对负例测试及归档单独列明豁免原因。
- **迁移清理**　改造清单后运行 `Test-Baseline.ps1`、`Test-Retirement.ps1 -RequireComplete` 及隔离 PATH 的 `Test-Offline.ps1`。主验证作业已强制执行退役检查。基线检查中 npm 锁文件只保留 `site/package-lock.json`。旧路径计数、活跃调用、未分类源文件均须为零。样例及部署内容还要检查归档内部，不能只查文件名。
- **数据库和平台**　使用临时空库、实际受限角色和新基线，检查最终权限及行为。生产清单与隔离扩展分开验证。运行当前候选、生命周期和异常恢复测试，确保被测试的镜像与批准制品一致。
- **站点与跨语言**　独立作业执行协议互操作、浏览器及站点测试。`npm --prefix site test` 分别在默认路径和 `MCP_DOCS_GATEWAY=1` 下通过。检查站内链接、搜索、命令、模板和包版本一致，旧页面不得引导新用户部署旧组件。
- **证据**　每次验收记录提交、SDK、包与镜像摘要、环境标识、发布标识、revision、epoch、用例结果、失败原因和清理状态。不得上传真实令牌、原始凭据或用户数据。按离线、临时数据库、隔离实机三类分别给出结论。

### 6.3 完成判定

- [ ] 平台唯一构建路径、统一登记、唯一受保护的授权和审计路径已生效。
- [ ] MCP 三个 NuGet 包的所有实际解析和交付版本均为 **2.5.0**，版本漂移会使流水线失败。
- [ ] 无历史预览 API 义务、旧模板命令、订单默认注入、旧账本互读、旧 SQL 安装与历史脚本依赖。
- [ ] 独立业务模板、当前客户端、标准协议、隔离控制、撤权、审计、回退和许可检查均有证据。
- [ ] 所有保留项有当前业务理由。待删除项没有活跃引用，受影响的外部消费者已重建或明确退出。
- [ ] 真实验收、存量处置和切流获得独立确认。尚未完成时只能声明对应阶段通过。

## 7. 与已有方案的关系

以下文档涉及的兼容期、旧模板保留、旧库升级和双实现对照要求仅作为历史设计记录。当前交付按本方案第 5 节执行。其他仍有效的协议、业务隔离、最小权限与验收要求继续保留。既有验证报告只证明原提交下的结果。

- [业务解耦与统一工具登记授权](Generic-MCP-业务解耦与统一工具登记授权技术方案.md)、[独立业务接入与退出](Generic-MCP-独立业务接入与退出.md)、[数据库基线与写入扩展](Generic-MCP-数据库基线与写入扩展.md)
- [业务 MCP 独立模板方案](业务MCP独立模板项目技术方案.md)、[业务 SDK 与 NuGet 契约方案](业务MCP定开框架与NuGet契约化改造技术方案-v1.1.md)
- [统一认证与开发者接入](MCP-统一认证与开发者接入体验改造技术方案.md)、[Python 和 Node.js 向 .NET 10 迁移](Python和Node.js技术栈统一迁移到.NET10技术方案.md)
