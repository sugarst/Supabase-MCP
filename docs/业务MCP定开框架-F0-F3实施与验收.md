# 业务 MCP 定开框架 F0～F3 实施与验收

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

> 本文记录 C1 之前的方案与验证。新项目请按[当前模板说明](../templates/README.md)使用 preview.3 和任务规范 1.2。旧模板与历史预览兼容脚本已退出，旧版本结果仅供追溯。

对应[技术方案 v1.1](业务MCP定开框架与NuGet契约化改造技术方案-v1.1.md)。基线为 main 的 `48fdc81eec51cd62ee6c36ab614efef7ba8cb4c7`。以下结果区分自动化检查、隔离环境联调和正式准入。

跨 AI、空仓接入退出及多工具权限隔离的后续结论见 [F4 实施与验收](业务MCP定开框架-F4实施与验收.md)。下表保留 F0～F3 截止时的判定。

**当前结论**　B15 在本轮批准的双向隔离故障场景下通过。原业务和平台镜像按 read-v1 默认配置部署，80 次对照调用均成功。旧默认并发 16 和上轮临时限流 2 的试验结果仅用于问题追溯。现行预算、故障方向、发布及回退证据见文末“B15 整改复验 · 默认配置”。本次调整平台部署模板、受保护的发布检查、业务分析器与定开规范，未修改 src、业务样例或数据库迁移。生产放行仍需目标环境容量复核和独立审批。

| 门槛 | 最新判定与适用范围 |
|---|---|
| F0、B02～B04、B21 | 冻结样例、权限和真实目录代次已核对。库存缺权、桌面、门户和离线委托均有实测 |
| F1、F2、B01、B05～B06、B12 | 独立消费、路径拒绝、首版预览包 API、旧二进制、重编及实连通过。未向正式 NuGet 源签发。跨 AI 团队签收和 B13～B14 仍属 F4 |
| B07～B08、B19～B20 | 结合原有反例、原生 OAuth、PAT、门户、无源码脚本、真实撤权、取消和审计入库异常验证。接收端完全离线时仅靠订单默认日志恢复仍无证据 |
| F3、B09～B11、B16～B18 | r2、epoch 2 下 A → B → A，公共服务和库存未滚动，原授权继续可用。真实 r4、epoch 3 保留 A，旧令牌被拒。撤权升至 epoch 4 后旧发布计划被拒 |
| B15 | 新默认配置通过双向故障验收。每服务每 Pod 并发 1，受治理配置的单个 Generic 池 6，按滚动峰值预留 2。生产需复核数据库总容量与副本拓扑 |
| B22 | 全栈 11 类镜像、提交、包锁、应用文件与台账在实验内一致。生产构建、包源事件与审批系统尚未接入，不能签发生产零变更证明 |

上轮空间 `mcp-verify-m4-cd3a6c9e`（UID `de45d01c-2e5e-4720-b061-6b7b112850be`）已按 UID 回收并复查不存在。内部 Harbor 保留上轮授权新增的四份专用镜像。未覆盖历史标签、变更公开入口或合并 main。本轮复用这组制品。

## 实施记录

| 阶段 | 交付和验证 | 结论 |
|---|---|---|
| F0 · `33ef280` | 在原始代码上两次采集实际 SDK 输出，冻结 [7 份快照和 5 份契约](../catalog/business/baseline.v1.json)。核对 WorkBuddy 依赖，补入自动发现及 OAuth 脚本。迁移前 .NET 测试 439 项 | 快照可重复。平台及认证联调证据后续补采，缺项见下表 |
| F1 · `3b5d7d2` | 抽出 Contracts、Client、Hosting。订单和库存项目独立管理包源、版本和锁文件。仓外目录分别通过 30、6 项测试，契约摘要一致 | 候选包隔离构建通过。未向正式源发布 |
| F2 · `cd91831`，后续加固于 `f04689a` | 增加 Sdk、Testing、Analyzers、Templates 和 Cli。宿主统一执行，Domain 只保留纯规则。第三个业务仓从模板创建，另建可变策略 v2 试点 | 主解决方案 403 项，独立订单 30 项、库存 7 项。统一检查器 3 个正例通过，9 个拒绝，1 个因能力不足阻断。未进行三个真实 AI 客户端的独立签收 |
| F3 · `f04689a` | 独立业务台账、单容器变更、故障对账、平台清单合成、k3s 订单切换和授权对照 | 隔离滚动与离线平台合成通过，追加真实平台发布见后文。生产入口保持关闭 |

从 `f04689a` 导出干净源码，以 .NET SDK 10.0.405 锁定还原、显式构建、打包，再验证独立消费者、模板和 A/B。8 个 phase2 工具无差异，F0 全部冻结摘要相同。另通过目录测试 69 项、k3s 脚本测试 40 项、治理测试 14 项，以及两种站点路径各 39 个页面和 3157 个内部链接。上述为本地执行记录，未触发远程 CI。

平台集成 CI 会构建平台和预览包。独立业务仓只消费固化后的包。R 任务不得执行平台 CI、打包 Core、变更共享配置、迁移数据库或调用 `publish_catalog`。可用 `git diff 48fdc81 HEAD -- src deploy docs/migrations` 核实本轮这些路径的差异为空。SDK、样例、验证工具、交付脚本及 CI 属于本次框架改造的改动范围。

## 开发入口与依赖

- **平台维护者**负责 `sdk/GenericMcp.Business.*`、模板、规范、分析器、受保护校验工具和目录登记。当前预览版本为 `1.0.0-preview.1`，依赖 Core 0.4.0。SDK 对外提供 Hosting 和 Client。旧订单审计配置键留在订单宿主适配处。
- **业务负责人**登记工具、能力、数据范围、冻结样例及可变策略，审查初始包锁。Host 将 MCP 参数映射到业务请求，SDK 绑定当前身份、资源 ID、一次读取和审计。纯 Domain 不引用平台项目。工作负载密钥、用户凭据和原始 Claims 不进入业务接口。
- **AI 执行方**仅修改外部任务允许的 Domain 文件，按需新增指定测试。遇到额外读取或新权限返回 BLOCKED，缺少执行环境只提交 PATCH_ONLY。现有 `check_stock` 在库存 2、需求 2 时必须返回 sufficient。
- **独立 CI**使用业务仓外的受保护任务、检查器、包源和洁净执行环境。Runner 不得挂载生产凭据。规则分析器与程序集检查不能替代进程隔离。审批人、摘要真实性、注册表权限及部署权限由外部受保护系统负责。

