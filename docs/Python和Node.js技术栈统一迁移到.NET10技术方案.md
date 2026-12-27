# Python 和 Node.js 技术栈统一迁移到 .NET 10 技术方案

**修订稿 v2.2 · 盘点基线为 [main 2b3030b](https://github.com/sugarst/Supabase-MCP/commit/2b3030bfea751f849765dcb482fede4c44d34b9c)。第 3 节固定原始路径与编号，后续批次按编号核对进度。**

## 1. 结论与边界

基线仓库已无受 Git 跟踪的 Python 源文件。许可证、历史审查、部署初始化、文档发布编排已改成 4 个 .NET 10 File-based Apps。业务候选、发布账本、WorkBuddy 和测试编排已进入现有 .NET 项目。本方案逐项处理基线的 53 个 `.mjs`，优先去除重复判定和失去调用方的旧流程。

| 范围 | 基线文件 | 原位改为 File-based App | 并入现有 .NET 项目 | 保留 | 直接删除 |
|---|---:|---:|---:|---:|---:|
| 站点、文档发布、门户及原生示例 | 8 | 0 | 0 | 8 | 0 |
| `tests/` 下除 `k3s/` 以外的文件 | 7 | 1 | 2 | 3 | 1 |
| `tests/k3s/` | 38 | 0 | 21 | 15 | 2 |
| **合计** | **53** | **1** | **23** | **26** | **3** |

五批在仓库内已移除 27 个 `.mjs` 路径，剩余 26 个。**保留不等于已通过运行验收**，其中包括按范围暂缓的集群夹具。原有回放脚本一换一改用 C#，工具职责和入口总数不增加。不新增 CLI、子命令、MCP 工具、独立项目、解决方案、探针或集群部署流程。以下进度只描述代码与离线检查。

| 批次 | 本分支进度 | 结果 |
|---|---|---|
| 第一批 | 已核对 | 原始 53 项与 `main` 一一对应，区分静态导入、动态读入、CI 语法检查和待核实装配 |
| 第二批 | 已替换 14 号 | [Replay.cs](../tests/phase1/Replay.cs) 接替原回放，不新增工具。剩余 52 个 `.mjs` |
| 第三批 | 已并入 33～34、36～37、39～40 号 | [LabEvidence.cs](../tests/GenericMcp.K3s.Runner/LabEvidence.cs) 统一判定，[LabTests.cs](../tests/GenericMcp.K3s.Tests/LabTests.cs) 承接原 10 个用例及边界变体。剩余 46 个 `.mjs` |
| 第四批 | 已并入 17 个文件的有效断言 | 7 个平台文件、10 个业务文件并入已有项目。剩余 29 个 `.mjs` |
| 第五批 | 已删除 10、31、53 号 | 剩余 **26 个** `.mjs`，与原清单的保留项逐一对应。加上浏览器 JS 和两个 TS 文件，`Keep` 共 29 项 |

复核时按第 3 节的保留项与 Git 和 `Keep` 比较。仓内受跟踪入口和离线验收已切换，未核实仓外手工装配的镜像及命令。真实认证、集群、跨副本和持续负载均未验收。

### 1.1 复审口径

前三批的复审口径如下。

1. 基线的 53 个 `.mjs` 与 56 个 `Keep` 路径相差一个浏览器脚本和两个 TypeScript 文件。第三批切换后为 46 和 49，不能把 26 个最终保留项提前当成本轮目标。单文件计数采用可执行入口，原来的 4 个 C# 入口加上转写的回放共 5 个，业务工具总数不变。
2. 基线的三份 Node 契约测试共 10 个用例。`LabEvidence.Metrics` 还负责 M3、M4 的 `regression` 回执，二者沿用 M2 指标。采集端不变，测试须独立覆盖 M2～M4 共用分支、额外字段、缺失值、非整数时延和错误恢复状态。不能用删除测试后的通过率判断等价性。
3. 录制转换保持本地文件输入和浏览器播放。正式报告检查与渲染各自负责输入校验，前者校验业务预期，后者拒绝明显未脱敏的事件、超出浏览器计时范围的时间及非法 JSON，不上传或执行录制内容。转义不能代替发布前的人工脱敏确认。
4. 原 `Inventory.csv` 的历史调用方不能作为脚本仍被执行的证据。先检查 Git 索引、动态路径、CI、样本装配及当前指南，保留外部依赖待确认的文件。通过原有 P1、P5 退役分组登记七个旧路径，校验替代文件和引用，不扩展清单阶段枚举。

- 按 `git ls-files` 统计受跟踪路径，排除本地构建目录和依赖缓存。逐项核对源码、导入、标准输入拼接、动态文件名、构建打包、CI 及文档引用。文件扩展名不能单独证明 Node.js 是宿主依赖。
- [Inventory.csv](../tests/migration/Inventory.csv) 的 `Keep` 随工作树更新，表示当前仍在仓库中的文件。另有 1 个 `Portal/app.js`、2 个 TypeScript 文件 `site/src/content.config.ts` 和 `tests/phase1/edge/index.ts`，分别属于浏览器、Astro 和 Deno，不计入 53。只有 `site/` 仍有 npm 项目和锁文件。
- [旧版方案](https://github.com/sugarst/Supabase-MCP/blob/2b3030bfea751f849765dcb482fede4c44d34b9c/docs/Python和Node.js技术栈统一迁移到.NET10技术方案.md) 的 57 个旧源文件、Catalog 两个 npm 清单和双实现比对属于历史迁移记录。现行基线不再保留旧 Python 写入方、Node Catalog、旧桌面代理或历史包兼容路径。历史结果仅供追溯，不能替代当前契约测试。
- 以[架构清理方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)、[主解决方案](../GenericMcp.slnx)和[现行 CI](../.github/workflows/ci.yml)交叉核对。只读宿主、独立业务投影、显式写入夹具分别验收。固定订单目录、固定工具数量和旧写入口不得重新成为平台默认行为。

### 1.2 证据的强弱

| 可核对的事实 | 评审结论 |
|---|---|
| `client-and-site` 基线运行 F4、订单和 M0～M4 共 7 个 `.test.mjs` 文件，第三批后运行 F4、订单、M3、M4 共 4 个，另对 K3s、WorkBuddy 脚本执行 `node --check` | 前者有行为断言。后者只解析语法，不解析全部导入，也不证明外部调用正常 |
| [LabPlan.cs](../tests/GenericMcp.K3s.Runner/LabPlan.cs) 按名称拼接路径，[LabSimulation.cs](../tests/GenericMcp.K3s.Runner/LabSimulation.cs) 复核摘要，[ClusterTarget.cs](../tests/GenericMcp.K3s.Runner/ClusterTarget.cs) 读取源码交给 `/lab/check` | M0、M1、M2 使用对应客户端。M3 使用 M2 客户端和浏览器。M4 还使用 M4 客户端。不能只按静态 import 查找调用方 |
| [Stage.cs](../tests/GenericMcp.K3s.Runner/Stage.cs) 收录生命周期客户端和 `entry-contract.json`，F4 测试用 `node:vm` 执行该客户端 | 保留真实被执行的脚本及测试。JSON 契约与同名 JavaScript 辅助函数分开处理 |
| 清单的 `Caller` 仍有 `run.mjs`、`lab.py` 等旧名称，一些片段依赖外部注入的 `input`、`step`、`authorize` | 清单和历史文档不足以证明调用方仍存在。旧拼接器已退役。外部镜像、手工验收及未入库脚本的依赖需在实施前单独核对 |

## 2. 已落地的 .NET 10 入口

### 2.1 已有四个 File-based Apps 与本轮回放转换

使用 [global.json](../global.json) 指定的 .NET 10 SDK 基线。脚本从仓库根目录以 `dotnet run --file 路径 -- 参数` 调用，无须创建项目。部署脚本通过 `#:include ../Command.cs` 共享[进程执行逻辑](../deploy/Command.cs)，该文件没有独立入口。

| 已退役来源 | 当前入口 | 当前职责与限制 |
|---|---|---|
| `tools/licenses.py` | [Licenses.cs](../tools/scripts/Licenses.cs) | 从已还原的 NuGet 元数据与 `site/package-lock.json` 生成 CSV。只读本地输入，不自动还原，不需要运行 npm |
| `tools/review-history.py` | [ReviewHistory.cs](../tools/scripts/ReviewHistory.cs) | 默认检查 Git 索引，支持 `--history`、`--locations`、`--pattern-file`。独立 Gitleaks 作业继续运行 |
| `deploy/k3s/provision.py` | [Provision.cs](../deploy/k3s/Provision.cs) | 只接受 `--kubeconfig FILE secret` 或 `database`。拒绝轮换已有 Secret，按空库安装入口执行。已无 `storage` 操作 |
| `deploy/docs/release.py` | [Release.cs](../deploy/docs/Release.cs) | 支持 `prepare`、`watch`、`inspect` 和 `publish APPROVED_VERSION`。C# 管理候选与批准版本，站点测试和发布后 Pagefind 验证仍调用 npm、Node.js |

本轮新增的 C# 文件替换原有 Node 回放，调用与验收详见第 4.1 节。

### 2.2 已有项目与职责

以下是上轮迁移已经纳入 `GenericMcp.slnx` 的九个项目。后续还可复用原有的平台测试项目。所有变更保持 `net10.0`、锁定还原及 MCP 包精确版本 `[2.5.0]`，不把测试依赖引入业务 SDK。

| 项目 | 接替的功能与边界 |
|---|---|
| `tools/GenericMcp.WorkBuddy` | 替代 Node 桌面代理和登录编排，提供 Windows x64 自包含交付。策略校验、回环登录、刷新和重试在 .NET 内执行 |
| `tools/GenericMcp.Catalog` | 接替 Node 目录与业务候选生成。`compile` 使用登记、摘要与证据，`business` 生成演练候选，`rehearse`、`plan`、`activation`、`verify-bundle` 分别处理演练、计划、批准材料及归档核验 |
| `tools/GenericMcp.Release` | 接替 Python SQLite 发布账本。标准输入读取受控请求，使用 `initialize` 建账，限制单写并校验审批、前序状态和对账。与文档站 `Release.cs` 无关 |
| `tools/GenericMcp.Governance` | 共享严格 JSON、摘要及证据规则的类库，无独立运维入口 |
| `tests/GenericMcp.Integration.Runner` | 容器预检、隔离数据库、Phase 1 记录检查、候选演练与回执复核。`phase1 DIR` 只校验录制和报告，不生成回放 HTML |
| `tests/GenericMcp.K3s.Runner` | 计划、模拟、受控执行与证据复核。`gate`、`window` 负责判定已有样本，不产生负载 |
| `tests/GenericMcp.Governance.Tests` | 覆盖候选、交付、审批和账本状态 |
| `tests/GenericMcp.K3s.Tests` | 覆盖模拟、回执、性能判定和生命周期约束 |
| `tests/GenericMcp.WorkBuddy.Tests` | 覆盖 .NET 桌面代理行为，独立原生客户端的互操作测试另行保留 |

### 2.3 P0～P6 现状与剩余边界

| 阶段 | 已有成果 | 仍需区分的验收范围 |
|---|---|---|
| P0 基线 | 已有 `Inventory.csv`、锁文件检查和分离的 CI 作业 | 五批已更新清单，按当前用途维护 `Keep` 与调用方 |
| P1 本地脚本 | 许可证、历史检查已切换 | 文件变更后复查许可证清单和脱敏失败路径 |
| P2 部署脚本 | 两个入口已切换，现有测试使用模拟命令和隔离输入 | 真实初始化、镜像推送、网关发布和恢复另验 |
| P3 桌面 | 桌面执行脱离 Node，保留原生参考客户端 | 真实登录、退出、续期和桌面交付另验 |
| P4 业务交付 | .NET 生成、校验、演练候选，账本统一写入 | 演练不构成正式批准，真实发布、恢复及对账另验 |
| P5 测试编排 | 两个 Runner 与现有测试项目承接旧驱动职责 | 模拟、录制复核、隔离容器和真实集群是不同证据。按批补齐可离线验证的行为 |
| P6 退役 | 旧入口和旧 npm 清单已移除，CI 启用 `-RequireComplete` | 原退役检查不覆盖所有剩余 JS 动态调用。已扩展路径与调用检查，外部装配仍单独核实 |

## 3. 逐文件处置清单

路径列为 `2b3030b` 盘点快照，不代表所有文件仍存在。各行保留切换时的判断依据和原编号。每行只有一个主去向，按完整路径计数。**单文件**指原脚本原位替换。**并入**指已有 .NET 实现接管判定或现有测试补齐有效行为，随后移除对应 JS。**保留**包括运行依赖、独立互操作验证和明确暂缓的夹具。**删除**指不移植旧实现，删除前仍须通过第 4.3 节的检查。

表中 `Delegation.Tests`、`K3s.Runner`、`K3s.Tests`、`Governance.Tests` 均省略项目名前缀 `GenericMcp.`，与 `GenericMcp.Tests` 同在 `tests/`。多项目表示分担不同断言，不复制同一判定。

### 3.1 站点、门户和原生示例（8）

| 编号 | 基线路径 | 去向 | 承接位置或使用方 | 依据及验收要点 |
|---|---|---|---|---|
| 01 | `site/astro.config.mjs` | 保留 | Astro 构建 | 直接配置 Starlight、Markdown 处理和站点基路径。根路径与 /docs 两次构建都要通过 |
| 02 | `site/check.mjs` | 保留 | npm test | 加载构建出的 Pagefind 客户端，查缺页、断链、搜索。C# 重写无法直接证明同一 JS 客户端可用 |
| 03 | `site/src/documents.mjs` | 保留 | Astro 加载器、配置和检查 | 统一 README 映射、slug、输出目录和链接路由。两种基路径使用同一映射 |
| 04 | `site/src/markdown.mjs` | 保留 | Astro Markdown 插件 | 在构建管线改写文档链接、资源和 Mermaid。检查站内及仓库链接 |
| 05 | `deploy/docs/verify.mjs` | 保留 | Release.cs 发布后验证 | 实际调用 Pagefind、HTTPS 和指定 CA。保留线上搜索及重试语义，离线仅模拟调用 |
| 06 | `src/GenericMcp.Delegation.Host/Portal/permissions.mjs` | 保留 | 门户 app.js、M3 测试 | 比较授权工具集合与返回目录。部分 HTTP 200、额外工具和未完分页均不能判定连接成功 |
| 07 | `tools/workbuddy/native.mjs` | 保留 | 原生参考客户端、M4 测试 | 独立验证 PKCE、一次回调、取消、续期和退出。不得作为桌面代理运行依赖 |
| 08 | `tools/workbuddy/oauth.mjs` | 保留 | native.mjs、M4 测试 | 验证受保护资源和授权服务器发现、可信 issuer、范围和元数据不一致拒绝 |

### 3.2 其他测试与离线回放（7）

| 编号 | 基线路径 | 去向 | 承接位置或使用方 | 依据及验收要点 |
|---|---|---|---|---|
| 09 | `tests/f4/tool-units.test.mjs` | 保留 | CI、Node VM | 直接执行生命周期客户端。必须捕获故障时假成功、权限串用、恢复与冷却错误，保留对 JS 源码的测试 |
| 10 | `tests/p0/login.mjs` | 删除 | 旧合成登录片段 | 旧调用方已退役，脚本向标准输出写访问令牌。M0 已有 PKCE、状态及回调校验，不保留独立令牌导出 |
| 11 | `tests/p1/load.mjs` | 保留 | TypeScript SDK 隔离客户端 | 保留 SDK 直连和网关的独立观察。故障、恢复和回退需特定夹具，旧地址不作为现行配置 |
| 12 | `tests/p1/write.mjs` | 并入 | GenericMcp.Tests、Delegation.Tests | 取出 MRTR 确认、只读用户拒绝及撤权后旧状态失效断言。淘汰固定 8/10/11 项目录和旧网关写模式 |
| 13 | `tests/phase1/client.mjs` | 保留 | Inspector 容器中的 SDK 客户端 | 保留跨语言调用、RLS、CSV 和隔离写夹具互操作。旧 Storage、Edge、目录前提不得套用到纯平台 |
| 14 | `tests/phase1/replay.mjs` | 单文件 | tests/phase1/Replay.cs（已替换） | 只迁移两份本地录制转 HTML 的宿主逻辑。保持输出文件和浏览器播放行为，详见第 4.1 节 |
| 15 | `tests/phase2/write.mjs` | 并入 | GenericMcp.Tests | 复用写工具与审计测试，验证直接写入先确认、审计意图失败拒绝和成功只生效一次。聚合路径仍只读 |

### 3.3 K3s 共享片段、治理和业务用例（16）

| 编号 | 基线路径 | 去向 | 承接位置或使用方 | 依据及验收要点 |
|---|---|---|---|---|
| 16 | `tests/k3s/auth-relay.mjs` | 并入 | Delegation.Tests | 并入现有刷新夹具，模拟响应丢失、暂停、用户查询延迟，核对刷新次数和取消释放。不另起代理服务 |
| 17 | `tests/k3s/bench.mjs` | 保留 | 既有压测客户端片段，暂缓 | 区分 direct、read、order，采样和用户隔离由客户端观察。已有 Benchmarks.Assess 只验报告 |
| 18 | `tests/k3s/business-client.mjs` | 并入 | Delegation.Tests、Governance.Tests | 提取同一 OAuth/PAT 在规则切换前后的最小授权、目录稳定、撤销及越权拒绝。去掉定时滚动步骤 |
| 19 | `tests/k3s/business-policy.mjs` | 并入 | Delegation.Tests | 在批准摘要变更后验证旧令牌拒绝、过时预览 409、重新授权成功。去掉固定订单发布流程 |
| 20 | `tests/k3s/client.mjs` | 保留 | 既有客户端传输和读断言，暂缓 | 含 send、rpc、tool 和顶层合成用例，其他片段依赖同类注入。七读与订单只适用于指定投影，不能作为纯平台预期 |
| 21 | `tests/k3s/cross.mjs` | 并入 | Delegation.Tests | 用独立请求上下文验证重复绑定冲突、单会话退出与全量解绑。真实跨副本路由和 TLS 不算离线覆盖 |
| 22 | `tests/k3s/entry-contract.mjs` | 并入 | Delegation.Tests | 复用 PublicHttpContract、取消测试和原 JSON，用例补齐超时后下一请求恢复。保留 JSON，淘汰未接线的 JS 适配层 |
| 23 | `tests/k3s/governed-audit.mjs` | 并入 | GenericMcp.Tests、Governance.Tests | 覆盖读成功后结果记录失败、缺口识别、对账和恢复。审计缺口 `metrics.gap` 须与 `exception.trace` 的 32 位小写十六进制追踪标识一致，尝试次数为 1 且已恢复。区分写入前审计失败与读取后记录失败 |
| 24 | `tests/k3s/governed-client.mjs` | 并入 | Delegation.Tests | 用当前批准的工具选择验证最小 PAT、缺少读权限和拒绝未选工具。先处理依赖其共享函数的其他片段 |
| 25 | `tests/k3s/governed-isolation.mjs` | 并入 | K3s.Tests、Delegation.Tests | 验证取消、假成功、故障工具与对照工具隔离、样本及分位数越界。合成样本不代表真实延迟 |
| 26 | `tests/k3s/governed-platform.mjs` | 并入 | Delegation.Tests、Governance.Tests | 覆盖平台版本切换、摘要变化、旧授权失效、过时请求拒绝和重新授权，移除固定 12 项假设 |
| 27 | `tests/k3s/governed-race.mjs` | 并入 | Delegation.Tests | 在授权与调用之间撤权，断言旧 PAT 和旧快照均不能继续调用，其他工具仍按各自授权处理 |
| 28 | `tests/k3s/governed-roll.mjs` | 并入 | Governance.Tests、Delegation.Tests | 提取提升及回退的摘要、目录、最小权限和撤销不变量。分开记录真实滚动期间连续性未验 |
| 29 | `tests/k3s/inspector.mjs` | 保留 | 真实 Inspector CLI 适配，暂缓 | 需要 Node CLI、隧道和证书校验。语法检查不能证明外部 CLI 和实验环境可用 |
| 30 | `tests/k3s/lifecycle-client.mjs` | 保留 | Stage 输入、F4 VM | 保留契约驱动的工具隔离、规则变化、故障和恢复。改动须复核打包摘要和 F4 正反例 |
| 31 | `tests/k3s/load.mjs` | 删除 | 重复的短并发读取片段 | 既有 bench 的 read 路径包含逐用户校验、并发采样和清理。确认覆盖 1/4/8/16 档及失败判定后移除重复输出 |

### 3.4 M0～M4 采集与判定（13）

| 编号 | 基线路径 | 去向 | 承接位置或使用方 | 依据及验收要点 |
|---|---|---|---|---|
| 32 | `tests/k3s/m0-client.mjs` | 保留 | LabPlan 的 M0 输入 | 登录、轮换、撤权和恢复观测。保留原始采集与计划摘要，结果判定归 .NET |
| 33 | `tests/k3s/m0-contract.mjs` | 并入 | K3s.Runner | 复用 LabEvidence.Metrics 的 M0 分支，复核状态、时延、字段精确集合与两类恢复结论 |
| 34 | `tests/k3s/m0-contract.test.mjs` | 并入 | K3s.Tests | 迁移 6 个测试，覆盖仅自然到期、非授权故障、额外字段、时延边界与上游恢复 |
| 35 | `tests/k3s/m1-client.mjs` | 保留 | LabPlan 的 M1 输入 | 保留禁用、解禁、重新验证及旧链路观测。重启证据由既有 Runner 复核 |
| 36 | `tests/k3s/m1-contract.mjs` | 并入 | K3s.Runner | 复用 M1 分支，验证旧会话、旧刷新、恢复、租户及字段集合 |
| 37 | `tests/k3s/m1-contract.test.mjs` | 并入 | K3s.Tests | 迁移 2 个测试，旧访问或刷新链误放行、缺失和多余字段均失败 |
| 38 | `tests/k3s/m2-client.mjs` | 保留 | LabPlan 的 M2～M4 输入 | 保留 PAT 授予、轮换、撤销、隔离及恢复的跨语言采集。M3、M4 也读取此文件 |
| 39 | `tests/k3s/m2-contract.mjs` | 并入 | K3s.Runner | 复用 M2 指标校验。目录 8 项和 36 行限定在指定实验样本，不能扩展为全局契约 |
| 40 | `tests/k3s/m2-contract.test.mjs` | 并入 | K3s.Tests | 迁移 2 个测试，覆盖拒绝状态、续期计数、恢复及意外敏感字段 |
| 41 | `tests/k3s/m3-browser.mjs` | 保留 | LabPlan、Playwright | 验证真实门户交互、浏览器状态及会话退出。禁止用模拟 HTTP 替代浏览器验收 |
| 42 | `tests/k3s/m3-contract.test.mjs` | 保留 | CI、门户 JS | 直接导入 permissions.mjs，验证工具顺序、残缺聚合、额外工具和分页 |
| 43 | `tests/k3s/m4-client.mjs` | 保留 | LabPlan 的 M4 输入 | 原生客户端回环和授权范围观测。保留对外协议验证及现有装配约定 |
| 44 | `tests/k3s/m4-contract.test.mjs` | 保留 | CI、原生 JS 示例 | 直接验证发现、回调、取消、刷新序列化和响应丢失。与 WorkBuddy.Tests 的被测对象不同 |

### 3.5 订单、合作方与其他夹具（9）

| 编号 | 基线路径 | 去向 | 承接位置或使用方 | 依据及验收要点 |
|---|---|---|---|---|
| 45 | `tests/k3s/order-contract.mjs` | 保留 | 独立订单客户端契约 | 验证金额、状态、不可见订单、差异集合与跟踪标识。限订单示例，不作为宿主默认工具 |
| 46 | `tests/k3s/order-contract.test.mjs` | 保留 | CI、订单 JS 契约 | 用忽略金额或状态的错误实现验证上述矩阵确实能够发现问题 |
| 47 | `tests/k3s/parity.mjs` | 并入 | GenericMcp.Tests、Delegation.Tests | 以同一显式读夹具比较直连与聚合目录、行、CSV、列可见性。移除固定表名对平台的假设 |
| 48 | `tests/k3s/partner-client.mjs` | 并入 | Delegation.Tests、K3s.Tests | 提取合作方工具可见性、单工具 PAT、参数隔离、错误参数和停用负例，使用当前投影 |
| 49 | `tests/k3s/partner-exit.mjs` | 并入 | Delegation.Tests、Governance.Tests | 覆盖退出后旧令牌拒绝、新会话不再可见、旧审批摘要 409 及退出顺序 |
| 50 | `tests/k3s/probe.mjs` | 保留 | 既有告警观察片段，暂缓 | 依赖注入的请求上下文和隔离接收端，记录 503 与恢复。此次不增加接收端或调用入口 |
| 51 | `tests/k3s/review.mjs` | 并入 | Delegation.Tests、GenericMcp.Tests | 把第二工作负载的主体、授权绑定、最小结果和分工具审计隔离并入现有测试。舍弃旧共享审计路径 |
| 52 | `tests/k3s/soak.mjs` | 保留 | 既有长稳夹具，暂缓且未接通 | 导入的同目录 login.mjs 不存在，client.mjs 也未导出所需函数。未证明外部装配可用，不作为可运行入口 |
| 53 | `tests/k3s/writes.mjs` | 删除 | 旧聚合写入和回执场景 | 依赖固定 12 项、聚合写入和 get_order_operation，与现行只读授权冲突。保留直接写夹具及拒绝聚合写入测试 |

## 4. 迁移设计和删除条件

### 4.1 唯一适合单文件替换的回放脚本

14 号是纯本地文件转换。其余看似短小的 `.mjs` 多依赖浏览器、SDK、共享客户端上下文或项目内的证据模型。将这些片段逐个翻译成可执行 `.cs` 会增加入口并复制判定。

- 保持职责不变。已用 `tests/phase1/Replay.cs` 一换一替换旧脚本，无 `.csproj`、无第三方包、无新子命令。从仓库根目录执行 `dotnet run --file tests/phase1/Replay.cs`。
- 输入为 `artifacts/phase1/Supabase.cast`、`Keycloak.cast`，输出仍为同目录的 `replay.html`。只把文件读写、JSON 解析、安全嵌入和 HTML 生成迁到 .NET。保留浏览器内事件顺序、时间间隔、两条轨道和重播按钮，离线打开不发网络请求。
- [ContainerLab.Phase1](../tests/GenericMcp.Integration.Runner/ContainerLab.cs) 校验同目录报告与录制并返回摘要。正式验收先运行已有 `phase1 DIR`，再从同一批已脱敏录制生成页面。渲染器不调用旧脚本、不复制业务报告判定，也不将旧报告格式变成平台准入条件。
- 两轨标题须分别为 `Supabase | MCP Inspector CLI`、`Keycloak | MCP Inspector CLI`。缺轨、标题缺失或错配、错误版本、错误事件类型、非法时间或倒序、未脱敏数据、损坏 JSON 应非零退出，错误消息不回显原文。验证中文、引号、尖括号、`</script>` 等按文本显示。两轨均验证后才以同目录临时文件替换输出，失败保留原页面并清理临时文件。
- 复用 [Test-Tools.ps1](../tests/migration/Test-Tools.ps1) 的隔离目录和合成数据，在 Windows、Linux 验证。不要把 Node 作为新脚本的依赖，浏览器行为另用既有站点或浏览器验收条件确认。

### 4.2 并入项目只迁移当前仍有效的行为

1. **先收敛证据判定。** 33～34、36～37、39～40 共 6 个文件复用 [LabEvidence.Metrics](../tests/GenericMcp.K3s.Runner/LabEvidence.cs) 和 [LabTests.cs](../tests/GenericMcp.K3s.Tests/LabTests.cs)。把现有 6 + 2 + 2 个 Node 测试中的全部参数和故障变体转为 xUnit 用例。使用包含步骤、恢复结论和指标的完整回执，检查缺字段、额外字段、错误类型、顺序及状态。M0 四个时延字段必须是 0～5000 毫秒的整数，验证边界及两种恢复结果。M1 检查重启保持和旧刷新链。M2 检查授权、续期、撤销和恢复。不得只用模拟器生成的成功样本验证自身。
2. **再收敛 HTTP、写入和审计。** 12、15、16、21、22、47、51 共 7 个文件，按表复用 [HttpContractTests.cs](../tests/GenericMcp.Delegation.Tests/HttpContractTests.cs)、刷新测试、[WriteToolExecutorTests.cs](../tests/GenericMcp.Tests/WriteToolExecutorTests.cs) 和 [WorkloadAuditTests.cs](../tests/GenericMcp.Tests/WorkloadAuditTests.cs)。直接写入只有显式夹具可用，验证取消、参数变化、重复提交、审计拒绝。聚合只读路径验证写工具不可见且不能调用。保留请求取消、超时后的可用性以及工作负载之间的隔离。
3. **最后收敛业务场景。** 18、19、23～28、48、49 共 10 个文件。将授权断言放在 [Delegation.Tests](../tests/GenericMcp.Delegation.Tests)，审批顺序和版本约束放在 [Governance.Tests](../tests/GenericMcp.Governance.Tests)，生命周期与观测样本放在 [K3s.Tests](../tests/GenericMcp.K3s.Tests)。以当前登记、批准摘要和实际投影构造期望值，同时准备独立的越权、旧版本、撤出及字段篡改反例。禁止用待测代码直接生成唯一预期。
4. 对 `governed-*.mjs`、`business-*.mjs` 和 `partner-*.mjs` 先核对共享函数、拼接次序与输入来源，按依赖组一次切换。保留的 `lifecycle-client.mjs` 也使用注入上下文。F4 模拟通过只能证明 VM 夹具可运行，无法证明外部装配已脱离旧文件。仍有消费者时推迟该组删除。
5. 以上只承接离线可验证的契约。真实网络、跨 Pod 行为、滚动连续性、长稳及性能采集不能由本地断言代替。若旧片段是仍需保留场景的唯一执行载体，先保留原文件并登记未覆盖行为，不能为达到目标数量丢失功能。本轮不扩展集群能力。

### 4.3 已直接删除的三项与判定条件

| 编号 | 删除前必须证明 | 若证据不足 |
|---|---|---|
| 10 | 当前调用方不再读取该脚本的标准输出。核对 M0 登录覆盖 PKCE、state、回调地址和换码。`soak.mjs` 的相对导入并未直接指向 `tests/p0/`，还要排除外部复制或改写 | 保留并标明依赖方，禁止把明文令牌输出接入新流程 |
| 31 | 现有 `bench.mjs` 的 read 场景可覆盖双用户数据隔离、四档并发、请求失败及清理，且无人解析旧输出。`Benchmarks.Assess` 只检查报告，不能单独作为采样覆盖证据 | 若依赖旧输出、并发失败统计或缺少装配证据，暂缓删除 |
| 53 | [WriteRegistrationTests.cs](../tests/GenericMcp.Tests/WriteRegistrationTests.cs) 及委托测试继续拒绝未批准写入和旧回执工具。显式写夹具的有效取消、重放、参数绑定及并发保护已有独立覆盖 | 若仍有有效写场景缺失，先完成对应现有项目的测试，禁止恢复旧聚合写模式 |

“直接删除”只表示无需移植该文件本身。三项均须核对受跟踪调用、文档命令、镜像复制清单、外部装配及制品使用方。无法核实的依赖记为待确认，不能仅凭 `git grep` 无结果判定安全。

### 4.4 保留项的运行边界

- **站点**继续使用 `site/package.json` 和 `site/package-lock.json`。本地要求 Node.js 22.23.4 或更高，CI 使用 Node 24。`verify.mjs` 直接加载 `dist-gateway` 中的 Pagefind 实现，和本地 `site/check.mjs` 覆盖的环境不同。
- **门户与原生客户端**保留浏览器模块、原生 OAuth 示例及其直接测试。浏览器 JS 由宿主提供静态资源，WorkBuddy 桌面程序不加载 Node 模块。SDK 客户端的容器依赖不应塞入站点 npm 清单。
- **集群相关文件**保持现有范围。17、20、29、50、52 暂缓，不添加调用方。尤其 52 号仅能证明源码存在，不能把缺失的导入视为已解决。32、35、38、41、43 的文件名、源码摘要及现有计划绑定保持不变。没有批准的真实环境时只报告离线结果。

## 5. 实施阶段与验收标准

以下为五批实施及验收顺序，阶段编号与既有 P0～P6、C0～C5 分开。每批必须同时更新清单、调用方、测试与相关文档，不能等最后一批才修复 CI。剩余数量仅用于核对路径，任何依赖未满足都应记录实际差异。

| 阶段 | 前置条件 | 实施内容 | 验收标准及预期剩余 |
|---|---|---|---|
| 第一批 · 固定基线 | 重新核对合并时的 main | 按第 3 节核对路径、动态引用、容器输入、使用方与现有反例。梳理旧文档中的操作指令 | 53 行无重复、无漏项。明确哪些只有语法检查，哪些真实执行。外部依赖不明的项标明阻塞。剩 53 |
| 第二批 · 回放转换 | 输入样本和脱敏要求确认 | 按 4.1 替换 14 号，更新原入口说明和现有测试 | 两平台在无 Node 环境生成离线页面，非法输入不覆盖已有输出。独立项目数不变。剩 52 |
| 第三批 · M0～M2 判定 | 已核对现有 Runner 和外部调用方 | 按 4.2 第 1 项并入 6 个文件，同批切换 CI | 原 10 个用例及参数分支可追踪，错误证据被拒。采集文件与计划摘要不变。剩 46 |
| 第四批 · 平台与业务契约 | 相关片段依赖已查清，已有当前版正反样本 | 先处理 7 个平台用例，再处理 10 个业务用例。按组切换 | 读写边界、隔离、撤权、回退、退出全部有可定位断言。Stage、F4、M0～M4 模拟及保留的 JS 测试不回退。依次剩 39、29 |
| 第五批 · 删除与复核 | 4.3 每项证据齐全，保留项不依赖待删路径 | 仅删 10、31、53 号，核对 26 项保留理由与全部项目、入口、锁文件 | 全部条件满足时剩 26。否则按实际未迁项列出编号、原因、差异和待验收范围，不能宣称全部切换 |

### 5.1 清单、CI 和文档同步

1. [Test-Baseline.ps1](../tests/migration/Test-Baseline.ps1) 将 `Keep` 展开的路径与 Git 实际路径逐项比较。每批删除时同步拆分 [Inventory.csv](../tests/migration/Inventory.csv) 的分组，修正过期 `Caller`，保留原 P1～P5 退役记录。若其余三个 JS/TS 文件不变，最终 `Keep` 应为 **29 个路径**，其中 `.mjs` 为 26。不要把本文的处置标签直接写入 `Stage`。
2. [Test-Retirement.ps1](../tests/migration/Test-Retirement.ps1) 只认识既有阶段且会据 `Target` 推断项目路径，原引用模式不能发现任意旧 JS 调用。复用现有检查，按本表维护已移除路径、必要替代入口及活动引用检查，区分历史清单和真实调用。禁止新增扫描工具或虚构项目来通过检查。
3. `verify` 继续执行锁定还原、编译、xUnit、业务投影、候选、现有离线测试及数据库隔离验证。`tools-windows` 继续验证单文件和桌面打包。`client-and-site` 只在对应 xUnit 生效后移除 M0～M2 三个测试路径，保留 F4、订单、M3、M4 四个行为测试及站点双路径检查。`secret-scan` 独立保留。
4. 逐批同步开发说明和使用手册。特别检查 M0～M2 文档中的旧测试命令、旧 Catalog 的 npm 调用及原回放入口。历史验收报告保留原事实和基线，不作为当前命令示例。删除文件前检查站点引用与发布清单，避免路径失效。
5. 本轮不改变 `.slnx` 布局、SDK 包、镜像、发布权限及 npm 依赖。实施时遇到尚未迁完的组，保持原调用与清单一致。已合并后发现回归，按依赖组回退源码、清单、CI 和说明，不建立双写、双跑或长期兼容开关。

## 6. 验收与交付证据

### 6.1 可重复的仓内核对

以下为复核命令，第一组只读 Git 索引。实际批次需记录提交号、阶段、处置编号、运行环境及未覆盖事项。

```powershell
git rev-parse HEAD
git ls-files -- '*.py' '*.mjs' '*.js' '*.ts' 'package.json' '*/package.json'
(git ls-files -- '*.mjs').Count
git diff --check
```

第二组在具备 SDK 和依赖的干净检出目录执行。复用现有流水线的前置条件，完整步骤以 [ci.yml](../.github/workflows/ci.yml) 为准。

```powershell
./tests/migration/Test-Baseline.ps1
./tests/migration/Test-Retirement.ps1 -RequireComplete
./tests/migration/Test-Tools.ps1
./tests/migration/Test-Deployment.ps1
dotnet restore GenericMcp.slnx --locked-mode
dotnet build GenericMcp.slnx -c Release --no-restore -warnaserror
dotnet test GenericMcp.slnx -c Release --no-build --no-restore
```

- [Test-Offline.ps1](../tests/migration/Test-Offline.ps1) 需先按 CI 准备 Release 输出和目录证据。它限制 PATH 后检查容器预检、业务候选、演练、账本与 realm，不能据此推断站点、浏览器、所有客户端或部署不需要外部依赖。
- [Test-Projection.ps1](../tests/architecture/Test-Projection.ps1) 和 [Test-Candidates.ps1](../tests/migration/Test-Candidates.ps1) 复核纯平台、批准投影、撤出及候选制品。独立业务样例沿用各自 `.slnx` 和 CI 本地包源步骤。
- 跨语言作业按批次运行仍存在的行为测试。在已安装站点依赖的环境执行 `npm --prefix site test`，再设置 `MCP_DOCS_GATEWAY=1` 重跑，核对两种路由、页面、链接和 Pagefind。离线脚本测试不触发 `publish` 或集群初始化。

### 6.2 第四、五批的实际覆盖

| 原编号 | 当前执行位置 | 离线验证的内容 |
|---|---|---|
| 12、15、53 | [WriteToolExecutorTests](../tests/GenericMcp.Tests/WriteToolExecutorTests.cs)、[AuditFailureTests](../tests/GenericMcp.Tests/AuditFailureTests.cs)、[HTTP 契约](../tests/GenericMcp.Delegation.Tests/HttpContractTests.cs) | 直接写入的两轮确认、撤权、参数绑定、取消与重放。意图记录失败时零写入，重试旧确认不能绕过检查。聚合只读和旧回执拒绝继续生效 |
| 16、21、22 | [HTTP 契约](../tests/GenericMcp.Delegation.Tests/HttpContractTests.cs)、[共用状态夹具](../tests/GenericMcp.Delegation.Tests/HttpFixture.cs)、[刷新并发](../tests/GenericMcp.Delegation.Tests/ConcurrentRefreshTests.cs) | 同主体两次登录独立退出、全部解绑、异主体绑定冲突、丢失刷新响应后重新绑定、取消或超时后恢复。使用本地回环与共享内存状态 |
| 47、51 | [读取测试](../tests/GenericMcp.Tests/GeneratedToolsTests.cs)、[只读 HTTP](../tests/GenericMcp.Tests/ReadOnlyHttpIntegrationTests.cs)、[业务授权](../tests/GenericMcp.Delegation.Tests/BusinessTests.cs)、[工作负载审计](../tests/GenericMcp.Tests/WorkloadAuditTests.cs) | 独立读取样本的行、数量与 CSV 一致。授权测试校验工具与资源、工作负载及参数绑定。两条真实网络路径的逐用户比对留待环境验收 |
| 18、19、24、26～28 | [业务授权](../tests/GenericMcp.Delegation.Tests/BusinessTests.cs)、[治理测试](../tests/GenericMcp.Governance.Tests/CandidateTests.cs)、[签发校验](../src/GenericMcp.Delegation.Host/PersonalManagement.cs) | 业务 PAT 仅保留批准项，不得扩展为直接读取或导出。签发时当前摘要为空或已过期均返回 409。核对切换前、中、回退和恢复样本、旧授权失效与独立读取保持可用 |
| 23、25 | [回执复核](../tests/GenericMcp.Integration.Runner/Receipts.cs)、[共享检查](../tools/GenericMcp.Governance/Observation.cs)、[故障样本测试](../tests/GenericMcp.K3s.Tests/BenchmarksTests.cs) | 读结果审计中断不重放，恢复后正常记录。核对两波故障、唯一取消、错误状态、第二波等待时间和两组 20 个样本的 P95。`error-200` 表示客户端记录的协议错误，离线校验不能从状态码还原响应内容 |
| 48、49 | [业务授权](../tests/GenericMcp.Delegation.Tests/BusinessTests.cs)、[生命周期测试](../tests/GenericMcp.K3s.Tests/LifecycleTests.cs) | 合作方两个工具不能交换参数或读取目标。退出后旧授权失效，其他服务仍可读取，发布序列只在中间版本加入合作方 |
| 10、31 | [M0 客户端](../tests/k3s/m0-client.mjs)、[现有并发片段](../tests/k3s/bench.mjs) | M0 已校验 PKCE、state、回调与签发方。以合成上下文运行现有 read 场景，核实双用户、四档并发、样本数、失败与串户拒绝及清理。保留的 `tests/p1/load.mjs` 是独立的 SDK 客户端 |

仓内调用核对涵盖 CI、Runner 的动态文件名、Stage 输入、F4 VM 装配、镜像构建和发布脚本。原始报告的链接固定到移除前提交。未发现仓内运行入口继续读取已删文件。`soak.mjs` 的相对导入仍依赖外部组装，已退役的 P0 脚本没有导出其所需的 `login` 函数。集群的外部适配、历史容器和手工操作不在离线结论内，未新增替代探针。

[退役检查](../tests/migration/Test-Retirement.ps1) 中的 34 个测试模块含本轮 27 个和此前已退役的 7 个。与当前文件数分别统计。检查读取 Git 索引，复核工作树时应确保新增和删除均反映在受检索引中。

### 6.3 完成定义

每个已切换文件都应能追溯到现有目标、对应正反例和实际调用方。提交说明列明删除的旧假设、保留的独立观察能力、没有执行的环境验收。只有仓内有效功能无缺口、待删除路径无活动依赖、清单及 CI 一致时，才记录为该批离线完成。真实登录、真实集群、生产发布、持续负载及恢复演练单独记录，暂不执行。
