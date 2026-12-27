# Python 和 Node.js 技术栈统一迁移到 .NET 10 技术方案

**修订稿 v2.4 · 复审基线为 [main 5b230ee](https://github.com/sugarst/Supabase-MCP/commit/5b230eedfcb7d049cf593bfddb32f68afdbe5265)。[前五批已合并](https://github.com/sugarst/Supabase-MCP/pull/16)，本次范围为第六至第八批。第九批单独决策。**

第 3 节保留 [原始 53 项基线 2b3030b](https://github.com/sugarst/Supabase-MCP/commit/2b3030bfea751f849765dcb482fede4c44d34b9c) 的编号。第 7 节逐项复核第五批后剩余的 26 个文件，第 8 节列出后四批的实施和验收要求，第 9 节规定每批的交付检查。全文按原编号引用，同名文件以完整路径区分。

## 1. 结论与边界

当前 `main` 无受 Git 跟踪的 Python 源文件，共有 5 个 .NET 10 File-based Apps，分别负责许可证、历史审查、部署初始化、文档发布编排和录制回放。业务候选、发布账本、WorkBuddy 和测试编排已进入现有 .NET 项目。下表是前五批对原始 53 个 `.mjs` 的处置结果。

| 范围 | 基线文件 | 原位改为 File-based App | 并入现有 .NET 项目 | 保留 | 直接删除 |
|---|---:|---:|---:|---:|---:|
| 站点、文档发布、门户及原生示例 | 8 | 0 | 0 | 8 | 0 |
| `tests/` 下除 `k3s/` 以外的文件 | 7 | 1 | 2 | 3 | 1 |
| `tests/k3s/` | 38 | 0 | 21 | 15 | 2 |
| **合计** | **53** | **1** | **23** | **26** | **3** |

五批在仓库内已移除 27 个 `.mjs` 路径，剩余 26 个。**保留不等于已通过运行验收**，其中包括按范围暂缓的集群夹具。原有回放脚本一换一改用 C#，工具职责和入口总数不增加。不新增 CLI、子命令、MCP 工具、独立项目、解决方案、探针或集群部署流程。以下进度只描述代码与离线检查。

| 批次 | 实施进度 | 结果 |
|---|---|---|
| 第一批 | 已核对 | 原始 53 项与 `main` 一一对应，区分静态导入、动态读入、CI 语法检查和待核实装配 |
| 第二批 | 已替换 14 号 | [Replay.cs](../tests/phase1/Replay.cs) 接替原回放，不新增工具。剩余 52 个 `.mjs` |
| 第三批 | 已并入 33～34、36～37、39～40 号 | [LabEvidence.cs](../tests/GenericMcp.K3s.Runner/LabEvidence.cs) 统一判定，[LabTests.cs](../tests/GenericMcp.K3s.Tests/LabTests.cs) 承接原 10 个用例及边界变体。剩余 46 个 `.mjs` |
| 第四批 | 已并入 17 个文件的有效断言 | 7 个平台文件、10 个业务文件并入已有项目。剩余 29 个 `.mjs` |
| 第五批 | 已删除 10、31、53 号 | 剩余 **26 个** `.mjs`，与原清单的保留项逐一对应。加上浏览器 JS 和两个 TS 文件，`Keep` 共 29 项 |
| 第六批 | 退出 29、50、52 号 | 旧实验驱动已退役。保留录制复核与窗口判定，余 23 个 |
| 第七批 | 退役 20、45、46 号 | 订单协议矩阵和错误回执进入独立示例测试，余 20 个 |
| 第八批 | 保留并改造 17 号 | 采样与传输解耦，补齐失败清理、预算及长稳窗口检查，余 **20 个** |
| 第九批 | 未实施 | 11、13 号仍用于独立 SDK 场景 |

**当前 20 个 `.mjs` 由 17 项明确依赖、1 项四档采样和 2 项独立 SDK 客户端组成。** 加上 1 个 JS 和 2 个 TS，`Keep` 共 23 项。原始 53 项中累计移除 33 项，另有 7 项更早退役的测试模块。不能把退出旧驱动的专属适配等同于重新完成真实认证、跨副本、集群告警或持续负载验收。

### 1.1 复审口径

前五批的复审口径如下。

1. 原始 53 个 `.mjs` 与 56 个 `Keep` 路径相差一个浏览器脚本和两个 TypeScript 文件。第三批切换后为 46 和 49，第五批后为 26 和 29。单文件应用只计可执行入口，业务工具总数不变。
2. 基线的三份 Node 契约测试共 10 个用例。`LabEvidence.Metrics` 还负责 M3、M4 的 `regression` 回执，二者沿用 M2 指标。采集端不变，测试须独立覆盖 M2～M4 共用分支、额外字段、缺失值、非整数时延和错误恢复状态。不能用删除测试后的通过率判断等价性。
3. 录制转换保持本地文件输入和浏览器播放。正式报告检查与渲染各自负责输入校验，前者校验业务预期，后者拒绝明显未脱敏的事件、超出浏览器计时范围的时间及非法 JSON，不上传或执行录制内容。转义不能代替发布前的人工脱敏确认。
4. 原 `Inventory.csv` 的历史调用方不能作为脚本仍被执行的证据。先检查 Git 索引、动态路径、CI、样本装配及当前指南，保留外部依赖待确认的文件。前五批沿用 P1、P5 分组登记 27 个退役路径，不扩展清单阶段枚举。

- 按 `git ls-files` 统计受跟踪路径，排除本地构建目录和依赖缓存。逐项核对源码、导入、标准输入拼接、动态文件名、构建打包、CI 及文档引用。文件扩展名不能单独证明 Node.js 是宿主依赖。
- [Inventory.csv](../tests/migration/Inventory.csv) 的 `Keep` 随工作树更新，表示当前仍在仓库中的文件。另有 1 个 `Portal/app.js`、2 个 TypeScript 文件 `site/src/content.config.ts` 和 `tests/phase1/edge/index.ts`，分别属于浏览器、Astro 和 Deno，不计入 53。只有 `site/` 仍有 npm 项目和锁文件。
- [旧版方案](https://github.com/sugarst/Supabase-MCP/blob/2b3030bfea751f849765dcb482fede4c44d34b9c/docs/Python和Node.js技术栈统一迁移到.NET10技术方案.md) 的 57 个旧源文件、Catalog 两个 npm 清单和双实现比对属于历史迁移记录。现行基线不再保留旧 Python 写入方、Node Catalog、旧桌面代理或历史包兼容路径。历史结果仅供追溯，不能替代当前契约测试。
- 以[架构清理方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)、[主解决方案](../GenericMcp.slnx)和[现行 CI](../.github/workflows/ci.yml)交叉核对。只读宿主、独立业务投影、显式写入夹具分别验收。固定订单目录、固定工具数量和旧写入口不得重新成为平台默认行为。

### 1.2 证据的强弱

| 可核对的事实 | 评审结论 |
|---|---|
| `client-and-site` 基线运行 F4、订单和 M0～M4 共 7 个 `.test.mjs` 文件，第三批后运行 F4、订单、M3、M4 共 4 个，第七批起运行 F4、M3、M4 共 3 个，另对 K3s、WorkBuddy 脚本执行 `node --check` | 前者有行为断言。后者只解析语法，不解析全部导入，也不证明外部调用正常 |
| [LabPlan.cs](../tests/GenericMcp.K3s.Runner/LabPlan.cs) 按名称拼接路径，[LabSimulation.cs](../tests/GenericMcp.K3s.Runner/LabSimulation.cs) 复核摘要，[ClusterTarget.cs](../tests/GenericMcp.K3s.Runner/ClusterTarget.cs) 读取源码交给 `/lab/check` | M0、M1、M2 使用对应客户端。M3 使用 M2 客户端和浏览器。M4 还使用 M4 客户端。不能只按静态 import 查找调用方 |
| [Stage.cs](../tests/GenericMcp.K3s.Runner/Stage.cs) 收录生命周期客户端和 `entry-contract.json`，F4 测试用 `node:vm` 执行该客户端 | 保留真实被执行的脚本及测试。JSON 契约与同名 JavaScript 辅助函数分开处理 |
| 清单的退役记录包含 `run.mjs`、`lab.py`。部分保留片段依赖外部注入的 `input`、`step` 或辅助函数 | 文件名、注释和历史文档不足以证明当前装配方式。外部镜像、手工验收及未入库脚本的依赖需在实施前单独核对 |

## 2. 已落地的 .NET 10 入口

### 2.1 已有五个 File-based Apps

使用 [global.json](../global.json) 指定的 .NET 10 SDK 基线。脚本从仓库根目录以 `dotnet run --file 路径 -- 参数` 调用，无须创建项目。部署脚本通过 `#:include ../Command.cs` 共享[进程执行逻辑](../deploy/Command.cs)，该文件没有独立入口。

| 已退役来源 | 当前入口 | 当前职责与限制 |
|---|---|---|
| `tools/licenses.py` | [Licenses.cs](../tools/scripts/Licenses.cs) | 从已还原的 NuGet 元数据与 `site/package-lock.json` 生成 CSV。只读本地输入，不自动还原，不需要运行 npm |
| `tools/review-history.py` | [ReviewHistory.cs](../tools/scripts/ReviewHistory.cs) | 默认检查 Git 索引，支持 `--history`、`--locations`、`--pattern-file`。独立 Gitleaks 作业继续运行 |
| `deploy/k3s/provision.py` | [Provision.cs](../deploy/k3s/Provision.cs) | 只接受 `--kubeconfig FILE secret` 或 `database`。拒绝轮换已有 Secret，按空库安装入口执行。已无 `storage` 操作 |
| `deploy/docs/release.py` | [Release.cs](../deploy/docs/Release.cs) | 支持 `prepare`、`watch`、`inspect` 和 `publish APPROVED_VERSION`。C# 管理候选与批准版本，站点测试和发布后 Pagefind 验证仍调用 npm、Node.js |
| `tests/phase1/replay.mjs` | [Replay.cs](../tests/phase1/Replay.cs) | 将两份已脱敏录制渲染为离线回放，调用与验收见第 4.1 节 |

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

## 4. 第一至第五批迁移设计和删除条件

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

### 4.4 第五批结束时的保留边界

- **站点**继续使用 `site/package.json` 和 `site/package-lock.json`。本地要求 Node.js 22.23.4 或更高，CI 使用 Node 24。`verify.mjs` 直接加载 `dist-gateway` 中的 Pagefind 实现，和本地 `site/check.mjs` 覆盖的环境不同。
- **门户与原生客户端**保留浏览器模块、原生 OAuth 示例及其直接测试。浏览器 JS 由宿主提供静态资源，WorkBuddy 桌面程序不加载 Node 模块。SDK 客户端的容器依赖不应塞入站点 npm 清单。
- **集群相关文件**保持现有范围。17、20、29、50、52 暂缓，不添加调用方。尤其 52 号仅能证明源码存在，不能把缺失的导入视为已解决。32、35、38、41、43 的文件名、源码摘要及现有计划绑定保持不变。没有批准的真实环境时只报告离线结果。

## 5. 第一至第五批实施与验收记录

以下为五批实施及验收顺序，阶段编号与既有 P0～P6、C0～C5 分开。每批必须同时更新清单、调用方、测试与相关文档，不能等最后一批才修复 CI。剩余数量仅用于核对路径，任何依赖未满足都应记录实际差异。

| 阶段 | 前置条件 | 实施内容 | 验收标准及预期剩余 |
|---|---|---|---|
| 第一批 · 固定基线 | 重新核对合并时的 main | 按第 3 节核对路径、动态引用、容器输入、使用方与现有反例。梳理旧文档中的操作指令 | 53 行无重复、无漏项。明确哪些只有语法检查，哪些真实执行。外部依赖不明的项标明阻塞。剩 53 |
| 第二批 · 回放转换 | 输入样本和脱敏要求确认 | 按 4.1 替换 14 号，更新原入口说明和现有测试 | 两平台在无 Node 环境生成离线页面，非法输入不覆盖已有输出。独立项目数不变。剩 52 |
| 第三批 · M0～M2 判定 | 已核对现有 Runner 和外部调用方 | 按 4.2 第 1 项并入 6 个文件，同批切换 CI | 原 10 个用例及参数分支可追踪，错误证据被拒。采集文件与计划摘要不变。剩 46 |
| 第四批 · 平台与业务契约 | 相关片段依赖已查清，已有当前版正反样本 | 先处理 7 个平台用例，再处理 10 个业务用例。按组切换 | 读写边界、隔离、撤权、回退、退出全部有可定位断言。Stage、F4、M0～M4 模拟及保留的 JS 测试不回退。依次剩 39、29 |
| 第五批 · 删除与复核 | 4.3 每项证据齐全，保留项不依赖待删路径 | 仅删 10、31、53 号，核对 26 项保留理由与全部项目、入口、锁文件 | 全部条件满足时剩 26。否则按实际未迁项列出编号、原因、差异和待验收范围，不能宣称全部切换 |

### 5.1 清单、CI 和文档同步

1. [Test-Baseline.ps1](../tests/migration/Test-Baseline.ps1) 将 `Keep` 展开的路径与 Git 实际路径逐项比较。每批删除时同步拆分 [Inventory.csv](../tests/migration/Inventory.csv) 的分组，修正过期 `Caller`，保留原 P1～P5 退役记录。第五批完成时 `Keep` 为 **29 个路径**，其中 `.mjs` 为 26。不要把本文的处置标签直接写入 `Stage`。
2. [Test-Retirement.ps1](../tests/migration/Test-Retirement.ps1) 只认识既有阶段且会据 `Target` 推断项目路径，原引用模式不能发现任意旧 JS 调用。复用现有检查，按本表维护已移除路径、必要替代入口及活动引用检查，区分历史清单和真实调用。禁止新增扫描工具或虚构项目来通过检查。
3. `verify` 继续执行锁定还原、编译、xUnit、业务投影、候选、现有离线测试及数据库隔离验证。`tools-windows` 继续验证单文件和桌面打包。`client-and-site` 只在对应 xUnit 生效后移除 M0～M2 三个测试路径，保留 F4、订单、M3、M4 四个行为测试及站点双路径检查。`secret-scan` 独立保留。
4. 逐批同步开发说明和使用手册。特别检查 M0～M2 文档中的旧测试命令、旧 Catalog 的 npm 调用及原回放入口。历史验收报告保留原事实和基线，不作为当前命令示例。删除文件前检查站点引用与发布清单，避免路径失效。
5. 本轮不改变 `.slnx` 布局、SDK 包、镜像、发布权限及 npm 依赖。实施时遇到尚未迁完的组，保持原调用与清单一致。已合并后发现回归，按依赖组回退源码、清单、CI 和说明，不建立双写、双跑或长期兼容开关。

## 6. 通用验收命令与前五批交付证据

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

仓内调用核对涵盖 CI、Runner 的动态文件名、Stage 输入、F4 VM 装配、镜像构建和发布脚本。原始报告的链接固定到移除前提交。未发现仓内运行入口继续读取已删文件。第五批曾保留 `soak.mjs`，第六批在历史驱动中查明登录函数和客户端的装配方式，见第 8.2 节。集群的外部适配、历史容器和手工操作不在离线结论内，未新增替代探针。

第五批时[退役检查](../tests/migration/Test-Retirement.ps1) 中的 34 个测试模块含前五批移除的 27 个和更早退役的 7 个。与当前文件数分别统计。检查读取 Git 索引，复核工作树时应确保新增和删除均反映在受检索引中。

### 6.3 完成定义

每个已切换文件都应能追溯到现有目标、对应正反例和实际调用方。提交说明列明删除的旧假设、保留的独立观察能力、没有执行的环境验收。只有仓内有效功能无缺口、待删除路径无活动依赖、清单及 CI 一致时，才记录为该批离线完成。真实登录、真实集群、生产发布、持续负载及恢复演练单独记录，暂不执行。

## 7. 第五批合并后剩余的 26 项

以下是 `5b230ee` 的用途和当时的候选处置。与第 3 节共用编号，不重新编号。按责任划分为站点 5 项、门户和原生 OAuth 5 项、认证采集 5 项、生命周期 2 项、订单 2 项、历史集群夹具 5 项、独立 SDK 客户端 2 项。表中 26 项在该提交均为 `Keep`。第 7.2 节描述迁移前的依赖，第 8 节列出实际去留和当前入口。

### 7.1 明确保留的 17 项

“保留”指存在需要维护的功能、执行链或直接验证对象。第六至第九批均不改这些文件的职责、入口或制品布局。

| 原编号 | 现存路径 | 调用关系及职责 | 必须保持的验证 |
|---|---|---|---|
| 01 | `site/astro.config.mjs` | Astro 构建加载 Starlight、文档路由配置和 Markdown 插件 | 根路径与 `/docs` 输出目录独立，均可构建 |
| 02 | `site/check.mjs` | `npm --prefix site test` 在构建后读取页面并加载本地 Pagefind | 导航、锚点、访问示例和中英文搜索均可用 |
| 03 | `site/src/documents.mjs` | 配置、内容加载器、Markdown 插件和本地检查共用 README 映射及路由函数 | 两种路径下的 slug 和链接一致，无重复页面 |
| 04 | `site/src/markdown.mjs` | 构建时处理相对链接、Mermaid 和访问指南中的环境地址 | 在干净检出中验证源码链接，避免本地残留目录掩盖断链 |
| 05 | `deploy/docs/verify.mjs` | `Release.cs` 发布后调用，使用指定 CA 访问网关并加载候选的 Pagefind 客户端 | 保留传播等待、线上内容比对、搜索命中与路由状态检查。离线测试不证明线上可用 |
| 06 | `src/GenericMcp.Delegation.Host/Portal/permissions.mjs` | `DeveloperPortal.cs` 提供静态文件，`app.js` 调用 `matchesCatalog` | 工具目录与授权集合完整一致，不能把部分成功当作连接正常 |
| 42 | `tests/k3s/m3-contract.test.mjs` | CI 直接导入 06 号验证门户判断 | 乱序通过，缺项、重复、额外工具、空授权和未完分页拒绝 |
| 07 | `tools/workbuddy/native.mjs` | 原生 OAuth 参考实现，44 号直接导入，43 号需要装配 `nativeLogin` | PKCE、一次性回调、取消、串行续期和退出，独立于正式 .NET 桌面程序 |
| 08 | `tools/workbuddy/oauth.mjs` | 07、44 号导入 `discover`，发现资源和授权服务器元数据 | 保留受信资源、签发方、端点及授权范围约束 |
| 44 | `tests/k3s/m4-contract.test.mjs` | CI 用模拟请求直接测试 07、08 号 | 错误回调和取消后不能换码，刷新响应丢失后不能复用旧凭据 |
| 32 | `tests/k3s/m0-client.mjs` | M0 采集登录、身份绑定、行级隔离、数据会话撤销和账号停用结果 | 维持身份源区分、拒绝时延和恢复后旧会话判定 |
| 35 | `tests/k3s/m1-client.mjs` | M1 采集身份变更、冻结解冻、租户隔离和重新验证结果 | 与 Runner 的重启和撤权检查配合，旧授权不得恢复可用 |
| 38 | `tests/k3s/m2-client.mjs` | M2 主流程及 M3、M4 回归共用的 PAT 客户端 | 保留最小授权、过期、续期、撤销和副本重启观察 |
| 41 | `tests/k3s/m3-browser.mjs` | M3、M4 通过 Playwright 驱动 Chromium 操作门户 | Cookie、CSRF、PAT 管理和登出边界需浏览器验收 |
| 43 | `tests/k3s/m4-client.mjs` | M4 调用原生参考实现及共享辅助函数，执行本地回环回调 | 保留发现、授权范围、受众与回调校验。独立验证外部装配 |
| 30 | `tests/k3s/lifecycle-client.mjs` | `Stage.cs` 收录的源码输入，依赖注入的业务上下文 | 保持生命周期、权限变化、并发隔离及故障恢复的输入和摘要 |
| 09 | `tests/f4/tool-units.test.mjs` | CI 通过 `node:vm` 加载 30 号实际源码 | 独立反例能识别假成功、跨工具影响及恢复错误 |

前五批移除的是 M0～M2 的重复判定。现有计划仍按 `M0 → 32`、`M1 → 35`、`M2 → 38`、`M3 → 38、41`、`M4 → 38、43、41` 读取客户端。计划绑定单个文件的摘要，执行时把源码交给客户端容器的 `/lab/check`。离线模拟能验证文件、次序和摘要，不能证明容器内的辅助函数、浏览器或第三方依赖已正确装配。

### 7.2 逐项评估的 9 项

| 原编号 | 现存路径 | 当前实际用途及依赖 | 建议及条件不满足时的处理 |
|---|---|---|---|
| 29 | `tests/k3s/inspector.mjs` | 读取标准输入，在本进程映射实验服务域名、设置 CA 并加载 `artifacts/p2lab/inspector` 下的官方 CLI | 第六批核实旧隧道流程。仍要求 CLI 互操作且无其他执行路径时保留 |
| 50 | `tests/k3s/probe.mjs` | 依赖注入的 `input`、`send`、`assert`，把初始化失败或恢复事件送到临时告警接收端 | 第六批核实告警实验是否退出。仍需真实告警验证时保留 |
| 52 | `tests/k3s/soak.mjs` | 双用户长稳、续期、重新登录和分窗输出。仓内缺少同目录 `login.mjs`，20 号也没有导出它要求的函数 | 第六批优先核查外部拼接和窗口数据来源。未接通不代表可以删 |
| 20 | `tests/k3s/client.mjs` | 定义传输辅助函数并直接执行旧投影、双用户读、CSV、拒绝与解绑用例，依赖注入的 `verifyOrders` | 第七批拆分有效断言并核实辅助函数消费者。仍被采样方使用时延后 |
| 45 | `tests/k3s/order-contract.mjs` | `verifyOrders` 执行八次订单调用，检查结果、字段差异和追踪标识 | 第七批并入现有订单示例测试。20 号或外部客户端仍需该函数时保留 |
| 46 | `tests/k3s/order-contract.test.mjs` | CI 导入 45 号，用分别忽略金额、状态的两个错误实现检验断言有效性 | 第七批在等价反例生效后随 45 号一起退役，不能提前删除 CI 路径 |
| 17 | `tests/k3s/bench.mjs` | 通过注入的客户端执行直连、网关读和订单采样，输出首调与分位数。第五批移除旧短压测的依据之一 | 第八批复核实际采样来源。若仍是唯一采样实现则保留 |
| 13 | `tests/phase1/client.mjs` | Inspector 容器中的官方 TypeScript SDK 客户端，验证身份隔离、工具、CSV、Storage、Edge 与显式写入 | 第九批默认精简保留。单独判断第一阶段互操作是否仍需执行 |
| 11 | `tests/p1/load.mjs` | 官方 TypeScript SDK 直连、网关及订单观察，含故障、恢复、回退与三档并发 | 第九批默认精简保留。与已删除的 `tests/k3s/load.mjs` 分开判断 |

当前 CI 直接运行 09、42、44、46 号测试，46 号会执行 45 号。CI 对 `tests/k3s/*.mjs` 和 `tools/workbuddy/*.mjs` 另做语法检查，不能发现 52 号的缺失模块或未导出函数。11、13 号不在该语法检查范围内。对 17、20、29、50、52 号，仓内未核实完整的集群启动链，仍需查清镜像、标准输入拼接、手工流程及制品消费者。

## 8. 第六至第九批实施方案

### 8.1 顺序、依赖与数量

先按文件确认哪些功能仍需交付，再决定去留。每个退役项须满足以下两种情形之一，并确认没有遗留调用方。

- **场景退出**。现行需求、发布手册和使用方均确认不再要求该能力，记录退出的场景、依据和影响。
- **现有能力接替**。指出现有执行位置，核对同一输入、观察点、输出及失败行为。仅有报告读取、模拟样本或语法通过不足以替代真实采集。无法核实的项继续保留并注明缺口。

| 批次 | 处置对象（原编号） | 移除数 | 剩余 `.mjs` | `Keep` 总数 | `tests/` 下累计退役 `.mjs` |
|---|---|---:|---:|---:|---:|
| 复审基线 | 前五批已完成 | — | 26 | 29 | 34 |
| 第六批 | 29、50、52，历史实验入口 | 3 | 23 | 26 | 37 |
| 第七批 | 20、45、46，旧读流程及订单契约 | 3 | 20 | 23 | 40 |
| 第八批 | 17，保留采样，收紧报告判定 | 0 | 20 | 23 | 40 |
| 第九批（可选） | 11、13，分别评估两种 SDK 场景 | 0～2 | 20、19 或 18 | 23、22 或 21 | 40、41 或 42 |

前八批按实际文件统计，第九批仅为推算。若本轮实际累计删除 `d` 个路径，则三列分别为 `26 - d`、`29 - d`、`34 + d`，前提是其他 JS、TS 和历史清单不变。**只精简内容不减计数。** 已保留的路径须说明原因，不能将待核实项计入已删除。

第六批确认 52 号依赖旧驱动从 20 号提取的辅助函数。第七批将 45、46 号的订单契约和反例迁入示例，退出依赖旧装配的 20 号。17 号与 20 号的解耦必须随同交付。11 号仍提供独立 SDK 观察。

### 8.2 第六批 · 清理历史告警、长稳和 Inspector 适配

**复审依据**。已退役的 [lab.py](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/k3s/lab.py#L1230-L1236) 将 10 号改写为可导入的登录函数，截取 20 号前缀并追加导出，再把三份源码挂到临时容器。[旧压测装配](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/k3s/lab.py#L397-L418) 同样截取前缀、替换直连地址并补入报告元数据。不能凭原文件没有导出来否定历史依赖。现行计划按第 7.1 节显式传入采集源码，不再支持旧驱动的字符串改写、临时告警接收端、旧登录夹具和本地隧道装配。保留录制验证、独立 SDK 和窗口判定，不能据此声称已重新完成真实 CLI、告警及长稳采集。

**前置条件**

1. 逐项核对 29、50、52 号的镜像复制清单、运行命令、标准输入片段、历史验收手册和输出读取方。记录最后可核实的调用位置、当前使用方及保留要求，无法确认的外部流程列为待核实。
2. 分清 29 号的真实 CLI、13 号的 SDK 调用和 [ContainerLab.Phase1](../tests/GenericMcp.Integration.Runner/ContainerLab.cs) 的录制复核。三者的执行对象和输入不同。核对 52 号的结果是否仍送入既有 `window` 命令。

**实施内容和逐项验收**

| 原编号 | 实施内容 | 通过条件 |
|---|---|---|
| 29 | 核对 `artifacts/p2lab/inspector`、本地隧道、服务名和 CA 输入。只在旧验收退出或已有同等 CLI 执行路径时移除适配及现行调用说明 | 所有保留的 Inspector 流程均有明确入口和输入来源。仍需实测时须保留 TLS 校验和失败退出。已有录制和回放验证不受影响 |
| 50 | 核对告警接收端、`input.test`、注入的请求上下文和事件消费者。实验退出后只清理对应片段及失效说明，不增设探针或接收服务 | 若告警仍需交付，须有证据覆盖空体 503 对应 `firing`、初始化成功对应 `resolved`、接收端非 204 时失败。缺少覆盖则留存 |
| 52 | 查明 `./login.mjs` 的来源、`./client.mjs` 的导出或拼接方式，以及 `WINDOW`、`PASS`、`FAIL` 消费方。不要恢复已淘汰的 10 号令牌导出脚本 | 长稳退出或已有采样方覆盖双用户隔离、续期、重新登录和清理后才可删除。保留 `window` 的基线加六窗、累计至少 1800 秒、至少两次续期及异常样本拒绝测试 |

**批次验收**。29、50、52 号随历史实验装配退出。复跑 [BenchmarksTests.cs](../tests/GenericMcp.K3s.Tests/BenchmarksTests.cs) 和既有录制验证，保留 13、17 号。`Window` 只接受 6 条 `WINDOW`（基线及 5 个中间窗口）和 1 条 `PASS`（最后窗口），拒绝额外记录、缺失终态或 `FAIL`。验证历史输入不能证明新环境的重新登录和清理。

### 8.3 第七批 · 将订单判定并入示例并清理旧客户端

**前置条件**

- 核实 20 号中 `send`、`rpc`、`tool` 与顶层用例的实际拼接边界。17、50 号引用同名辅助函数，但没有直接导入 20 号。52 号显式导入却缺少对应导出。不能仅凭同名推断实际来源，也不能只查静态导入。
- 确认 20 号的 `TRACE` 输出、45 号的 `verifyOrders` 和外部订单客户端是否仍被消费。若仍需要独立 JavaScript 客户端在网关上执行八组调用，应保留对应执行代码及其测试。
- 按现有 CI 构建本地包并还原 [OrderMcp.slnx](../samples/OrderMcp/OrderMcp.slnx)。主解决方案不包含独立示例，不能只运行 `GenericMcp.slnx`。

**实施内容**

1. 在 [OrderCheckTests.cs](../samples/OrderMcp/OrderMcp.Tests/OrderCheckTests.cs) 复用金额、状态、双字段差异及不可见结果的领域测试。在 [CatalogTests.cs](../samples/OrderMcp/OrderMcp.Tests/CatalogTests.cs) 复用回环 MCP 客户端和受控后端，补齐协议返回的字段顺序和追踪标识检查。现有单次成功快照已检查标识格式，八次调用的唯一性仍须单独验证。检查应发生在快照把标识替换为占位符之前，不改变发布用快照。
2. 按 45 号建立独立期望。双字段均匹配、仅金额不同、仅状态不同、两者均不同共四例，只有金额、只有状态各一例，他人订单与不存在订单各一例。逐例断言 `result`、`checked`、`differences` 的准确内容与顺序。后两例都应返回 `not_found_or_not_visible` 和两个空数组。八个 `traceId` 均为 32 位小写十六进制且互不重复。
3. 将 46 号的两个反例迁入同一测试项目。对声称已检查两项、实际忽略金额或忽略状态的返回分别断言失败，另覆盖重复标识、缺失字段及错误差异集合。用独立构造的结果驱动校验，防止预期值直接来自待测实现。
4. 将 20 号的双用户行与 CSV 隔离、未授权工具拒绝、解绑后拒绝分别映射至已有 [读取测试](../tests/GenericMcp.Tests/GeneratedToolsTests.cs)、[HTTP 契约测试](../tests/GenericMcp.Delegation.Tests/HttpContractTests.cs)和[业务授权测试](../tests/GenericMcp.Delegation.Tests/BusinessTests.cs)，缺失的有效断言在对应项目补齐。区分示例本地 `check_order` 与网关 `order__check_order`，固定七读只适用于已批准的订单投影。

**批次验收**。20、45、46 号已移除。独立示例在回环 MCP 协议上验证八组结果、每次一次下游查询和追踪标识，另以五个错误回执验证断言。CI 在本地包源还原后单独运行该示例。快照与批准投影应保持不变。受控后端返回不可见只验证协议结果，跨租户行级隔离和网关审计仍须在真实环境另验。

### 8.4 第八批 · 核对压力采样来源与报告判定

**本批决策**。仓内缺少等价的四档采样方。保留 17 号，将采样函数与传输隔离，复用现有 F4 测试验证注入的客户端、清理和输出契约。不得恢复旧脚本拼接、硬编码环境地址或增加客户端命令。同步收紧已有 `gate` 与 `window` 入口的异常输入检查，防止只取前七条记录掩盖后续失败。第六、七批退出六项后应保留 20 个 `.mjs`，后续数量以实际依赖为准。

**前置条件**。核对旧 `input.steps`、辅助函数和元数据注入位置。保留 17 号的双用户读取、并发、失败和清理能力。现行 `sample({mode, batch, namespace, users, rounds}, {open, call, close})` 由调用方提供会话、调用及回收方法。仓内 F4 测试注入受控实现。真实调用方还需提供认证会话，并将同一次运行的三份结果分别保存到 `gate` 输入目录。

**实施内容**

1. 对照 17 号、11 号和 [Benchmarks.cs](../tests/GenericMcp.K3s.Runner/Benchmarks.cs) 的输入输出。保留 [Program.cs](../tests/GenericMcp.K3s.Runner/Program.cs) 现有 `gate` 与 `window` 的职责边界。只在现有项目中补齐缺失的报告断言，不把采样搬进报告解析器。
2. 分开核对采样、报告组装和预算判断。若仍需真实压测且没有既有同等采样方，保留 17 号及必要依赖，记录未接通的环节。只有对应场景退出或已有采样方实际覆盖时才移除 17 号，不能在本批新增负载发生器。

| 对象 | 源码中的行为 | 实施时需要验证 |
|---|---|---|
| 17 号采样 | `direct`、`read`、`order` 分开执行，固定 1、4、8、16 并发，每档正式采样 4～6 轮，返回 `mode/batch/namespace/first/report` | 双用户读取不串户，订单仅选试点用户。首调与预热不计入分位数。失败后等待同批任务结束，尝试关闭全部已打开的会话，调用或清理失败均不返回成功报告 |
| 11 号 SDK 观察 | 默认使用 `direct/gateway/order` 和 1、4、8 三档，输出扁平样本数组，另有故障、恢复和回退分支 | 不具备 16 并发和相同报告结构，不能直接作为 17 号替代，也不能拼凑不同批次样本 |
| `gate` 的 `Assess` | 读取 `direct.json`、`read.json`、`order.json`，核对三种模式、同一非空批次及相同命名空间 | 并发依次为 1、4、8、16，各档样本数至少为并发数的 4 倍，三份报告同档数量一致。分位数为有限值且 `0 < P50 ≤ P95 ≤ P99` |
| `window` 的 `Window` | 独立消费长稳文本记录，检查基线及六个连续窗口 | 复用第六批长稳反例。未提供长稳输入时不能推断已有性能结论 |

**批次验收**。以现有 `BenchmarksTests` 验证预算边界。网关读 P95 不超过 500 毫秒，网关读与直连的 P95 差不超过 300 毫秒，订单 P95 不超过 2000 毫秒。等于阈值可通过，任一超限须使 `gate` 失败。错批次、错命名空间、缺档、样本数不一致、分位倒序或非有限值均应拒绝。保留的采样链须能追溯到实际输入和组装方，合成样本只证明报告校验。未核实采样替代时不得把 19 项记为已达成。

### 8.5 第九批 · 精简官方 TypeScript SDK 场景（可选）

**前置条件**。逐项确认是否仍要求官方 TypeScript SDK 与 .NET 服务互操作，核对客户端容器、SDK 依赖、请求地址、输入、输出消费者和可用的隔离夹具。第六批对 Inspector CLI 的结论不能代替本批判断。第八批若仍依赖 11 号提供独立观察，先保留 11 号。默认保留两项，不把 SDK 引入站点 npm 清单。

| 原编号 | 实施内容 | 保留时的验收标准 |
|---|---|---|
| 13 | 将通用 SDK 行为与第一阶段特定订单、SQL、Storage、Edge 和写入前提分开。只裁剪已经退出的场景，保留当前有效的跨语言验证 | 匿名和错误签发方被拒，两个用户的行与 CSV 不互见。写入只在显式夹具验证取消、确认及重放拒绝。不得为旧测试恢复纯平台默认订单或写权限 |
| 11 | 核对旧 `/pilot/mcp` 和直连、回退服务名的适用环境。区分 SDK 调用行为与压测统计，仅在现有夹具中精简重复观察 | 同一用户的直连和网关读结果正确。订单故障时订单调用失败且通用读取可用，恢复后订单可用，回退目录不暴露写工具。负载与故障分支分别验收 |

**批次验收**。逐项给出“保留并精简”“场景退出”或“已有同类 SDK 路径承接”的结论。移除前核实当前仍需的行为在同类客户端上有覆盖，或已明确取消该项互操作要求。C# 自测、回放 HTML、Inspector 历史录制及 Node 语法检查均不足以证明 SDK 互操作。若缺少运行环境，保留对应源码并标记待验。不得只因旧地址失效而推断整项能力已退出。按第八批结果，两项都保留时剩 20 项，只退出一项剩 19 项，两项均退出剩 18 项。

## 9. 后四批共用的交付检查

### 9.1 清单和退役检查

1. **按完整路径登记。** 对照 `git ls-files`、第 7 节和 [Inventory.csv](../tests/migration/Inventory.csv)，逐项拆分 `Keep`。已删除项沿用原有 P5 退役分组，保留既有历史项。仅精简内容的文件仍在 `Keep`，同步修正 `Caller` 和用途。第六至第九批是实施顺序，不扩展 `Stage` 枚举。
2. **校准现有检查。** [Test-Retirement.ps1](../tests/migration/Test-Retirement.ps1) 固定核对 40 个已退役测试模块。对 [OrderMcp.Tests](../samples/OrderMcp/OrderMcp.Tests/OrderMcp.Tests.csproj) 核对真实项目路径，仅对 29、50、52 号允许 `Target=Retired`，仍检查源文件和活动引用。后续删除须同时更新独立期望值。
3. **验证同名路径。** 删除 20 号时须能检出 `tests/k3s/client.mjs` 及同目录 `./client.mjs`，同时放行保留的 `tests/phase1/client.mjs`。11 号与已退役的 31 号也要分别判断。覆盖相对导入、跨目录引用和路径分隔符，核对动态拼接、函数注入和镜像输入。不得以忽略整个目录或放宽规则消除误报。
4. **同步调用方。** 保留 `verify`、`client-and-site`、`tools-windows` 和 `secret-scan` 四个作业。第七批仅移除 46 号的测试命令，由独立订单示例测试验证协议。保留 F4、M3、M4 行为测试及其余脚本语法检查。

### 9.2 分批验证入口

下表使用现有入口。执行前按 CI 准备对应 SDK、项目输出、本地包源和隔离输入。没有适用输入时记录未执行项，禁止用历史成功记录填补缺口。

| 范围 | 现有入口 | 结果判定 |
|---|---|---|
| 第六批 | `GenericMcp.Integration.Runner` 的 `phase1 DIR`、`Test-Tools.ps1` 及 `BenchmarksTests.SixContinuousWindowsExcludeWarmup` | 录制复核、离线页面与长稳窗口分别报告，缺窗和失败记录应被拒绝 |
| 第七批 | 依照 [Restore-Order.ps1](../tests/phase2/Restore-Order.ps1) 使用 CI 本地包源，再运行 `dotnet test samples/OrderMcp/OrderMcp.slnx -c Release --no-restore` 和主解决方案回归 | 八组协议结果及五组错误回执可定位，示例快照和批准投影无意外变化 |
| 第八批 | `BenchmarksTests.EnforcesEveryBudget`、`RefusesMismatchedSamples` 和已有报告的 `gate DIR` | 正常样本通过，超预算和无效报告失败，保留与已退出的采样能力可区分 |
| 第九批 | 现有隔离环境中的官方 SDK 客户端及相应验收记录 | 分开登记直连、网关、异常和恢复结果。站点的 npm 测试不计入 SDK 验收 |
| 全批次 | `node --test tests/f4/tool-units.test.mjs tests/k3s/m3-contract.test.mjs tests/k3s/m4-contract.test.mjs` | 3 个文件共 29 项。原 22 项加上 3 种采样模式和 4 项失败清理测试。迁出的订单反例在示例测试中单独复核 |

### 9.3 文档、复核与回退

- **引用同步。** 第七批检查[第二阶段增强验收](第二阶段增强-功能闭环验收.md)对 20、45 号的链接，第八批检查本方案第 6.2 节对 17 号的链接，第九批检查[写操作确认流程](MRTR-写操作确认流程.md)对 13 号的链接。历史事实固定到文件仍存在的完整提交号，当前操作指南只引用有效入口。退役时同步复查其他文档、发布清单和示例命令。
- **离线复核。** 每批按第 6.1 节复跑清单、退役和适用的回归测试。第七批须额外验证 `samples/OrderMcp/OrderMcp.slnx`。在仅包含拟交付 Git 文件的干净检出中安装站点锁定依赖，按根路径及网关路径各构建一次，复查源码链接、站内链接、锚点和搜索。前五批曾因本地残留 `tests/p0` 目录掩盖断链，不能只在长期工作目录验收。
- **变更控制。** 保持 5 个现有 File-based Apps、现有项目和 `.slnx` 布局，MCP NuGet 仍精确锁定 `[2.5.0]`。不增加脚本入口、工具、子命令、独立项目、探针或集群流程，不恢复 Python 和旧版兼容分支。
- **结果记录。** 在现有方案或 PR 中按原编号记录基线提交、实际调用方、保留或退役依据、接替位置、正反例结果、未验范围和实际数量。依赖未核实的项维持原状，明确列出受影响的后续项。真实认证、外部装配、集群、发布、长稳和性能须单独验收。
- **回退条件。** 若出现调用方断链、跨语言覆盖丢失、采样来源缺失、审批输入漂移或干净构建失败，应停止该组删除。合并后才发现问题时，按依赖关系一起还原对应源码、清单、测试、CI 和文档，复跑相同检查，不引入双实现或长期兼容开关。
