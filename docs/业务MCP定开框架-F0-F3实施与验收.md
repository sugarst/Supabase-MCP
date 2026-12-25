# 业务 MCP 定开框架 F0～F3 实施与验收

对应[技术方案 v1.1](业务MCP定开框架与NuGet契约化改造技术方案-v1.1.md)。基线为 main 的 `48fdc81eec51cd62ee6c36ab614efef7ba8cb4c7`。以下结果区分自动化检查、隔离环境联调和正式准入。

**当前结论**　可试用预览包、开发业务规则并生成独立发布候选。此次订单规则演练没有改动平台运行时源码、公共镜像、目录授权或数据库迁移。生产 R 发布入口保持关闭。未获批准的策略变化、证据缺失、环境漂移均须停止发布。

## 实施记录

| 阶段 | 交付和验证 | 结论 |
|---|---|---|
| F0 · `33ef280` | 在原始代码上两次采集实际 SDK 输出，冻结 [7 份快照和 5 份契约](../catalog/business/baseline.v1.json)。核对 WorkBuddy 依赖，补入自动发现及 OAuth 脚本。迁移前 .NET 测试 439 项 | 快照可重复。平台及认证联调证据后续补采，缺项见下表 |
| F1 · `3b5d7d2` | 抽出 Contracts、Client、Hosting。订单和库存项目独立管理包源、版本和锁文件。仓外目录分别通过 30、6 项测试，契约摘要一致 | 候选包隔离构建通过。未向正式源发布 |
| F2 · `cd91831`，后续加固于 `f04689a` | 增加 Sdk、Testing、Analyzers、Templates 和 Cli。宿主统一执行，Domain 只保留纯规则。第三个业务仓从模板创建，另建可变策略 v2 试点 | 主解决方案 403 项，独立订单 30 项、库存 7 项。统一检查器 3 个正例通过，9 个拒绝，1 个因能力不足阻断。未进行三个真实 AI 客户端的独立签收 |
| F3 · `f04689a` | 独立业务台账、单容器变更、故障对账、平台清单合成、k3s 订单切换和授权对照 | 隔离滚动与离线平台合成通过。尚未通过完整生产准入 |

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

审核后提交初始仓库及包锁。按 [SPEC](../sdk/GenericMcp.Business.Templates/content/SPEC.md)、[任务 Schema](../sdk/GenericMcp.Business.Templates/content/task.schema.json) 和 [报告 Schema](../sdk/GenericMcp.Business.Templates/content/result.schema.json) 派发任务。模板中必须能读到 `spec.lock.json` 和 `capabilities.lock.json`。用已批准业务基线的完整 Git 提交和原始 SDK 输出字节的 SHA-256 填写外部任务文件。这里的原始字节摘要与 F0 规范化快照摘要分别计算。

在干净的独立业务仓根执行 `& "$HOME/mcp-tools/mcpbiz" verify --task $approvedTask --format json`。退出码 0 表示通过，2 表示违反边界或测试失败，3 表示能力或任务不支持，4 表示未取得完整证据。后三者均禁止发版。检查器从 Git 提交导出源码，先排除新增测试运行冻结验收，再单独运行补充测试。外部系统应固定验证器和任务版本，禁止用业务仓自报的结果放行。

预览版任务范围仅为 R、单工具、单 UUID 读取。支持的输入以实际 Schema 为准。方案第 5 节的行为描述、向量和批准记录由受保护的任务系统映射到已审核夹具，尚不直接解析整份示例 JSON。可运行样例见 [Test-BusinessSdk](../tests/phase2/Test-BusinessSdk.ps1)。独立 Reserve v2 试点按 5 → 10 演练，两个版本各校验 128 组组合，另测不可见、零数量、错行和固定读取参数。v1 直接增加 10 件保留量被拒。

## 业务实现发布

[台账控制器](../tools/business_release.py) 按环境使用受保护的 SQLite 文件。单机写锁串行化全部服务及平台计划。不能将临时 CI 工作目录、多份副本或独立数据库当成同一个台账。调用方式为 `python tools/business_release.py 受保护的台账路径`，通过标准输入传入单个 JSON 对象。不要把台账、集群配置或审批凭据提交到业务仓。

| action | 关键输入及动作 |
|---|---|
| migrate | 首次从已验证的归档与实际环境提取 observed，提供 approval。以序号 1 登记，不改历史归档 |
| propose | 提供 observed 和 candidate，含 service、image、commit、version、evidence。image 必须带 sha256，evidence 为受信测试证据摘要。回退增加 rollback 字段指向兼容的历史序号 |
| begin | 传入原 plan、独立审批系统给出的 approvedId 和 approval、重新采集的 observed，R 另传当前 deployment。持锁重算计划并记入待执行。仅输出针对 UID、resourceVersion、容器名和旧镜像做条件检查的单镜像补丁 |
| reconcile | 重新获取 observed，按 id 对账。旧状态返回 not-applied，保持冻结。新状态须有探针回执摘要 receipt 才生效。冲突时停止写入并人工核实，绝不恢复旧权限 |
| status | 返回待执行计划或生效记录。中断后先查询。不得删库、重置序号或自动重放 |
| platform | 传入 observed 与包含 candidate、evidence 的候选对象。必须推进目录版本，受治理环境需推进 epoch。保留兼容业务镜像，已退出服务不得复活。能力、SDK 或契约不兼容须重新评审 |

[清单合成工具](../tools/GenericMcp.Catalog/implementation.mjs) 输入包含 directory、manifest、environment、epoch 和按服务给出的 sdk 锁摘要。先用可信 manifest 校验整个归档并渲染，输出 state、objects 和 renderedSha256。第二参数可传经审批的生效状态文件，重新核对全量目标、契约和非镜像字段。平台发布须使用复核后的 objects，不能跳过台账直接应用旧 kustomization。R 不产生目录激活 SQL。平台审批及 SQL 继续走现有流程。

归档渲染值不能代替现场观测。平台适配器须统一处理 API Server 默认字段，独立采集实际授权代次、身份与配置、镜像及运行内容、Pod 重建、构建和包发布事件。将现场证据和业务提交绑定到审批，先验证再执行，之后以同样方式复核。CLI 不内置集群写权限或审批签名服务。生产部署控制器尚未接管既有发布入口。

执行 `python tests/phase2/rehearse_implementations.py <本次 rehearsal 目录下的 review.json>` 可串联四个实际渲染的离线归档和业务台账。演练在 r1 切换 A、B 并回退 A，随后 r2 加入库存，r3 退出库存，r4 经新登记再次加入。序号依次到达 4、5、6、7。每轮校验订单保持 A、归档原文不变。镜像和 epoch 使用离线夹具。

## 隔离环境实测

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

## 准入缺口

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