### 平台候选复验

在仓库根目录，使用 .NET 10、Node 24、PowerShell 7、Python 3 和 kubectl。完整顺序见 [CI](../.github/workflows/ci.yml)。

```powershell
dotnet restore GenericMcp.slnx --locked-mode
dotnet build GenericMcp.slnx -c Release --no-restore -warnaserror
dotnet test GenericMcp.slnx -c Release --no-build --no-restore
dotnet pack src/GenericMcp.Core -c Release --no-build --no-restore -o artifacts/phase2/feed
foreach ($p in 'Contracts','Client','Hosting','Sdk','Testing','Analyzers','Cli','Templates') {
    dotnet pack "sdk/GenericMcp.Business.$p" -c Release --no-build --no-restore -o artifacts/phase2/feed
}
npm --prefix tools/GenericMcp.Catalog ci --ignore-scripts --no-fund --no-audit
./tests/phase2/Restore-Order.ps1
./tests/phase2/Restore-Order.ps1 -Solution InventoryMcp
./tests/phase2/Test-Standalone.ps1
./tests/phase2/Test-BusinessSdk.ps1
node tools/GenericMcp.Catalog/capture.mjs
python -m unittest discover -s tests/governance
```

本地候选可能以相同预览版本重复构建。Restore-Order 只在 `obj/phase2.lock.json` 更新白名单内第一方候选的哈希并隔离缓存，第三方锁保持不变。Test-Standalone 将候选包和消费源码复制到仓外，不继承父级构建配置，按这份临时锁还原。正式交付必须改用唯一、不可覆盖且已审核的制品，并直接用提交的锁文件执行 `--locked-mode`。禁止将候选刷新脚本交给业务流水线。

### 新业务仓与 AI 任务

包源须能解析已审核的第一方包，第三方依赖按模板 NuGet.Config 映射。以下示例为首次建仓，模板附带的库存模型仅供试点。正式新业务需先走工具、权限及数据契约审批。

```powershell
$env:MCP_BUSINESS_FEED = (Resolve-Path artifacts/phase2/feed).Path
$feed = $env:MCP_BUSINESS_FEED
dotnet new install "$feed/GenericMcp.Business.Templates.1.0.0-preview.1.nupkg"
dotnet tool install GenericMcp.Business.Cli --version 1.0.0-preview.1 --tool-path "$HOME/mcp-tools" --source $feed
dotnet new genericmcp-business -n Warehouse --service warehouse -o "$HOME/Warehouse"
Set-Location "$HOME/Warehouse"
dotnet restore
dotnet test -c Release --no-restore
```

