# Python 和 Node.js 技术栈统一迁移到 .NET 10 技术方案

**修订稿 v1.3 · P0、P1 已交付，P2～P5 已扩展离线验证，P6 在真实验收前保留兼容入口**

适用对象为平台、工具链、测试、发布与文档站点维护团队。盘点基线为 [main 92ad0c9](https://github.com/sugarst/Supabase-MCP/commit/92ad0c9a639b6864897c206cb26cbef5abb40bdb)（PR #13）。基线描述迁移前的仓库。以第 4 节的逐项验收结果判定能否退役旧工具，已落地的入口、证据与缺口见第 6、7 节。

## 1. 决策摘要

优先解决两个问题。维护人员能用现有 .NET 10 SDK 运行日常工具，WorkBuddy 用户能在没有 Node.js、npm 和 .NET SDK 的 Windows 机器上完成接入。随后将目录编译、发布状态管理和测试编排迁到可独立构建、测试和发布的 .NET 项目。

| 场景 | 选型 | 完成后谁需要安装什么 |
|---|---|---|
| 许可证、Git 历史检查、K3s 初始化、文档发布编排 | 4 个 .NET 10 File-based Apps | 维护机需要 .NET 10 SDK 和各操作所需的外部工具 |
| WorkBuddy 本地代理 | 独立 ASP.NET Core CLI，按目标平台自包含发布 | 终端用户使用发布包、浏览器及受信系统证书。直接启动无需 PowerShell |
| Catalog、业务发布账本 | 各自独立的 .NET 10 CLI，分别管理依赖、权限和制品 | 构建机使用 SDK，受控执行环境使用已批准的工具制品 |
| 测试编排与治理断言 | 独立测试驱动程序和 xUnit 项目 | 常规测试使用 SDK，隔离验收按场景额外准备集群、浏览器或 Node 客户端 |
| 站点、浏览器端、Edge 示例、独立协议客户端 | 保留现有技术栈 | Node.js 仅用于站点构建与校验、指定测试和示例。线上文档仍由 Nginx 提供静态文件 |

**范围边界**。目标是移除仓库自有工具对 Python 的直接依赖，并缩小 Node.js 的使用范围。MCP 宿主、业务 SDK、模板、对外协议、数据库架构和已批准的发布记录不因迁移改变。无需为已有的 PAT 直连方式安装 WorkBuddy 代理。外部工具或基础镜像内部的间接依赖单独记录。

### 1.1 基线和验收口径

按 `git ls-files` 统计，当前有 31 个 `.py`、79 个 `.mjs`、1 个 `.js` 和 2 个 `.ts` 文件。Python 中 26 个在 `tests`，其中 15 个在 `tests/k3s`。`.mjs` 包含测试、公共模块以及浏览器脚本，不能把扩展名数量当作可执行入口数量。

[当前 CI](../.github/workflows/ci.yml) 的 `verify` 在 Ubuntu 24.04 安装 .NET 10.0.x 和 Node.js 24，直接调用 `python3`。它既执行单元测试，也做语法检查、生成物对比、模板与独立业务仓验证、PostgreSQL 验证和站点双路径测试。**CI 通过只覆盖实际执行的场景**，其中 `py_compile`、`node --check` 均不代表已通过真实 K3s 或桌面登录验收。

前期在仓库外使用 SDK 10.0.405、运行时 10.0.16 做过一次临时验证。单个 C# 文件读取本地已还原的依赖元数据，生成 367 条 npm 和 103 条 NuGet 记录，共 18,138 字节，与 [third-party.csv](../third-party.csv) 逐字节一致。该结果只覆盖当时的输入，仓库内验证见第 6 节。依赖有意变更后，行数和字节数随批准的清单更新。

### 1.2 复审修订与首期交付边界

- **SDK 选择**。根目录的 SDK 约束影响所有子目录和从仓库启动的命令。与现有容器 SDK 对齐，验证 .NET 10 与 11 并存时仍使用 10。根目录配置不会自动复制到容器和独立模板，保留它们各自的版本策略。
- **依赖输入**。基线有 21 个纳入范围的 C# 项目和 21 个对应锁文件。旧工具仅遍历已有锁文件，漏掉一个只有重复依赖的项目时 CSV 可能不变。新入口按项目检查锁文件、还原结果和 nuspec，保留五个扫描目录及两份 npm 锁。`templates/packages.lock.json` 当前没有包，后续若引入依赖必须显式调整范围。基线 103 组 NuGet 记录中，78 组声明 MIT，另有 1 组使用 MIT URL。
- **Git 语义**。默认检查整个索引里的文件快照，覆盖未修改的已跟踪文件，不读取未暂存内容。历史模式要求完整克隆，遍历所有本地引用可达对象。合成样本只比较脱敏汇总、位置和退出码，不在公共 CI 输出真实历史。保留 Gitleaks 独立检查。
- **阶段依赖**。P0 先冻结全部脚本归属、调用方、成功与失败场景，自动执行 P1 的样本。集群、发布、桌面和浏览器证据按各阶段的环境收集，不在 P0 提前执行写操作。后续阶段切换前必须补齐各自的实测基线。
- **退出条件**。P1 交付新入口和 CI 对比，保留 Python 原实现作为过渡期参照。只有在原始输入相同且有效时才要求字节一致。新增的缺失输入拒绝属于有意收紧，在样本中单独标明。首期不删除 Python 依赖，也不变更 Node 运行边界。

## 2. 迁移清单

表内文件名相对于所列目录，省略扩展名的同组条目使用该行标注的扩展名。每个脚本只指定一个最终归属。迁移过渡期可以同时保留旧实现和新实现。

### 2.1 采用 File-based Apps 的 4 个入口

| 现有入口 | .NET 入口 | 保留的行为与边界 |
|---|---|---|
| [tools/licenses.py](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/tools/licenses.py) | `tools/scripts/Licenses.cs` | 离线读取还原结果和 npm 锁文件，排序、去重，向标准输出写 CSV。不得在工具内部自动还原 |
| [tools/review-history.py](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/tools/review-history.py) | `tools/scripts/ReviewHistory.cs` | 保留默认完整索引检查、`--history`、`--locations`、`--pattern-file`、脱敏汇总及退出码。CI 的独立 Gitleaks 作业继续保留 |
| [deploy/k3s/provision.py](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/deploy/k3s/provision.py) | `deploy/k3s/Provision.cs` | 保留 `--kubeconfig` 和 `secret / database / storage` 三个显式操作。沿用 kubectl、容器内 psql、原 SQL 和执行顺序 |
| [deploy/docs/release.py](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/deploy/docs/release.py) | `deploy/docs/Release.cs` | 保留 `prepare / watch / publish <approved_version>`。编排现有站点构建、OCI 制品校验、审批和发布验证，保留 npm 与 Node.js 调用 |

选择标准为单一入口、输入输出明确、主要使用 .NET 基础类库、无需独立分发或共享持久状态。`Release.cs` 的 `watch` 只服务于本地预览。若需要引入共享发布引擎、多文件状态机或第三方 OCI 客户端，先转为独立 `GenericMcp.Docs.Release` 项目并补充测试，再继续 P2。不得为了维持单文件形式而复制复杂公共代码。

### 2.2 采用独立项目的工具和 Python 测试

所有新增正式项目使用 `net10.0`，按目录加入 [GenericMcp.slnx](../GenericMcp.slnx)。独立项目指拥有自己的 `.csproj` 和测试边界，可单独构建或调用。无需拆分 Git 仓库。解决方案只使用 `.slnx`，保留两个业务示例及模板的独立解决方案。

| 独立项目 | 来源和职责 | 交付形式 |
|---|---|---|
| `tools/GenericMcp.WorkBuddy` | `tools/workbuddy/Start-WorkBuddy.ps1` 中的登录流程、`discover.mjs`、`relay.mjs` 和 `oauth.mjs` 的桌面逻辑 | Kestrel 回环代理，首批 `win-x64` 自包含发布。保留可选的薄 PowerShell 启动入口 |
| `tools/GenericMcp.Catalog` | 同目录中的 13 个非测试模块，覆盖采集、模式校验、基线、清单编译、业务组合、交付、隔离、渲染和演练 | CLI 与可单测的内部模块。与原 npm 包短期同目录共存，排除 `node_modules` 和临时产物 |
| `tools/GenericMcp.Release` | [business_release.py](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/tools/business_release.py) 的请求协议、计划、审批和 SQLite 账本 | 受控 CLI，独立于 Catalog，不引用业务程序集，不持有集群或仓库发布凭据 |
| `tools/GenericMcp.Governance` | 共享严格 JSON、摘要、B15 容量和现场观测校验，供 Catalog、Release 及验收程序使用 | 类库，不提供新的运维命令 |
| `tests/GenericMcp.Integration.Runner` | `tests/p0/{prepare,cluster,boundary,routes,sentinels}.py`、`tests/phase1/run.mjs`、`tests/phase2/{rehearse_implementations,verify_governed}.py` | 分子命令提供环境准备、容器编排、无集群演练和回执复核。将有副作用的操作与默认测试分开 |
| `tests/GenericMcp.K3s.Runner` | `tests/k3s` 下的 `lab.py`、`m0.py` 至 `m4.py`、`business_policy.py`、`business_rollout.py`、`governed.py`、`partner.py`、`lifecycle.py`、`lifecycle_contract.py`、`lifecycle_run.py`、`lifecycle_concurrency.py` | 14 个 Python 模块按实验环境、认证、业务治理和生命周期分组，提供显式调用的隔离验收程序 |
| `tests/GenericMcp.Governance.Tests` | `tests/governance/{test_business_release,test_platform,test_release,test_tool_units}.py`，以及 Catalog 的 `catalog.test.mjs`、`business.test.mjs`、`delivery.test.mjs`、`partners.test.mjs` | xUnit，验证平台边界、目录产物、交付、账本状态和发布约束 |
| `tests/GenericMcp.K3s.Tests` | `tests/k3s/test_lifecycle.py` 和第 2.3 节列出的本地判定逻辑测试 | xUnit，使用离线样本验证输入、契约和证据，默认不连接集群 |
| `tests/GenericMcp.WorkBuddy.Tests` | `tests/k3s/workbuddy.test.mjs` 的代理行为及 M4 桌面接入断言 | xUnit，使用模拟上游和真实回环 HTTP。保留独立的跨语言 M4 测试 |

现有 `GenericMcp.Generator`、`GenericMcp.Business.Cli` 分工不变。平台宿主、业务包和模板不得反向引用上述工具或测试项目。只有需要复用的纯逻辑才提取内部类库，工具制品不随业务 SDK 打包。

### 2.3 Node.js、浏览器及 Edge 模块的去留

| 路径或模块组 | 最终决定 | 理由及替换关系 |
|---|---|---|
| `site/astro.config.mjs`、`site/check.mjs`、`site/src/{documents,markdown}.mjs`、`site/src/content.config.ts`、`deploy/docs/verify.mjs` | 保留 Node.js / npm | Astro、Starlight、Markdown 路由、Pagefind 和部署后的实际搜索校验需一起验证。保留 `site/package-lock.json` 和 CI 的 Node 24 |
| `src/GenericMcp.Delegation.Host/Portal/{app.js,permissions.mjs}` | 保留浏览器 JavaScript | 门户由现有宿主提供。Node 只参与本地语法和模块测试，宿主镜像不安装 Node |
| `tests/phase1/edge/index.ts` | 保留 Deno | 使用 `Deno.serve` 的 Edge 互操作样例，独立于 npm 工具链 |
| `tools/workbuddy/{native,oauth}.mjs` | 保留为原生客户端示例和 M4 测试依赖 | 仍供 `m4.py` 的后继驱动和 `m4-contract.test.mjs` 使用。新桌面程序不加载这些文件。旧包退役后移除仅服务于旧桌面流程的 `relay.mjs`、`discover.mjs` |
| `tests/phase1/{client,replay}.mjs`、`tests/p0/login.mjs`、`tests/p1/{load,write}.mjs`、`tests/phase2/write.mjs`、`tests/f4/tool-units.test.mjs` | 保留 Node.js | 跨语言客户端、写入、回放、负载和工具级隔离探针。`phase1/run.mjs` 的编排迁入 Integration.Runner |
| `tests/k3s` 中的 `gate.mjs`、`gate.test.mjs`、`window.mjs`、`realm.mjs`、`governed-release.mjs` | 迁往 K3s.Runner 和 K3s.Tests | 仅承担结果判定、配置生成或合成发布演练。`governed-release.mjs` 直接导入 Catalog，必须在移除旧 Catalog 前完成迁移 |
| `tests/k3s/workbuddy.test.mjs` | 迁往 WorkBuddy.Tests | 在兼容期继续验证旧代理。新测试以真实 HTTP 行为代替导入 `createBridge` |
| `tests/k3s` 中其余 38 个 `.mjs` | 保留 Node.js | 下表给出允许保留的用途，按具体文件维护清单 |

`tests/k3s` 保留清单如下，表内均省略 `.mjs` 后缀。

| 用途 | 模块 |
|---|---|
| 客户端、入口与业务协议 | `client`、`cross`、`entry-contract`、`order-contract`、`order-contract.test`、`parity`、`writes`、`probe`、`inspector` |
| 身份、门户和发现 | `m0-client`、`m1-client`、`m2-client`、`m4-client`、`m0-contract`、`m1-contract`、`m2-contract`、`m0-contract.test` 至 `m4-contract.test`、`m3-browser` |
| 独立工作负载、业务工具和生命周期 | `auth-relay`、`review`、`business-client`、`business-policy`、`lifecycle-client`、`partner-client`、`partner-exit` |
| 治理期间的外部观测 | `governed-audit`、`governed-client`、`governed-isolation`、`governed-platform`、`governed-race`、`governed-roll` |
| 压测和长稳探针 | `bench`、`load`、`soak` |

保留客户端用独立语言验证服务器对外行为，避免复用服务端实现得出相同结论。M3 继续使用 Playwright 与浏览器，Inspector 继续运行真实 CLI。Node 可以运行在测试 Pod 或指定测试机上，验收报告应分别记录驱动端与 Pod 端的依赖。保留既有 PowerShell、Shell、SQL、kubectl、Kustomize 和容器工具，只调整受影响的调用点。

## 3. 工程与兼容性设计

### 3.1 SDK、还原与单文件执行

依据 [Microsoft Learn 的 File-based Apps 说明](https://learn.microsoft.com/en-us/dotnet/core/sdk/file-based-apps)，`dotnet run --file` 直接构建并执行 C# 源文件，仍需本地 SDK。自包含发布解决终端分发问题，是否打成单个二进制文件另行决定。

- 根目录已添加 [global.json](../global.json)，按 [SDK 选择规则](https://learn.microsoft.com/en-us/dotnet/core/tools/global-json) 以 `10.0.405` 为最低版本，设置 `rollForward=latestFeature`、`allowPrerelease=false`。基线检查打印实际版本并验证只选用稳定版 10.0 系列。模板内自己的 SDK 约束单独保留。
- 正式项目沿用 [Directory.Build.props](../Directory.Build.props)、[Directory.Build.targets](../Directory.Build.targets)、[Directory.Packages.props](../Directory.Packages.props) 和 [NuGet.Config](../NuGet.Config)。提交每个项目的 `packages.lock.json`，CI 使用锁定还原。YAML 解析、SQLite 等新依赖在正式项目中统一管理，核对来源、许可、原生运行库及发布平台。
- 4 个 File-based Apps 首选基础类库，明确 `net10.0`，不依赖 .NET 11 特性。独立放在正式项目默认编译目录之外，避免多个顶级入口进入同一程序集。验证父级 `RestorePackagesWithLockFile`、`McpProfile`、导入目标和许可证复制行为。禁止脚本共享可写锁文件或生成意外的受跟踪文件。若工具需要独立包锁或可复用模块，升级为正式项目。
- 按源文件位置或显式仓库根定位输入，避免使用编译缓存目录定位数据。从根目录和子目录调用时保持结果一致，测试含空格及中文的路径。先验证冷缓存，再验证重复运行和并发运行。记录启动时间，频繁调用的循环内部不得逐次执行 `dotnet run`。
- 标准输出只放契约约定的数据，诊断写入标准错误。CSV 明确 UTF-8 无 BOM、LF、字段转义与末尾换行。验证首次启动时 SDK 和构建日志不会污染输出，必要时提供显式输出文件参数。使用参数数组调用外部工具，规定工作目录、超时、取消与失败传播。

在仓库根目录运行。第三条需站点依赖和 Docker，只在独立检出目录准备候选。P2 两个入口通过 `#:include ../Command.cs` 引入进程执行和超时处理，分发源码时保留 `deploy` 相对目录。

```sh
dotnet run --file tools/scripts/Licenses.cs
dotnet run --file tools/scripts/ReviewHistory.cs -- --history
dotnet run --file deploy/docs/Release.cs -- prepare
```

### 3.2 从调用方反推切换顺序

| 现有耦合 | 必须同时处理的变更 |
|---|---|
| [许可证工具](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/tools/licenses.py) 固定读取两个 npm 锁文件，扫描 `src/tests/tools/samples/sdk` 的 NuGet 锁及相邻 `obj/project.assets.json` | 先完成主解决方案、独立业务示例和 `DatabaseChecks` 的还原。Catalog 退役当次同步调整必需清单、`third-party.csv` 及许可声明。不能把漏文件当作零依赖 |
| [Catalog 源校验](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/tools/GenericMcp.Catalog/sources.mjs) 导入代理并检查 PowerShell 源码，[业务打包](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/tools/GenericMcp.Catalog/business.mjs) 替换脚本中的路径及发布号并写入 `manifest.json` | P3 增加独立桌面制品及其策略绑定测试，保留现有包格式。P4 将源码字符串断言改为策略、清单与解包运行验证 |
| `Test-Standalone.ps1`、`Test-PreviewCompatibility.ps1` 调用 `baseline.mjs --business-only`，[演练](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/tests/phase2/rehearse_implementations.py) 和 `governed.py` 使用 `implementation.mjs` | 保留多输入目录比较、`MCP_CATALOG_OUTPUT` 和渲染器输入输出协议。更新 `MCP_RENDERER` 的选择与启动方式，禁止继续固定前缀 `node` |
| [生命周期准备](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/tests/k3s/lifecycle.py) 归档已提交代码，复制 Catalog 的 `node_modules`，按后缀记录来源并暂存特定工具。`lifecycle_run.py` 还启动 `governed-release.mjs` | 先将 .NET 制品、相对路径、版本、平台提交和摘要纳入受控清单，再调整归档、搬运和验证。覆盖新增、遗漏和改写文件。独立验收包只能从已批准的平台侧取得执行工具 |
| [平台测试](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/tests/governance/test_platform.py) 和 `test_release.py` 读取具体脚本路径，[实验驱动](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/tests/k3s/lab.py) 会拼接 JS 片段再交给 Pod | 迁移前记录每条断言的目的。替换路径检查时保留平台与业务隔离约束。为脚本组装建立输入样本和完整运行测试，逐步改成显式模块接口 |
| [站点加载器](../site/src/content.config.ts) 自动纳入 `docs/**/*.md`，[站点检查](../site/check.mjs) 验证接入页内容 | 同步变更操作指南、站点检查和发布包内说明。保留 `-AutoDiscover` 兼容入口，验证根路径和 `/docs` 路径 |

### 3.3 发布格式、身份与状态兼容

1. **Catalog**。记录 `check`、`--write-candidate`、`baseline`、`check-overlays`、`business` 的默认、`--inventory-only`、`--partners` 模式，以及 `capture`、`verify`、`rehearse`、`implementation` 的输入与产物。区分只读校验和显式生成。固定输入下逐文件比较路径集合、字节、清单和摘要，包含 SQL、YAML、JSON、路由、策略及隔离配置。用负样本验证重复键、未知字段、大小写、空值、数值类型和 YAML 解析差异。不得通过重新生成冻结基线消除差异。
2. **WorkBuddy**。旧格式发布包和摘要保持原样。新版拟用独立自包含压缩包，含程序、对应 `workbuddy.json` 及版本清单，把平台、程序版本、`releaseId`、策略和程序摘要绑定到受信发布记录。应用从自身目录读取并核对策略，校验工具唯一性、作用域和可重试工具子集。新旧格式分开验收，不向旧清单静默增删文件。新包必须脱离源码仓和旧脚本独立运行。
3. **业务发布账本**。保留“数据库路径参数 + 标准输入 JSON + 标准输出 JSON”协议和 `status / migrate / propose / platform / begin / reconcile` 操作。复现 Python 键排序、紧凑分隔、UTF-8、非 ASCII 处理和非法输入拒绝规则，分别验证 Catalog 与账本各自的序列化约定。只有 `begin` 可以返回获批的镜像补丁，平台计划仍无镜像补丁。CLI 不执行集群变更。验证 SQLite 事务、待处理状态、并发竞争、崩溃恢复和旧库互读，禁止双写同一账本。
4. **双实现对比**。只读任务允许并行运行。涉及数据库、集群、镜像、认证会话或账本写入时，使用独立的副本、命名空间或模拟上游。发布环境同一时刻只有一个写入方。动态时间和临时路径仅在明确列出的非签核字段上归一化，审批数据、摘要和权限判定必须原样比较。

## 4. 分阶段实施与验收

以下 P0～P6 是本次迁移的阶段编号。仓库已有的 `tests/p0`、`tests/p1` 和统一认证 M0～M4 继续使用原有含义。

| 阶段 | 前置条件 | 主责 | 允许切换的范围 |
|---|---|---|---|
| P0 基线 | 固定待迁移提交 | 平台、CI | 仅建立验证能力 |
| P1 日常工具 | P0 通过 | 工具链 | 许可证及历史检查 |
| P2 部署编排 | P1 的脚本执行方式稳定 | 运维、站点 | 两个操作入口分别切换 |
| P3 WorkBuddy | P0 通过，可与 P1、P2 并行 | 客户端、认证 | 新桌面包，旧格式继续可用 |
| P4 Catalog 与账本 | P0 通过即可开发，切换前需 P1 和 P3 的制品契约 | 平台、发布 | 先只读工具，再切换发布执行方 |
| P5 测试体系 | P0 后可准备，完整验收依赖 P3、P4 | 测试、平台 | 逐组替换驱动和断言 |
| P6 清理 | 前述各项均完成，兼容期退出条件满足 | 维护者、发布 | 移除旧入口和不再使用的依赖 |

### P0　建立基线和验证环境

**实施内容**

1. 固定提交、SDK、Node、Python、操作系统、工具版本和锁文件，记录现有 CI 耗时。建立“旧入口 → 调用方 → 新入口 → 用例 → 输出 → 负责人”清单，覆盖工作流、PowerShell、Pod、发布包、文档和源码中动态拼接的路径。
2. 在 Windows 和 Linux 分别验证仓库内单文件执行、项目锁定还原、模板生成与独立样例。测试 SDK 冷启动、父目录配置、并行运行和非根目录调用。
3. 建立只含合成数据的成功及失败样本，保存旧版退出码、标准流、输出文件集合、摘要、判定和测试名称。批准记录、完整协议样本与公开报告分开管理。

**验收标准**

- [x] 第 2 节所有来源文件都有归属和调用关系，每组入口对应成功、失败样本及责任人，明确外部依赖和副作用。P1 样本自动执行，后续阶段场景在各自切换前补齐实测证据。
- [x] Windows、Linux 在选定的 .NET 10 SDK 上均通过仓库配置下的单文件验证，构建没有新增意外锁文件、项目包含项或受跟踪差异。
- [ ] 基线 CI 结果、未执行的手工场景和既有失败分别有记录。缺少真实环境的用例保持待验收状态。

### P1　迁移许可证与历史检查

**实施内容**。先验证 `Licenses.cs`，再迁移 `ReviewHistory.cs`。继续使用原脚本作为对照，过渡期给两个工具相同的只读输入。为许可证补充本地包目录、多个目标框架、同名不同版本、文件型许可证、缺失元数据、嵌套依赖和 CSV 特殊字符用例。历史检查用临时 Git 仓验证暂存区、历史范围和脱敏输出。

**验收标准**

- [x] 在同一依赖快照上，C#、Python 和已批准 CSV 三者逐字节一致。缺少必需的锁文件、还原产物或 nuspec 时无法产生“通过”结果，断网且已还原时可运行。
- [x] 默认索引、完整历史、浅克隆、私有标记、Git 失败和无命中场景逐项比对。位置只在显式选择时提供，报告与日志不含匹配原文。匹配返回 1，参数错误返回 2，Git 执行失败与浅克隆通过非零状态和标准错误单独识别。
- [ ] 切换 CI 许可证命令后仍执行清单差异检查，独立 `secret-scan` 作业不变。新旧输出有未解释差异时恢复旧入口。

### P2　迁移 K3s 初始化和文档发布

**实施内容**。先以模拟命令记录器比对工具、参数、标准输入、目标和超时，再在一次性环境分别验收。初始化保留迁移文件展开与事务边界检查。文档发布保留本地构建、Docker 离线镜像验证、OCI 文件校验、目标确认、审批、上传、滚动状态和在线验证顺序。`watch` 改用进程内调用或明确的 .NET 入口，去掉 Python 自调用。

**验收标准**

- [ ] `secret` 遇到既有资源拒绝轮换。`database` 正确处理外层事务与内部函数体。`storage` 执行原 SQL。目标配置缺失、输入异常、超时及 psql 出错均停止，日志不包含敏感值。
- [ ] `prepare` 和 `watch` 在无集群凭据时可准备本地候选，不发起上传或部署。相同 OCI 输入和相同目标计算出相同版本。镜像、源站端口、注册表、API 地址或审批版本改变时阻止发布。
- [ ] 获批的隔离目标完成服务端 dry-run、上传、应用、滚动检查和 `verify.mjs` 在线验证。模拟失败覆盖各步骤，不能把部分完成报告成成功。
- [ ] 初始化与发布独立切换。发生部分写入先核对实际状态，沿现有恢复流程处理，禁止自动再用旧脚本执行一遍。

### P3　交付无 Node.js 依赖的 WorkBuddy

**实施内容**。拆分策略读取、默认登录、OAuth 自动发现、浏览器 PKCE、回环回调、令牌刷新和 HTTP 转发。保持 `-Origin`、`-AutoDiscover` 的兼容入口以及 `127.0.0.1:18763/callback` 和 `127.0.0.1:18764/mcp`。按第 3.3 节发布独立候选包，给出直接启动和旧入口兼容说明，分别执行协议测试和 Windows 真机验收。

**验收标准**

- [ ] 在没有 Node、npm、.NET SDK 和共享 .NET 运行时的干净 Windows x64 环境，解压后直接启动，默认与自动发现两种流程均完成浏览器登录、MCP 初始化、列出工具、允许的只读调用和退出。
- [ ] 确认仅监听回环地址。端口占用、策略摘要或发布号不一致、不可信来源、发现元数据不一致、取消登录均能安全退出或拒绝请求。日志、命令行和持久文件不包含登录令牌。
- [ ] 验证并发刷新、会话隔离与删除、流式响应、401 失效、403 拒绝。上游会话 404 仅允许符合旧策略的请求重建一次，工具调用必须在重试白名单内。未授权操作不转发、不重放。
- [ ] 旧包解压测试、新包独立运行测试、M4 原生客户端和 PAT 直连回归均通过。回退使用与策略匹配的已批准旧包，记录其运行环境要求。

### P4　迁移 Catalog 和业务发布账本

**实施内容**

1. **P4a 只读验证**。迁移 `schema / sources / capture / verify / check / baseline / check-overlays`，为 YAML 与 Zod 规则建立正反样本。先比较校验结果和差异报告。
2. **P4b 生成与交付**。迁移 `release / business / delivery / isolation / implementation / rehearse`，同步迁移四组 Catalog 单元测试和 `governed-release.mjs` 的合成编排。保留 `MCP_CATALOG_OUTPUT`。先让现有脚本能显式选择已批准的新渲染器，再切换 PowerShell、演练和 CI。
3. **P4c 账本**。在离线数据库副本上实现第 3.3 节的协议和兼容检查。先验收状态查询与计划，再演练审批、写入、对账和恢复。切换时暂停写入、处理未决项、备份并验证恢复能力，明确唯一执行版本。

**验收标准**

- [ ] 冻结目录、SDK 快照、独立业务仓基线、覆盖配置、库存单独模式、合作方、多工具和退出场景全部通过。非法输入、错误证据或未批准变化继续被拒绝。输出不能写回冻结目录。
- [ ] 旧格式在同一输入下所有受审批产物逐字节一致，或直接保留原不可变制品。新格式有单独的版本、批准记录、完整性验证和独立解包证据。成功切换无需修改历史发布记录。
- [ ] 同一组可信请求在独立账本副本上得到相同的计划 ID、审批判定、补丁及最终状态。验证重复键、错误审批、观测漂移、并发竞争、事务中断、未决恢复和回退。旧工具能读取新工具产生的兼容状态。
- [ ] 在 `tests/k3s` 和 `tests/phase2` 的调用仍未切完时，旧 Catalog 和账本代码只作为兼容路径保留。若互读或摘要验证失败，停止切换，禁止两个版本同时写入或以旧备份覆盖新记录。

### P5　迁移测试驱动与治理断言

**实施内容**。按离线治理测试、Phase 1 与 P0 驱动、Phase 2 演练、K3s 认证、业务发布和生命周期的顺序推进。按用例建立旧测试名与新测试名映射，保留测试输入及断言。常规 `dotnet test` 仅跑无需真实集群的用例。显式驱动程序负责环境创建、命名空间选择、时限、清理、回执和失败诊断。保留第 2.3 节跨语言客户端，确保客户端运行在原有网络边界内。

| 验收组 | 必须通过的场景与证据 |
|---|---|
| 离线测试 | 原 governance、lifecycle、Catalog 和 WorkBuddy 用例均有对应断言。损坏证据、缺文件、错误版本、额外脚本和边界违规均被拒绝。提供 TRX 和用例映射 |
| 容器与隔离环境 | 验证控制器、TLS、路由、无关路径、业务示例、入口协议和回放。失败、超时及取消后只清理本次创建的资源，保留脱敏报告 |
| 统一认证 M0～M4 | 顺序覆盖隔离基线、身份状态与撤权、PAT 权限、浏览器门户、自动发现与原生客户端。保留原客户端的独立判断，核对允许和拒绝结果 |
| 业务与生命周期 | 验证发布、回退、合作方进出、并发、故障隔离与审计。由提交归档重建独立验收目录，校验平台工具来源和输入摘要。业务包不得携带可执行的平台逻辑 |
| 性能与长稳 | 对照 [gate.mjs](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/tests/k3s/gate.mjs) 的同批次、同命名空间、等样本数与并发 1、4、8、16。各档读取 p95 ≤ 500 ms、相对直连增量 ≤ 300 ms、订单 p95 ≤ 2,000 ms。[window.mjs](https://github.com/sugarst/Supabase-MCP/blob/92ad0c9a639b6864897c206cb26cbef5abb40bdb/tests/k3s/window.mjs) 的 30 分钟判定使用基线和连续六个窗口，完整长稳另行验收 |

**验收标准**

- [ ] 旧用例逐项有去向，不能用测试总数或编译结果代替场景验证。每个保留的 JS 测试仍有明确运行入口，M3 浏览器、M4 客户端和真实 Inspector 分别留证。
- [ ] 本地和 Pod 两侧完成端到端验证，旧样本与新样本判定一致。错误输入、超时、依赖缺失和客户端失败必须返回失败。真实实验未运行时不得标记通过。
- [ ] 新生命周期程序不再复制 Catalog 的 `node_modules`，不依赖旧渲染器路径。新工作目录可由已批准的输入独立重建。存在差异时只回退相应驱动或用例组。

### P6　清理、交接和关闭迁移

**实施内容**。在目标版本完成一次完整候选发布及回退演练后，核对仍在支持期的包和使用方。移除已退出的 Python、Catalog npm 包及锁、旧桌面脚本和相关安装步骤。保留旧格式的归档制品和经批准的回退环境。更新中英文 README、接入指南、部署说明、发布检查表、第三方声明和站点校验。历史报告保留当时命令并标注适用版本。

**验收标准**

- [ ] 新检出仓库在未提供 Python 的受控环境通过日常工具、主解决方案、模板、独立示例、目录和发布演练。检查活动工作流、脚本、子进程、容器命令和文档，仓库自有入口不再运行 Python。
- [ ] 在不安装 Node 的独立环境验证 .NET 工具、宿主、桌面包及纯 .NET 测试。单独的站点与互操作任务显式准备 Node。新引入的 Node 调用必须能在第 2.3 节找到对应职责。
- [ ] 已支持的发布包无失效引用。若仍需从源码重建旧格式，保留对应的版本化构建环境，直至支持期结束。同步更新许可证扫描输入、清单和声明，未丢失站点依赖。
- [ ] 所有阶段的证据齐备，回退责任人和制品可用，站点两种路径全部通过，干净检出执行后无非预期文件变更。

## 5. CI 调整与交付证据

### 5.1 工作流分组

保留现有 PR 必需检查和 `secret-scan`，按下表逐步拆分执行环境。拆分前先观察当前 `verify` 的 20 分钟时限，新增并行作业必须显式传递所需制品及摘要，不能依赖上一个作业的工作目录。

| 建议分组 | 环境和输入 | 通过条件 |
|---|---|---|
| 核心构建与单元测试 | .NET 10，主解决方案和本地包源 | 锁定还原、警告视为错误、xUnit、覆盖率、Core、七个业务 SDK 包和模板打包全部成功 |
| 业务与治理 | .NET 10、PowerShell、PostgreSQL、获批目录快照和独立业务仓 | 保留 Order、Inventory、模板、合作方、多工具、规则矩阵、Platform 发布与 DatabaseChecks。Catalog、账本和演练全部通过 |
| 工具与清单 | Windows、Linux，锁文件和本机还原元数据 | 四个入口分别按适用平台验证。许可证作业必须在拥有全部还原元数据的环境执行，读取站点锁文件无需安装 npm 包 |
| 桌面包 | Windows x64 构建环境，另设无运行时的验收环境 | 执行模拟上游测试、解包检查和浏览器验收。记录 RID、程序版本、策略版本和制品摘要 |
| 站点与互操作 | Node 24、站点锁文件、指定测试客户端 | 继续执行门户语法检查、保留模块测试、站点双路径构建和搜索验证。需要浏览器或集群的场景另列运行记录 |
| 隔离环境验收 | 显式选择目标，使用授权的一次性实验环境 | 完成对应的 P2、P3、P5 场景，记录环境、结果和清理状态。普通 PR 作业不连接生产环境 |

主解决方案沿用现有验证命令。它们只覆盖下列构建测试步骤，完整交付还需保留工作流中的打包、样例、治理和部署检查。

```sh
dotnet restore GenericMcp.slnx --locked-mode
dotnet build GenericMcp.slnx -c Release --no-restore -warnaserror
dotnet test GenericMcp.slnx -c Release --no-build --no-restore -warnaserror --logger trx --collect:"XPlat Code Coverage"
```

站点在安装锁定依赖后分别执行下列命令。第二条使用 CI 的 Bash 环境变量语法。

```sh
npm --prefix site test
MCP_DOCS_GATEWAY=1 npm --prefix site test
```

### 5.2 阶段验收单

每个阶段提交一份可追溯的结果，建议在 `artifacts/migration/<阶段>/<提交号>/` 保存脱敏证据并由 CI 归档。原始凭据、数据库、个人配置和受保护的审批材料不得进入公开产物。

| 必填项 | 记录要求 |
|---|---|
| 版本与范围 | 基线提交、候选提交、操作系统、SDK、外部工具、依赖锁摘要、本次切换入口和责任人 |
| 测试覆盖 | 原场景与新用例的映射、成功数、失败数、跳过项、未执行原因、TRX 或隔离验收报告 |
| 兼容结果 | 命令、退出码、文件清单、摘要和判定差异。列明每项允许的变化及依据 |
| 切换与回退 | 当前唯一写入方、切换时间、上一版制品和配置、回退触发条件、演练结果和未决状态 |
| 结论 | 通过、未通过或待验收。存在未解释差异、必需场景未执行或回退未验证时，不得删除对应旧入口 |

## 6. P0 和 P1 本地实施记录

**状态**。两阶段均已提供可执行入口与回归测试。勾选项表示本地证据已具备。GitHub 托管运行器结果待 PR 或手动工作流触发后记录，不能据此删除 Python 对照程序。

| 项目 | 可复现入口与结果 |
|---|---|
| P0 清单 | [Inventory.csv](../tests/migration/Inventory.csv) 按 28 组列出 113 个源文件、责任团队、调用方、目标、影响与正反场景。[Test-Baseline.ps1](../tests/migration/Test-Baseline.ps1) 核对 Git 已跟踪的文件、项目与包锁的关系、模板空依赖约束，输出提交、版本和 24 份锁文件的摘要 |
| P0 构建 | Windows 上采用 SDK 10.0.405，主解决方案锁定还原及 Release 构建通过，主测试 265 项、委托测试 168 项。使用已有还原结果验证订单和库存独立示例，分别通过 30 项、7 项。现有模板打包及 [隔离测试](../templates/tests/Test-Templates.ps1) 通过 |
| P1 清单 | [Licenses.cs](../tools/scripts/Licenses.cs) 与原入口及受跟踪 CSV 一致。Linux 断网容器使用只读副本、相同的锁文件与 103 份本地 nuspec，按容器内路径映射还原目录，输出与原 CSV 相同。该项不代替 Ubuntu 全量还原 |
| P1 Git 复核 | [ReviewHistory.cs](../tools/scripts/ReviewHistory.cs) 在合成 Git 仓对比索引与工作区分离、提交历史、私有标记、二进制文件、异常参数、浅克隆和 Git 失败。正常完成后无提示返回 0，有提示返回 1。只有输出完整汇总才表示扫描完成 |
| P1 过渡期 | [Test-Tools.ps1](../tests/migration/Test-Tools.ps1) 在 Windows 对比 Python 3.12 与 .NET 10。在本地 Linux Alpine SDK 镜像使用 `-OfflineOnly` 跳过 Python，按固定预期独立验证。两种环境均使用临时目录、无包源配置、中文和空格路径，同时冷启动两个工具并重复执行 |
| 待验收 | 确认 [CI](../.github/workflows/ci.yml) 的 Ubuntu `verify` 与 `tools-windows` 对照结果和耗时，核对 `secret-scan`。真实发布、生产凭据、集群、浏览器和桌面登录均未在本次执行，继续按 P2～P5 的适用条件验收 |

在仓库根目录用 PowerShell 7.4 或以上运行。`-Python` 可传解释器路径。完整许可证检查另需按 CI 完成所有还原，脚本回归使用合成输入，无需本地业务包。

```powershell
./tests/migration/Test-Baseline.ps1
./tests/migration/Test-Tools.ps1 -Python python
dotnet run --file tools/scripts/Licenses.cs
dotnet run --file tools/scripts/ReviewHistory.cs -- --locations
```

原始 CSV 与 Git 输出协议保留。`--history` 需要完整克隆，本地标记路径以执行目录为准。仅在私有环境查看具体复核位置。出现未解释的差异时暂停切换，恢复 `python3 tools/licenses.py` 和 `python3 tools/review-history.py` 的原调用，保留比对结果，禁止用新结果覆盖已批准的清单。

## 7. P2～P6 过渡期运行手册

**切换状态**。独立业务消费者和预览兼容性脚本使用 `baseline --business-only`。CI 的业务候选生成和演练已改用 .NET，Node.js 和 Python 继续独立比对。发布、桌面登录和集群操作仍按原批准流程执行。禁止两个版本同时写入同一目标。先在根目录按第 5.1 节还原并构建 Release。下述模拟和历史回执复核均不计入真实验收。

| 阶段 | 可执行内容及本地证据 | 仍需完成 |
|---|---|---|
| P2 | [Test-Deployment.ps1](../tests/migration/Test-Deployment.ps1) 在 Windows 和断网 Linux 容器用合成样本覆盖 Secret 已存在、SQL 展开、事务边界、Storage、错误脱敏、OCI 摘要、源站端口及审批漂移。另在真实本地 OCI 归档副本上绑定合成目标，.NET 与 Python 计算的候选版本一致。`Release.cs inspect` 只核对现有候选。另覆盖准备和发布全过程的 15 个单步故障、取消及子进程超时，模拟 Harbor HTTP 与外部命令 | 在一次性数据库验证初始化，独立执行站点构建、服务端预检、Harbor 上传、滚动、在线验证和恢复 |
| P3 | [Publish.ps1](../tools/GenericMcp.WorkBuddy/Publish.ps1) 写入 `artifacts/workbuddy/<唯一目录>`。Windows 解包核对 SHA-256，限制 PATH 后运行 `--check-policy`，篡改策略应失败。回环测试覆盖自动发现、刷新、重试、错误 state、错误签发方、拒绝和两种模式的 PKCE 绑定。测试用临时端口，桌面回调仍固定为 18763 | 仅绑定 `phase2-readonly-v1`。在干净 Windows x64 上完成两种真实登录、退出、原生客户端与 PAT 验收，批准 ZIP 摘要及回退包后才能替换旧交付路径 |
| P4a | `capture` 采集快照，`check` 依据固定版本的 JSON Schema 校验输入、冻结清单和 SDK 快照，并重新编译只读版的 9 个文件进行字节比对，`baseline` 校验业务基线，`check-overlays` 校验 shadow 与 enforce。已与现有报告对照并跑通独立 Order、Inventory 的临时目录验证，F1 二进制与源码兼容性复核通过 | 变更 schema 须复审受支持的关键字及摘要 |
| P4b | `business` 生成业务、仅库存、合作方三种组合。未锁镜像和锁定镜像各 14 版，共 712 个文件与旧入口逐字节一致。`rehearse` 核对 7 版演练。`governed` 对照 3 份业务和 7 份合作方计划、渲染摘要、审批 SQL 与观测状态。`verify-bundle`、`implementation` 复核既有归档和 B15 | `plan` 和 `activation` 只生成审核材料。兼容包仍携带旧客户端脚本，编译不会执行它们。发布前须有真实独立审批及业务镜像证据 |
| P4c | `GenericMcp.Release <临时账本路径>` 从标准输入读取单个 JSON 请求。`migrate / status / propose / platform / begin / reconcile` 在离线链路完成验证，错误批准被拒绝。演练清空临时目录前交叉读取两份账本，比对计划、补丁、未决与生效状态。备份副本上两个并发写入者仅一个成功。独立子进程提交未决计划后直接退出，重开后核对相同记录并拒绝重复写入 | 仍需正式恢复演练。没有切换现用写入方。正式切换前须清空未决或完成受控对账 |
| P5 | `Integration.Runner` 检查 P0 缓存、Phase 1 回放、Phase 2 账本和 B15 回执。`K3s.Runner` 复核 M0～M4 历史回执、执行内存编排和 F4 离线试跑。`gate`、`window`、`realm` 保留独立入口 | 完整在线回执、控制器安装、容器运行、网络与 TLS、真实撤权、浏览器、并发生效及回退限于隔离环境。仍由旧驱动负责，保留原 CI 断言 |
| P6 | [Test-Retirement.ps1](../tests/migration/Test-Retirement.ps1) 与 [Test-Offline.ps1](../tests/migration/Test-Offline.ps1) 分别核对已跟踪的候选项目和受限 PATH 的离线链路。主解决方案新增 9 个项目，清单覆盖 33 份锁，第三方清单为 NuGet 110 项、npm 367 项 | `-RequireComplete` 在尚有旧入口时必须失败。当前保留 57 个迁移范围内的源文件和 2 个 Catalog npm 清单。逐组完成切换和回退、清理工作流与依赖，最后用无 Python 与无 Node 环境分别验证 |

### 7.1 离线对照

按 CI 准备 `MCP_CATALOG_OUTPUT` 中的 SDK 快照和 `report.json`，包含已核准的 `partner.json`。以下 PowerShell 命令从仓库根目录运行，启用原生命令失败即停。`check --compare-node` 只读取同一目录已有的 Node 报告。`Test-Candidates.ps1` 调用旧工具做交叉验证，`Test-Offline.ps1` 则在临时副本中仅保留 .NET、Git 和本地 `kubectl kustomize` 所需的 PATH。后者不执行兼容脚本，不访问集群。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
./tests/migration/Test-Deployment.ps1
./tests/migration/Test-Candidates.ps1
./tests/migration/Test-Offline.ps1
./tests/migration/Test-Retirement.ps1
dotnet run --project tools/GenericMcp.Catalog -c Release --no-build -- check $env:MCP_CATALOG_OUTPUT --compare-node
dotnet run --project tools/GenericMcp.Catalog -c Release --no-build -- baseline
dotnet run --project tools/GenericMcp.Catalog -c Release --no-build -- check-overlays
$catalog = 'tools/GenericMcp.Catalog/bin/Release/net10.0/GenericMcp.Catalog.dll'
$review = dotnet $catalog rehearse
dotnet run --project tests/GenericMcp.Integration.Runner -c Release --no-build -- rehearse $review --compare-node --compare-python python3
```

在新的证据目录中执行 `dotnet $catalog release NEW_DIR` 可重建冻结只读版。同一 CLI 的 `business`、`business --inventory-only`、`business --partners` 生成独立的版本目录。设置 `MCP_CATALOG_IMAGES` 指向经审核的组件名到 `sha256:…` 摘要映射时，目录追加 `-pinned`。写入前验证登记、合约、受保护的隔离预算和快照。每一版写到同级临时目录，完成后再改名。拒绝已有目标、链接和受保护的 `catalog` 目录。失败后保留完成的版本供复核，重新演练使用新目录。

1. `plan REQUEST` 从 JSON 文件读取 `profile`、`revision`、`directory`、`previous`、`environment`、`visibility`。首版 `previous` 为 `null`，后续传前版 `directory` 和 `manifestSha256`。绑定当前 Git 提交、镜像锁、清单、退役项、容量和权限差异。
2. `activation REQUEST APPROVAL` 重算计划。审批文件必须含 `planSha256`、`businessApproval`、`dataApproval`。拒绝脏工作树、计划漂移和复用同一审批引用。仅输出事务文本，审批引用的真实性仍由发布流程核实。
3. `governed DIR COMMIT business` 和 `governed DIR COMMIT partners` 供合成实验使用。输入为 `owner.json`、`images.json`、`refs.json`、`proofs.json`、`locks.json` 和指定的 SDK 证据。只允许复用内容、归属和顺序均未变化的连续合作方前缀。合成批准不能用于正式发布。

### 7.2 采集与独立 F4 导出

在完成主解决方案及示例还原后，执行 `dotnet run --project tools/GenericMcp.Catalog -c Release --no-build -- capture`。采集器只运行本仓的 `CatalogSnapshot` 测试。追加 `--evidence <目录>` 时，仅导入注册的业务快照，限制文件大小并核对合作方摘要，不运行外部项目。输出写入单独的 `artifacts/catalog/run-<标识>` 目录，使用 `report-dotnet.json`，不会覆盖 Node 基线。两条路径均在 PATH 不含 Python、Node 的环境验证通过。

以下命令从仓库根目录执行，输入由平台方独立提供。`$approved` 为已通过审核的业务数据摘要。`$destination` 必须是现有父目录下的新目录。首次复核在构建前执行，后续复核在未修改的原导出上执行。编译、还原和演练使用工作副本，防止额外文件改变复核结果。

```powershell
$runner = 'tests/GenericMcp.K3s.Runner/bin/Release/net10.0/GenericMcp.K3s.Runner.dll'
$stageHash = dotnet $runner stage $bundle --approved $approved --platform $locks --evidence $snapshots --destination $destination
if ($LASTEXITCODE -ne 0) { throw '导出失败' }
dotnet $runner verify-stage $destination $stageHash
dotnet $runner trial $destination $stageHash
dotnet $runner verify-stage $destination $stageHash
```

导出从 `git archive HEAD` 获取平台工具源码与配置，按原始字节复制受检业务 JSON，合并隔离配置及锁定信息。`source.json` 绑定平台提交、业务批准摘要和目录内容。将 `$stageHash` 留在受控目录外部，复核时不能从待验目录重新计算并自行批准。该格式仅供 .NET 离线复核，不交给 Python 的 `lifecycle.py run`。已验证独立还原、基线、单工具和双单元登记、额外文件与清单重写拒绝。导出包含四个受信客户端模板文件作为兼容包数据，不复制 Catalog 的 node_modules。`trial` 在临时目录和内存账本中重建计划，验证镜像补丁前置条件、未决对账、规则版本回退、无关服务不变和撤出。无规则变更时仅检查登记与撤出。演练前后都复核原目录。

### 7.3 集群编排与回执复核

| 旧入口或测试 | .NET 离线入口与断言 | 证据边界 |
|---|---|---|
| `prepare.py`、`boundary.py`、`routes.py`、`phase1/run.mjs` | `Integration.Runner containers [ARTIFACTS]` 校验入口、路由、权限及中继配置，按实际顺序生成 SQL、客户端和清理步骤。传入包含 `p0` 和 `phase2` 的缓存根目录时，额外核对 8 个锁定文件、4 个 OCI 索引、清单及各层。`phase1 DIR` 复核 Supabase 和 Keycloak 的文本及脱敏 Inspector 回放 | 不下载、不创建容器。未提供缓存时 `cacheVerified=false`。控制器和七条哨兵路径仍需实测 |
| `business.test.mjs`、`catalog.test.mjs`、`delivery.test.mjs`、`partners.test.mjs` | `GovernanceTests` 校验注册、快照和容量，`CandidateTests` 校验审批及写入失败，`Test-Candidates.ps1` 对照完整文件、计划和 SQL，拒绝篡改与跳过审核 | 旧测试继续执行，单个归档的哈希不能替代重编译 |
| `test_business_release.py`、`rehearse_implementations.py`、`verify_governed.py` | `Integration.Runner rehearse` 验证账本竞争和恢复，`verify ROOT BUILDS FEED [--b15-only]` 只读复核交付、故障和审计回执 | 本地历史样本只通过 B15 子集，缺失隔离证据时拒绝 |
| `test_lifecycle.py`、`lifecycle*.py`、`governed-release.mjs` | `LifecycleTests`、`inspect`、`stage`、`trial` 复核原始字节、重复字段、任务、构建差异、单服务与双单元边界。`BenchmarksTests` 对照性能及窗口 | 合作方上线、真实并发与故障恢复另验 |
| `m0.py`～`m4.py`、`realm.mjs` | `LabTests.WholePlan` 覆盖五种配置。`RejectDriftAndCleanUp`、`CancellationStillCleansUp`、`RefuseForeignCleanup`、`SavedReceiptsBindImagesOwnerAndProbeSequence` 覆盖篡改、取消、归属变化和回执错配 | 模拟只检查配置与执行顺序。探针只核对脚本摘要，不能证明浏览器、数据库或网络的实际结果 |

`dotnet $runner simulate m4 $inputs $archive` 使用对应批次的 `images.json` 和已固定的 M0 平台归档。M1、M2、M4 还读取 `adapter` 发布目录，M3、M4 需要 `template-images.json` 和 `proofs.json`。输出仅含 `offlineOnly`、配置名、清理状态以及步骤摘要。内存执行器固定临时命名空间 UID，为每步设置时限，取消后独立清理，归属变化时拒绝删除。

`dotnet $runner report m4 $inputs $namespace` 从独立保存的批次标识复核回执。M0 校验关联与撤权时限，M1 校验重启后撤权，M2 校验 PAT 权限，M3 增加门户与恢复，M4 增加原生客户端和发现开关回退。两个命令均支持 `m0`～`m4`，禁止将模拟输出作为 `report` 的输入。保存 TRX 和旧套件报告，未逐项确认等价的原测试继续保留。

### 7.4 退出与回退

1. 对照 [Inventory.csv](../tests/migration/Inventory.csv) 确认责任人与每个消费方。先在隔离环境验证候选、故障与回退，保存第 5.2 节要求的脱敏证据。
2. 切换前固定制品与环境。账本停止写入并核对 `status`，任何未决记录先以真实观测对账。部署状态不明时，禁止重新执行写命令。
3. 按组移除无调用方的旧源码和安装步骤，同步更新脚本清单、包锁检查和许可证范围。完成残留检查后仍要人工核对动态构造的命令、历史包支持期和真实验收记录。只有全部满足第 4 节条件，才可关闭迁移。