审核后提交初始仓库及包锁。按模板中的 `SPEC.md`、[任务 Schema](https://github.com/sugarst/Supabase-MCP/blob/0020a08621229d6687fc116809a7e40421748a86/templates/content/legacy-inventory/task.schema.json) 和 [报告 Schema](https://github.com/sugarst/Supabase-MCP/blob/0020a08621229d6687fc116809a7e40421748a86/templates/content/legacy-inventory/result.schema.json) 派发任务。模板中必须能读到 `spec.lock.json` 和 `capabilities.lock.json`。用已批准业务基线的完整 Git 提交和原始 SDK 输出字节的 SHA-256 填写外部任务文件。这里的原始字节摘要与 F0 规范化快照摘要分别计算。

在干净的独立业务仓根执行 `& "$HOME/mcp-tools/mcpbiz" verify --task $approvedTask --format json`。退出码 0 表示通过，2 表示违反边界或测试失败，3 表示能力或任务不支持，4 表示未取得完整证据。后三者均禁止发版。检查器从 Git 提交导出源码，先排除新增测试运行冻结验收，再单独运行补充测试。外部系统应固定验证器和任务版本，禁止用业务仓自报的结果放行。

预览版任务范围仅为 R、单工具、单 UUID 读取。支持的输入以实际 Schema 为准。方案第 5 节的行为描述、向量和批准记录由受保护的任务系统映射到已审核夹具，尚不直接解析整份示例 JSON。可运行样例见 [Test-BusinessSdk](../tests/phase2/Test-BusinessSdk.ps1)。独立 Reserve v2 试点按 5 → 10 演练，两个版本各校验 128 组组合，另测不可见、零数量、错行和固定读取参数。v1 直接增加 10 件保留量被拒。

## 业务实现发布

本轮新增 [B15 预算规范与现场输入](Generic-MCP-独立业务接入与退出.md)。除 status 外，CLI 各操作必须提供可信的 `objects` 资源快照。platform 及其 begin 还须传入 `candidateObjects`。旧 M0 覆盖式实验没有隔离预算，现已在部署变更前拒绝。旧步骤仅供追溯，当前用 governed.py 复验。

[台账控制器](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/business_release.py) 按环境使用受保护的 SQLite 文件。单机写锁串行化全部服务及平台计划。不能将临时 CI 工作目录、多份副本或独立数据库当成同一个台账。调用方式为 `python tools/business_release.py 受保护的台账路径`，通过标准输入传入单个 JSON 对象。不要把台账、集群配置或审批凭据提交到业务仓。

| action | 关键输入及动作 |
|---|---|
| migrate | 首次从已验证的归档与实际环境提取 observed，提供 approval。以序号 1 登记，不改历史归档 |
| propose | 提供 observed 和 candidate，含 service、image、commit、version、evidence。image 必须带 sha256，evidence 为受信测试证据摘要。回退增加 rollback 字段指向兼容的历史序号 |
| begin | 传入原 plan、独立审批系统给出的 approvedId 和 approval、重新采集的 observed，R 另传当前 deployment。持锁重算计划并记入待执行。仅输出针对 UID、resourceVersion、容器名和旧镜像做条件检查的单镜像补丁 |
| reconcile | 重新获取 observed，按 id 对账。旧状态返回 not-applied，保持冻结。新状态须有探针回执摘要 receipt 才生效。冲突时停止写入并人工核实，绝不恢复旧权限 |
| status | 返回待执行计划或生效记录。中断后先查询。不得删库、重置序号或自动重放 |
| platform | 传入 observed 与包含 candidate、evidence 的候选对象。必须推进目录版本，受治理环境需推进 epoch。保留兼容业务镜像，已退出服务不得复活。能力、SDK 或契约不兼容须重新评审 |

[清单合成工具](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/GenericMcp.Catalog/implementation.mjs) 输入包含 directory、manifest、environment、epoch 和按服务给出的 sdk 锁摘要。先用可信 manifest 校验整个归档并渲染，输出 state、objects 和 renderedSha256。第二参数可传经审批的生效状态文件，重新核对全量目标、契约和非镜像字段。平台发布须使用复核后的 objects，不能跳过台账直接应用旧 kustomization。R 不产生目录激活 SQL。平台审批及 SQL 继续走现有流程。

归档渲染值不能代替现场观测。平台适配器须统一处理 API Server 默认字段，独立采集实际授权代次、身份与配置、镜像及运行内容、Pod 重建、构建和包发布事件。将现场证据和业务提交绑定到审批，先验证再执行，之后以同样方式复核。CLI 不内置集群写权限或审批签名服务。生产部署控制器尚未接管既有发布入口。

执行 `python tests/phase2/rehearse_implementations.py <本次 rehearsal 目录下的 review.json>` 可串联四个实际渲染的离线归档和业务台账。演练在 r1 切换 A、B 并回退 A，随后 r2 加入库存，r3 退出库存，r4 经新登记再次加入。序号依次到达 4、5、6、7。每轮校验订单保持 A、归档原文不变。镜像和 epoch 使用离线夹具。

## 首轮隔离环境实测

M4 仅使用 UID 校验的临时命名空间，沿用已批准的 M0 归档。空库、升级、既有治理库、双副本、36 行订单、浏览器、OAuth 自动发现与回退、PAT 轮换及撤权通过。另有本机 PostgreSQL 17.12 数据库检查。测试完成后已删除本轮空间并确认不存在。两份专用新标签留在内部测试仓库。未改公开入口。

1. [Build-RulePair](../tests/phase2/Build-RulePair.ps1) 只构建订单消费者。A 来自 `cd91831`，B 在隔离副本中对调等值判断左右操作数。两次均通过 30 项测试。只有 OrderMcp.Domain.dll 的应用程序集字节变化，快照相同。B 是确定性试验变体，没有单独的业务 Git 提交。
2. 通过原 M4 report 后，由外部受信构建方提供这两个不可变镜像的 `refs.json`，键为 a、b。在同一实验目录执行 `python tests/k3s/business_rollout.py <空间名> <构建目录> <来源完整提交>`。初次切换到 SDK 版本和恢复归档 RollingUpdate 策略均发生在 R 基线前。M4 默认 Recreate 的在途测试失败，另一次回退后预览出现 503，均未计为通过。中断后核实 A 的实际调用和审计，再重新验收。
3. 新基线下 A → B → A 为序号 1、2、3。期间平台归档、活动授权摘要、非目标 Deployment、Pod UID、镜像、重启次数、ConfigMap、网络策略和 Service 的观测摘要相同。三个稳定时点和两次切换中都调用了订单及 Generic。同一 PAT 和 OAuth 会话持续可用，直接读取、导出均拒绝。8 次订单调用各有同 trace、3 个不同 callId 的成功审计，撤权后返回 401。
4. 在 R 验收结束后，单独运行 `python tests/k3s/business_policy.py <空间名>` 切换实际 enforce 元数据策略。首次直接重新授权返回 403。按现有流程先撤销旧授权再授权，复验旧 PAT 为 403、旧预览签发为 409，新授权调用成功。此项会滚动临时 Delegation，独立于 R 零差异窗口。
5. 执行原 M4 destroy 清理测试空间。联调需要 M4 所需的专用环境和镜像授权。禁止对生产环境或非本次创建的空间运行这些脚本。

| 证据 | SHA-256 |
|---|---|
| M0 归档 manifest | `091a3707ade6f1c421b12af458d2fccdeeb9229370162788eac0e239b59f5c2f` |
| R 期间 ActiveDigest | `f15a9ccf6241abe72b4481f5899749bfd7091a74191c7d7a692d0fb8e78bdba6` |
| A 镜像 | `a15711d25175c2be432c270ca083b3a3972348c63b8e66a552e67bb4265a0e91` |
| B 镜像 | `6573d25f507dfdae430112deddf2e3950e3feb0e22915715179bdd7c9de47c49` |
| 非目标观测及目标 UID | `21f9422e003fb75681fec4a68ec96eb8c86c0328776acce68b0e5edb0c3a4378` |
| Delegation 临时发布内容 | `a01093d4f1fd50ae5a1ba0c7cc238e7492b6ea615dcc6197c1bc9c5c8c06a98b` |

## 首轮准入缺口（历史记录）

| 编号 | 本轮证据与尚需完成的工作 |
|---|---|
| B01～B06 | 独立还原、固定工具、v2 试点和路径反例通过。发布正式包前还需固化正式包源、版本与锁 |
| B07～B08 | 本地拒绝与审计测试、k3s 授权、撤权及三条审计对照。尚未逐项完成隔离环境故障注入和审计不可达后的对账 |
| B09～B11、B16～B18 | 隔离订单切换、旧授权失效、并发冲突、对账和后续清单离线合成通过。M4 的 revision 1 是归档号，未启用活动目录代次，epoch 为 null。仍需受治理环境真实平台发布及非目标业务服务的同环境对照 |
| B12 | 首版对照为冻结快照、原客户端和旧服务。未完成正式 API 兼容基线、旧二进制和多版本组合矩阵 |
| B13～B14 | 按 v1.1 留在 F4。未声称三类 AI 已各自完成三份任务 |
| B15 | 未提供已批准的性能预算。还须做过载、超时、隔离和持续流量验收，不能从 8 次调用推断性能不受影响 |
| B19～B21 | M4 浏览器及协议、WorkBuddy 交付和库存权限已有分项测试。仍需库存桌面、门户和离线授权全链路及无源码双模式完整签收 |
| B22 | 订单两版由真实不可变镜像启动。平台 Delegation 仍使用 M4 临时覆盖。正式验收还需要全栈不可变制品、独立业务提交、构建及包发布事件证明 |

上述缺项未闭环前，仅允许候选验证和隔离实验。任何业务规则改变既有授权、工具语义或底座文件时，停止 R 路径并按变更类型重新评审。

## 上轮追加验收 · 受治理环境

本节以 `172cc4d` 为复验起点。前文保留首轮历史事实，本节为 B15 整改前记录。范围仅限专用测试空间。

### B01、B22 · 独立提交和制品来源

[固锁构建脚本](../tests/phase2/Build-ApprovedConsumers.ps1) 从先前干净构建中单独取出已核对的预览包和锁文件，建立两个独立 Git 仓。每次均用锁定还原和隔离缓存，构建前后核对全部 nupkg 哈希，未调用平台打包任务。订单 A、B 各 30 项测试，库存 7 项测试。两个订单提交只差 Domain 规则文件，发布目录唯一变化是 OrderMcp.Domain.dll，真实工具样例字节一致。订单 B 使用等价规则，不改变既有 v1 语义。正式包源签发仍未执行。

| 制品 | Git 提交 | Harbor 回读 SHA-256 |
|---|---|---|
| 订单 A | `c614203f900adf12f0e0c588d787a3a8fb305a28` | `c07cdb07c580f3bc208e27b1ebb243898e621ee70776a0a32a9c421529045555` |
| 订单 B | `8e90b48dfa4caaccc9af199f04b4ce810961065b` | `3706abc5a38dcee1f4e08acfd0effbc5b076156bc64824e232ec5daa7c41de93` |
| 库存 | `8319629a7f4ef137f0961aa9ac199cf76117d849` | `11502eb1b9ef3a5fb4e4ce90e9d7e0bc20cd9b024d5fa20f373c286635229eba` |
| Generic 双读取投影 | `172cc4d` | `a175da89eae9b38ac8dde477789541864d23baf3be1d3f5e2ffc154e40b6590e` |
| Delegation 既有不可变制品 | `48fdc81` | `e1b6d19e99f1f7458ceb09b545f2af413c01bbf5472c029419a956fd2c2ccf4e` |

双投影 Generic 在平台准备阶段单独构建，使用 Platform 配置和已登记的订单、库存只读生成文件。未修改平台源码。四个新增标签均使用独立名称，回读 manifest 及配置后核对摘要和提交。运行中镜像与挂载已在后续步骤单独验证。

### F0、B09 · 真实授权代次基线

重新使用新业务提交的实际 SDK 输出复验 F0 七份快照及五份契约，通过。全新隔离 PostgreSQL 安装平台、只读订单和库存表，确认 catalog_heads 为空。由 [归档编译器](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/k3s/governed-release.mjs) 生成带真实镜像锁的目录，实验审批引用彼此独立且仅适用本轮空间。使用数据库角色 mcp_catalog_publisher 调用原有 publish_catalog，并回读 catalog_heads 与未退役 catalog_releases，逐项校验计划、归档、投影及活动策略摘要。

| 平台 revision | 实测 epoch | manifest SHA-256 | ActiveDigest |
|---|---|---|---|
| 1 | 1 | `d14fd3504f1fa09d798a78280345aad77437dfe7f3db2ddb4616ee6ce9c3a658` | `b873866577e4346f923ef32c768ef620da6e927d0d6dc1b44597254e416081a4` |
| 2 | 2 | `db288b0fd496ef2ef358d8a05e42a50b97c224dda3ba3850f40eb0bf779cc6c8` | `279a4b6d4c12f5281ed3fe57c6676a6ad04a9d7590cc51ace96d08a63055baa0` |

r1 用于建立受治理前序记录，双服务从 r2 部署。两版 Generic 投影均为 `fefd0d1e3afd0bc0f587ed632d1a0650324976c435c10a5d20545ee738dd6d85`。

### B22、B21 · 全栈运行制品及桌面与离线授权

已在实际 r2 上核对 11 类镜像的 Pod imageID，含两个 Delegation 副本和独立库存业务。无 initContainer。Generic、Delegation、订单和库存均采用镜像入口，只有只读目录、身份和 TLS 挂载，无临时应用文件。辅助身份、路由和测试客户端沿用实验夹具。原隔离空间总内存上限 5800 MiB 无法容纳滚动期间的额外订单 Pod，基线前调整为 6100 MiB，未修改容器资源限制。运行基线摘要为 `8bba1a73cecf2bae9e05cceea781a3e8cac32772888496f24b1438b31374b5f1`。

同一合成用户只具备 inventory.check 而缺少 inventory.read 时列表不含库存核对，调用返回 403。补齐读取权限后桌面及离线 PAT 均完成订单与库存核对，4 次调用逐条核实三方审计。PAT 仅选择两项核对，四项直接读取和导出均为 403，撤销后为 401。门户路径另列。

### B20 · 无源码交付验证

[交付测试](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/GenericMcp.Catalog/delivery.test.mjs) 在系统临时目录仅写入双服务交付包，重新校验 manifest，在独立 Node 进程中读取 13 项工具，分别以默认及发现模式启动并关闭随机回环端口的 relay，执行解包后的 discover.mjs 并验证返回的 resource。元数据由合成端点提供。逐项移除 discover.mjs、oauth.mjs、relay.mjs、Start-WorkBuddy.ps1 或 workbuddy.json 均被归档校验拒绝。该项覆盖脚本分发和启动，不代表第三方桌面应用的交互登录签收。

### B08～B11、B16～B17 · r2 业务独立发布与回退

[受治理验收脚本](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/k3s/governed.py) 使用订单以外的全部 Pod UID、镜像、重启次数、就绪状态、Deployment 模板及代次、配置、Service、网络策略、配额与数据库活动记录构建保护摘要。目标订单也核对 UID 及除应用镜像外的完整 spec。每次更新先以独立计划和运行态做条件检查，实际只提交包含四个 test 和一个 replace 的 JSON 补丁。

首次 B 发布后，一次拒绝路径未通过预期断言。原记录只有 direct 错误，不能据此推断具体状态码或根因。未将首次尝试计入通过。保留待对账台账，通过新调用和三方审计核实序号 2，序号 3 回退 A。增加状态码诊断，保持所有拒绝断言及原有配额，复验跨越两个 62 秒窗口，不重试失败请求。

| 完整复验 | 实现序号 | 实测窗口长度 | 窗口内 Generic、库存、订单一组调用 |
|---|---|---|---|
| A → B | 4 | 5681 ms | 616 ms |
| B → A | 5 | 6401 ms | 728 ms |

窗口值来自控制端和客户端的时间戳，单组采样不构成持续负载承诺。两个窗口内各有一次完整调用组。三个稳定时点使用原 OAuth 会话和同一枚未重新签发的 PAT 做前后对照。共 8 次订单核对、8 次库存核对和 8 次 Generic 计数，16 次核对均匹配同 trace 下三条成功记录及独立 callId。四项未选择权限每次均拒绝，撤销后返回 401。两轮运行态保护摘要均与 r2 基线完全一致，revision=2、epoch=2、manifest、策略及投影不变，未触发公共服务或库存重建。

### B11、B18 · 回退后真实平台发布

在 r2 运行 A 的状态下，用双业务注册序列的下一份兼容目录 r4 做真实平台发布，跳过会撤出库存的 r3。候选归档故意绑定历史订单镜像 `3fcab37a…`。台账合成后验证仅有已批准的策略内容、引用和摘要变化，再在临时库执行 publish_catalog。只更新策略 ConfigMap 和两项策略读取服务 Generic、Delegation。订单 A、库存、路由及业务 Pod UID 保持不变。r4 现场对账只排除这两项获准滚动服务的易变 Pod 标识和新策略 ConfigMap 的系统分配标识，仍校验模板、目标镜像、代次及其余业务运行态。

- 实测 revision 从 2 升至 4，epoch 从 2 升至 3。Generic 投影未变。
- r4 归档摘要为 `6c721b78b02d1cf4d26d46085fb195e1ea35419503bb75245913531e8ca425fe`，ActiveDigest 为 `096744935de6cd07088b4e6b98c356554120bd1f9145b253416827980c3703ec`。
- r4 台账计划为 `7df14155b1f7e17843e1e52b4848db5ca71781745bc78bdc069aa05ae2df927d`。r2 已签发的 PAT 在 r4 返回 403，基于旧预览的签发被 409 拒绝。显式退役旧授权并重新同意后，订单与库存均成功且三条审计匹配。最后撤销新授权返回 401。未回填旧 PAT 摘要。
- 首次预检发现 ConfigMap 观测数组索引错误，在数据库切换前停止。修复后重新生成与复核计划，完成上述发布。

### B12 · 首版预览包兼容性

[兼容性脚本](https://github.com/sugarst/Supabase-MCP/blob/0020a08621229d6687fc116809a7e40421748a86/tests/phase2/Test-PreviewCompatibility.ps1) 在独立目录从 `3b5d7d2` 重建首批 Contracts、Client、Hosting。用 .NET SDK 的 RunPackageValidation 对实际候选 nupkg 和各自基线逐一检查，确认三份 ApiCompat 执行回执。初次仅调用目标但未提供输入，已弃用该轮结果。

| F1 代码 | 订单 | 库存 | F0 冻结输出 |
| --- | --- | --- | --- |
| 原包原程序 | 30/30 | 6/6 | 一致 |
| 保持 Host 二进制 SHA256 不变，替换三个 SDK DLL | 30/30 | 6/6 | 一致 |
| 用候选包全量重编旧源 | 30/30 | 6/6 | 一致 |

两个快照均属 preview.1，按哈希隔离缓存。此项证明首版消费者兼容，尚无正式签发的历史版本供跨正式版本验证。

### B21 · r4 门户与离线委托

实测浏览器跨两个 Delegation 副本登录。首次用工具数推算复选框数，遇到三个元数据工具各对应两张表。修正测试为逐个核对完整的 15 对工具和资源，再运行全流程。只选订单与库存核对，门户诊断可见 2 个工具。真实 PAT 核对库存 sufficient，库存直读和导出均为 403。轮换、上游过期 90 秒后调用、续期、单独撤销、退出、重新登录和全撤销通过，检查六类管理事件及令牌、会话清理。结合 r2 桌面缺 inventory.read 时隐藏并拒绝、具备权限后可用以及离线授权对照，覆盖本次隔离身份配置。

### B07、B12、B19 · 既有原生客户端实连 r4

原 M4 原生 OAuth 脚本未改动。在不可变双副本上复验网关信任关系、取消登录、PKCE、隔离行读取与四组订单三方审计。匿名 401，预登记客户端管理入口 403，缺权时 7 个工具、订单核对 403 且提示 generic.read order.check，获权后 8 个。真实过期 401，续期重连 200，结束会话 403，退出登录 401。库存不因新增服务而自动授予该客户端。

### B08 · r4 审计故障与对账

只针对合成库订单结果写入安装短期故障触发器，清理后再测。首轮尝试核对订单本地成功日志，发现默认 Warning 不保留 Information，未计为通过。复验以客户端 trace、Generic 接收异常中本轮唯一标识和数据库拒绝写入的 trace/call 三方交叉验证。

- trace `940fcb9745435d74913bd56891ff4a7b` 对应唯一拒绝调用 `bf75be1b-ae0f-44fd-9a08-3a20e11d78a4`，接收端异常标识 `lab-gap-cb87c3e501d4`。库中仅有能力和读取两条成功记录，未出现隐式重试或伪造的第三条。
- 按现行 ToolGuard 只读约定，已经成功的读取保留真实结果。故障期库存三条记录完整，撤掉触发器后原令牌订单和库存各恢复三条。对账仅标记缺口，没有补造生产审计。本实验依赖接收端和库侧观测，未验证接收端完全断网时仅凭本地日志恢复。

### B15 · 整改前的默认配置未通过

受控订单表阻塞期间，订单 4 并发全部取消，库存核对也有 1 次取消，用时 6021 ms。Generic 的 get_stock_items 同期取消 1 次。默认订单最大并发 16，Generic 的 PostgREST 池只有 4 个连接。当前配置无法保证故障隔离。保留失败结果，禁止据此签收默认配置。

### B22 · 运行态和归档独立复核

r4 回读两个 Delegation 副本和全部 11 类运行镜像，原生客户端和门户的 imageID 集合一致。事件时间均为 UTC，订单 Pod `99590fd9-a9b8-46eb-9dcf-19f901808bcb` 于 16:48:11 启动，16:50:31～32 平台发布仅替换 Generic 和 Delegation，17:04:24 才因独立限流试验结束该订单 Pod。库存 UID 计入平台保护摘要。本轮订单 UID 由 k3s 事件交叉确认，后续脚本另在平台激活两侧直接比对两项业务 Pod UID、重启数及 imageID。

重新在空目录核对 A/B 两份提交和镜像摘要非同一值、业务应用文件列表相同且只有 Domain 程序集变化，再生成 r1、r2、r4。三份 manifest、计划及渲染摘要均与真实发布输入一致。没有为了复验再次写入活动目录。

### F0～F3 · 本轮本地回归

在独立 `MCP_CATALOG_OUTPUT` 复核七份冻结快照和五份契约、phase2 八项工具及 shadow/enforce 渲染，均通过。phase2 摘要 `86727b0e92dce393b6908fe1fff6ffa16a8e3d9f2a3cfa85089523560c9e6113`。目录测试 70/70、k3s 脚本测试 40/40、治理测试 14/14，新增脚本语法检查通过。CI 增加 Python 编译检查，未触发远程工作流。

### B08、B15 · 订单限流配置有条件通过

按本次批准的有界故障预算实测。仅对临时空间订单 Deployment 用带 UID、resourceVersion 和旧值检查的补丁，将 RateLimit__MaxConcurrent 从 16 调至 2。未修改公共服务、业务镜像、业务规则、部署仓配置、目录或业务台账。这是 r4 发布完成后的独立配置试验。订单容器资源上限为 1 CPU、512 MiB。共享连接池仍为 4。

初次用 750 ms 主动取消，第二组有 3 个请求先后到达下游，未满足每组 6 次限流的严格断言，该轮不计通过。将取消时刻改为 2500 ms，保证突发进入限流器时已有请求尚未释放名额，保持原有并发和预算。两次分别阻塞合成订单表 22 秒，中间跨过 62 秒配额窗口。每组订单 8 并发，6 次 rate_limited、2 次下游取消，受阻读取和业务核对均无伪成功。客户端主动取消用时 2500、2501 ms，另一请求在 6197、6278 ms 收到 MCP 错误，HTTP 200 仍按失败处理。

| 故障期对照 | 有效样本 | 批准 p95 上限 | 实测 p95（升序第 19 项） | 最大 | 意外错误 |
|---|---:|---:|---:|---:|---:|
| Generic 直接读取库存 | 20 | 500 ms | 287 ms | 475 ms | 0 |
| Inventory 核对库存 | 20 | 2000 ms | 254 ms | 263 ms | 0 |

两轮的库存核对均有完整三方审计。释放锁后订单、库存再次通过，最终将订单并发恢复为 16 并验证 r4 保护摘要。**当时的默认配置不符合本项要求**。限流值 2 仅适用于本次单订单副本、4 连接池和该负载组合。扩大副本、共享方或并发前须重新核算并复测，未证明任意失控代码或持续饱和下的隔离。

### B07、B10、B19 · 撤权插入实际发布计划

在恢复原配置的 r4 上先生成待发布订单 B 计划 `da5d8210b431bbe4c18f78348ddc0a8014a106115f69b84f0cc098ececda0d0c`。验证订单、库存调用成功和对应三方审计。另验 PAT 直读未选库存资源返回 403 且没有 insufficient_scope 提示。

在审批与 begin 之间以 mcp_catalog_operator 实际封锁 order 服务，数据库 epoch 3 → 4，revision、manifest、投影及策略摘要保持 r4。以新观察值执行原计划，持锁复核因漂移拒绝。无新增待处理记录，无 Deployment UID、代次、spec 变化。原 PAT 和桌面 OAuth 访问订单均为 403，列表移除订单核对，订单审计无新增成功，库存核对和 Generic 计数仍成功。实验结束保持封锁，未为清场恢复旧权。

### 复验入口与证据索引

1. 以干净的 `172cc4d` 及本轮测试脚本为输入，在独立工作目录使用 .NET 10、Node 24 和原 M4 的 Python、Playwright 依赖。使用已复核的候选 feed 和锁目录，分别运行 `Build-ApprovedConsumers.ps1 -Destination <新目录> -Feed <包目录> -Consumers <导出的samples> -Locks <锁目录>` 和 `Test-PreviewCompatibility.ps1 -Destination <空白新路径> -Feed <包目录>`。后者需存在历史提交 3b5d7d2。两项均使用 PowerShell 7。
2. 受信构建端交付提交及镜像证明。仅用新的实验目录，在 `artifacts/m4` 放入已核对的十项 M4 镜像锁 images.json、四项摘要引用 refs.json（a、b、generic、inventory）、proofs.json（同名证明、order 为 a 的副本以及 delegation 证明）和 locks.json（order、inventory 的 Host 锁文件 SHA-256）。业务证明包括 commit、digest、files，另保留应用程序集和层摘要。实验信任根由外部提供，文件之间自洽不等于签名认证。
3. 显式指定单一测试 KUBECONFIG，`python tests/k3s/m4.py prepare` 创建独占命名空间。核对 owner.json 的名称和 UID，按原 M4 流程配置临时拉取权限，必要时提供 LAB_PULL_SECRET。不得复用生产环境。按 `python tests/k3s/governed.py <阶段> <空间名>` 依次执行 provision、db。使用实际采集的 MCP_CATALOG_OUTPUT，在工具所在工作树运行 `node tests/k3s/governed-release.mjs <实验目录下artifacts/m4绝对路径> <完整提交>`。工具与运行目录分开时将 MCP_RENDERER 指向同一受信工作树的 implementation.mjs。
4. 逐项执行 deploy、access、roll、platform、portal、native、audit、isolation、isolation-inventory、race。每步非零退出即停，禁止跳过失败记录。仅在已核实存在中断 R 操作时使用 recover 做现场对账。两个 isolation 阶段分别阻塞合成订单和库存表，按当前默认部署执行，不修改并发配置。race 会留下真实封锁，必须最后执行。全程启用 Python 断言，禁用优化模式。最后按 UID 校验执行 `python tests/k3s/m4.py destroy <空间名>`，失败也要回收。
5. [离线复核器](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/phase2/verify_governed.py) 用法为 `python tests/phase2/verify_governed.py <artifacts/m4> <独立消费者构建目录> <固锁feed>`。逐项比较镜像内容、包字节、锁、跨阶段命名空间、台账与计划链、在途采样时序、发布状态、撤权与预算。本节历史回执用 `7b098eb` 版本复核。当前复核器要求双向故障回执，单独复核本轮可加 `--b15-only`，不计入门户、原生客户端、撤权和审计入库异常复验。另在隔离副本分别改动预算样本、滚动时间、Generic 镜像、撤权 epoch、订单 B 提交，五项均被拒绝。原始实验文件留在本地忽略目录 `artifacts/formal-172cc4d`（实验记录位于 `tree/artifacts/m4`，独立构建和包目录分别为 `builds` 和 `feed`），以下摘要供独立比对。

| 观测或证明 | SHA-256 |
|---|---|
| 9 个 nupkg 的文件摘要映射 | `57e94b6b3a9f1956171c36cae7214b9e0ba679f27e37364f5bc75ad4930ff878` |
| 台账按序号读取的序号、计划 ID、正文及对账回执 | `08acf1ad3772e860d858d1ed1b1ea8615e384db5c2ce9ec84ba5022a373620ee` |
| access.json | `583e64f1e84cf5fddc636e0b5b2ea42477263246cd2960e795bde0b9d84b567c` |
| roll.json | `07b7e0a355c78e3a84f35e010a0596f80af52c869a8c161343da569c2fd9aaed` |
| platform.json | `c6eef3101049ec72d71bb351852da05f3d3f911a43fd6a8c921ac40ec1ba0c47` |
| browser.json | `2ef5d3114a5ce3f1f684174eff885fb42325fffeb3d391cdf74e3feea65f3ab5` |
| native.json | `8906ea47d2daee6966269677dc4984b008f94ccb8bad4474ae5c16b1357b2e10` |
| audit-gap.json | `ece205292b948c081f3cae398a0c72d8ef8ac1c8d8aa8419d8a3abaea14ae149` |
| isolation.json | `504cf5a6248a6b964d30561fad89afd67a581a52f21d66ff3140f7bd545336c4` |
| race.json | `a3083b88ddd968add0858bbd620296c71d29147bce2a479a4774751a0fedbebc` |
| proofs.json | `b90d3ec248d5140d651916ae57cc1aadfeb1abfde1326df389fe76baaf3b5096` |
| locks.json | `af4765f6c192de22aa82df75dbbb65dd4c9e22b792b5b6eb64eaf712b675744f` |

该索引证明本地受控实验的制品与记录一致。R 执行路径只有现场检查、台账和订单条件补丁。未接入生产 CI、包源发布审计或签名审批系统，无外部构建及发布事件的独立证明，不能由哈希相同断言外部系统从未做过等字节重建。

## B15 整改复验 · 默认配置

### 发布输入与 r2

平台配置提交 `a03a8ac`。本轮在 `mcp-verify-m4-e3ed09ec`（UID `390b0a21-5c13-4ec6-847b-4609072c6bbb`）使用原 11 类不可变镜像和独立业务 A、B 制品，未构建或推送新镜像。按 [read-v1 预算](../catalog/business/isolation.v1.json) 为两个服务各设 1 个副本、每次滚动最多额外 1 个、每 Pod 最多 1 个并发、每用户每 Pod 每分钟 12 次。按全部服务同时滚动计算 4 个业务名额，单个 Generic 的 PostgREST 连接池由 4 调整为 6，预留 2 个连接。Generic 每用户每分钟上限 60，业务配置上限合计 48。以上为平台配置变更，未改变工具契约、规则程序集或数据库迁移。

r1、r2 真实激活，epoch 分别为 1、2。r2 manifest 为 `8615ed74c2bfe5271429fadb9b1146a96288295ee61702ca96035b56dc8b2f7c`。r2 运行基线为 `7eec2f54a30b302f34a1d82f703421c4c68dd79370f5915a51d62d2216ccba56`。双业务 OAuth、PAT、缺读权限 403 及四个未选权限拒绝均通过。

### 独立发布和平台升级

r2、epoch 2 下 A → B → A 台账序号分别为 2、3，滚动窗口 5781、6171 ms。窗口内分别完成一组 692、633 ms 的实际调用。订单、库存各 8 次，16 组业务调用均匹配三条审计。授权摘要与非目标保护摘要没有变化。真实平台 r4、epoch 3 发布后仍为 A，业务 Pod UID、重启计数及实际镜像未变，旧授权 403、旧预览 409、重新授权通过、最终撤销 401。r4 manifest 为 `d0a1a96649d5b63a2f365072e9925bc7e3c9a2914fb27cc9ac2b1fbf9e9f5c11`。

首次将隔离档位直接写入 services.json，F0 正确报告冻结契约漂移。随后从独立的 [服务预算登记](../catalog/business/isolation-services.json) 读取档位，恢复原文件，未更新冻结哈希。以相同来源提交标识重新编译三份归档，manifest、计划和渲染摘要逐一相同。此次核对仅验证编译等价性，未改写已激活的来源提交。

### 定开与发布反例

隔离候选包构建并运行第三方模板用例。通过 3 个正例，拒绝 14 个反例，1 个缺能力任务被阻断。新增无条件 for、恒真 while、直接递归三个 AI003 反例和篡改 SPEC、预算文件两个 AI001 反例。SDK 业务运行时与主仓业务源码没有改动。测试用预览包单独构建，未替换既有 feed 或发布正式包。

### 订单异常下的默认隔离

两轮各 8 并发，均在业务侧限流 7 次，下游只出现 1 次 get_orders 取消，业务与读取同 trace、不同 callId。第一轮客户端 2501 ms 主动取消，第二轮 6154 ms 返回协议错误。合计 14 次限流、2 次取消，无重复读取。两轮均在订单表受限的 22 秒窗口内完成各 10 次 Generic 直接读取库存和 10 次库存核对。Generic p95 240 ms、最大 392 ms，库存 p95 268 ms、最大 500 ms，意外错误均为 0。核实库存三方审计，故障解除后两项业务恢复。验收脚本没有调整业务工作负载配置，部署与受保护的 Pod 标识保持一致。

### 发布强制检查与重放

- 独立登记和配置核算覆盖无业务、单业务及双业务组合。平台切换检查新旧服务并集，避免退役服务尚未排空时过量登记。未授权扩缩容、无预算、预算漂移、配置重复、限流关闭、CPU 或内存缺项、代理和 Secret 投影漂移均阻断。旧 M0 独立发布脚本在修改集群前拒绝没有预算的旧基线。
- 单独从现场读取 Deployment、Pod、ConfigMap、HPA，复核器通过。在内存副本将 Generic 池降回 4，或分别把订单、库存并发改回 16，三个反例均被拒，未对集群执行变更。
- 目录测试 71/71，治理测试 15/15，k3s 脚本测试 40/40。shadow、enforce、库存单服务和双业务四版离线台账演练通过。原有七份快照、五份冻结契约和八个 phase2 工具一致。
- 适用边界为本轮受治理单次读取服务、一个 Generic 副本、两个 Delegation 副本、业务各一个副本。两个业务同时滚动按静态峰值核算，实际演练为独立订单滚动。数据库整体故障、恶意代码、跨节点故障、共享鉴权资源长期饱和及任意载荷不在本轮证明范围内。

### 库存异常与最终判定

反向阻塞库存，使用完全相同的时间窗口、限额和样本量。Generic 直接读订单，业务对照调用订单核对。两轮各 8 并发，合计 14 次限流、2 次取消，客户端主动取消 2502 ms，下游超时返回错误 6165 ms。每轮仅一条 get_stock_items 取消，均与业务取消同 trace、不同 callId。20 次订单核对三方审计全部匹配，解除阻塞后订单与库存均恢复。

| 阻塞对象 | 对照 | 样本 | p95 上限 | 实测 p95 | 最大 | 意外错误 |
|---|---|---:|---:|---:|---:|---:|
| 订单 | Generic 读取库存 | 20 | 500 ms | 240 ms | 392 ms | 0 |
| 订单 | 库存核对 | 20 | 2000 ms | 268 ms | 500 ms | 0 |
| 库存 | Generic 读取订单 | 20 | 500 ms | 188 ms | 219 ms | 0 |
| 库存 | 订单核对 | 20 | 2000 ms | 553 ms | 569 ms | 0 |

p95 取升序第 19 项。每轮从上锁到首批 10 组对照完成均确认锁有效。故障前后校验镜像、业务 Pod UID 和重启次数、其他服务就绪状态、受保护配置摘要及台账。B15 在上述部署和批准预算下通过。没有将基于实验数据的性能结论外推到更大并发或其他拓扑。

本地执行 `python tests/phase2/verify_governed.py artifacts/b15-7b098eb/tree/artifacts/m4 artifacts/formal-172cc4d/builds artifacts/formal-172cc4d/feed --b15-only` 通过。另复制证据篡改延迟、滚动窗口、运行镜像、预算、审计计数、样本量和提交，共 7 项均被拒。此轮未重跑全套门户、原生、撤权和审计故障用例，不借用前一空间的回执放行。

| 证据 | SHA-256 |
|---|---|
| 台账 | `1af944211c9cce6130bbfda49a34475fa282f13ad8b033217c781948859c3fc0` |
| roll.json | `150304a7d4c025a80ce71e06fbaf23f013e4cc0bad1c8d3c39acc3b1baf145ae` |
| platform.json | `ff52c254d209396498532bf2d42cced479809c68cab5400f3c723c7d458f9c8e` |
| isolation.json | `8d99cc87c8e33eb96d5bc7a2a71ed6e1287a9a9a5d3a6bca7a45f54ac45034ba` |
| isolation-inventory.json | `322f1d824e9701cfdc153ae3000d263004186cfc0b9e47c4511b4f2fde2f6e25` |

本轮 B15 空间已核对名称及 UID 后删除，再次查询确认不存在。没有变更公共入口、覆盖镜像或合并 main。
