# 业务 MCP 定开接入指南

> **当前接入使用独立业务模板。** 业务包统一为 `1.0.0-preview.4`，GenericMcp.Core 为 `0.6.0`，ModelContextProtocol 三个 NuGet 包精确锁定为 `[2.5.0]`。以下新流程取代原库存模板和按工具数区分任务版本的做法。请先阅读[当前模板说明](../templates/README.md)及[发行清单](../templates/tests/Release.json)。

## 当前接入步骤

1. 在独立目录配置受信 `MCP_BUSINESS_FEED`，核对各包版本和外部审批摘要。隔离 NuGet 缓存和工具目录。当前候选不代表公共源已发布。
2. 按部署形态选择 `mcpbiz`、`mcpbiz-dual` 或 `mcpbiz-isolated`。单工具用 `项目名.Domain/Policy.cs`，双工具用 `项目名_本地工具名.Domain/Policy.cs`，独立部署按工具分仓。首次登记要替换合成投影、规则、向量和说明，不能直接把演示阈值当成业务需求。

```powershell
$feed = (Resolve-Path ./feed).Path
$env:MCP_BUSINESS_FEED = $feed
$env:NUGET_PACKAGES = Join-Path $PWD 'approved-cache'
$env:MCP_CATALOG_OUTPUT = Join-Path $PWD 'observed'
dotnet new install "$feed/GenericMcp.Business.Templates.1.0.0-preview.4.nupkg"
dotnet tool install GenericMcp.Business.Cli --version 1.0.0-preview.4 --tool-path ./tools --source $feed
# 示例只演示单字段阈值。审批方须确认真实投影、结果、规则和测试。
dotnet new mcpbiz -n Approval --service stockaudit --tool check_units --target get_stock_items --key itemId --field available --positive sufficient --negative insufficient
Set-Location Approval
dotnet restore Approval.slnx
dotnet restore Approval.slnx --locked-mode
dotnet test Approval.slnx -c Release --no-restore -warnaserror
# 受信发布作业在仓外配置批准值
dotnet publish Approval.Host -c Release --no-restore -o publish -p:UseAppHost=false "-p:ApprovedCapabilitySha256=$env:MCP_APPROVED_CAPABILITY_SHA256"
Import-Module ./eng/McpPackages.psm1
Assert-McpConsumer Approval
```

3. 核对并提交锁文件。由平台独立签收 `stockaudit.json`、权限映射、工具名称、参数和服务身份。以后还原必须带 `--locked-mode`。
4. 三类规则任务一律使用 `specVersion: "1.2"`。外部任务提供 `base`、`snapshot`、`allowedFiles` 和单次只读能力。以本例为例，公开名为 `stockaudit__check_units`，读取映射为 `itemId → get_stock_items(id)`，规则文件为 `Approval.Domain/Policy.cs`。双工具的同伴领域不可编辑。不得修改受信锁来适配任务。
5. 在干净的已提交候选仓运行 `../tools/mcpbiz verify --task ../task.json --format json`。验证成功后再提交登记与隔离验收。缺少能力或旧任务被拒绝时，向审批方申请新任务。

### 能力与发布边界

- 首次绑定由受信作业核对能力锁、工具实测快照和平台批准投影，冻结输入、字段及类型、权限、结果和执行预算。`MCP_APPROVED_CAPABILITY_SHA256` 是审批方持有的 `capabilities.lock.json` 原始字节摘要，不得由待发布仓自行生成。默认 `score` 和 `get_demo_records` 仅限本地开发。
- SDK 用 `ISingleRead.ReadAsync<T>` 绑定原始 UUID。只读一次，总预算 6000 毫秒，不重试。无可见行与返回行不符合投影分开处理。复杂输入见[订单](../samples/OrderMcp/capabilities.lock.json)和[库存](../samples/InventoryMcp/capabilities.lock.json)。首次绑定时需安装已审核的适配器及测试，参考[模板离线验收](../templates/tests/Test-Templates.ps1)。
- 业务层不需要配置采集器或编写导出代码。业务宿主统一使用[可选 OpenTelemetry](../README.md#可选的-opentelemetry)。接入与否不改变认证、审计和限流。业务后端只向内部网关登记，外部客户端只连 `/mcp`。

## 历史 F4 演练记录

以下第 1～11 节保留原交付包的操作与验收背景。原库存模板、旧验证器及参数只适用于[当时的提交](https://github.com/sugarst/Supabase-MCP/blob/0020a08621229d6687fc116809a7e40421748a86/docs/业务MCP定开接入指南.md)，不能用来创建或升级当前业务仓。

适用对象为独立业务团队、编码助手、命令行 Agent 和自动化数字员工。本文按 v1.1 方案的 F4 实施版本编写。**业务仓只消费已批准的 NuGet 包。你不需要克隆平台仓库，也不需要数据库账号、集群管理权限或真实用户令牌。**

如果你第一次接入，按第 1～5 节从空仓做出可验收的业务制品，再按第 7～9 节申请登记和上线。只改已有规则时，从第 2 节领取任务，直接进入第 4～5 节。同一业务需要两个工具时，先看第 6.4 节选择故障隔离方式。第 10 节给出回退与退出步骤。

> **先分清交付和上线。** 本地可以独立建仓、实现、测试、生成验证报告及发布目录。上线需要平台提供受保护的复验、镜像仓库、审批和部署通道。F4 已在隔离 k3s 验证接入与退出，仍待独立团队签收。本文使用预览包，不代表已在公共 NuGet 源上架或已开放生产自助发布。

## 1. 开始前领取什么

| 向谁领取 | 交付物 | 缺少时怎么办 |
|---|---|---|
| 业务负责人 | 服务名、工具名、用户故事、字段与结果语义、固定样例、允许变化的规则区间、负责人及退出条件 | 暂停编码，请对方给出能区分正确与错误的输入和预期结果 |
| 平台负责人 | 受信包源或本地 `feed/`、版本及独立可核验的摘要、已批准读取能力、服务身份与权限映射、资源档位 | 返回 `BLOCKED`，列明缺包、缺目标或缺审批。不要从其他项目复制 DLL |
| 任务系统或质量负责人 | 新服务的登记单，或已有服务的外部 `task.json`、基线提交、快照摘要、验收向量及独立 CI 入口 | 不自行签发任务，不用当前代码更新批准值 |
| 发布负责人 | 隔离环境、镜像构建入口、业务和数据审批渠道、对照服务、回退版本和观察窗口 | 可完成本地候选，暂停上线 |

开发机需要 .NET 10 **SDK**、Git 和 PowerShell 7.4 或以上。先配置好自己的 Git 提交身份。模板按 `NuGet.Config` 将 `GenericMcp.*` 映射到 `MCP_BUSINESS_FEED`，其他依赖从 NuGet.org 还原。受限网络需由平台提供受信镜像或离线依赖。不要在规则任务中改包源。

| 组件 | 本例锁定版本 | 用途 |
|---|---|---|
| `GenericMcp.Business.Templates` | `1.0.0-preview.1` | 在业务仓外安装单工具模板 |
| `GenericMcp.Business.Cli` | `1.0.0-preview.2` | 在业务仓外安装 `mcpbiz`，兼容 1.0 单工具和 1.1 双工具任务 |
| 同前缀的 `Sdk`、`Contracts`、`Client`、`Hosting`、`Testing`、`Analyzers` | `1.0.0-preview.1` | 单工具宿主、受限读取、测试夹具及规则分析。按模板的直接和传递依赖消费 |
| `GenericMcp.Core` | `0.4.0` | 由已批准的包依赖引入，领域规则不引用它 |
| `GenericMcp.Business.Hosting` 双工具试点 | `1.0.0-preview.2` | 单独批准并精确锁定。其他组件沿用上述版本 |

同版本的本地候选可能有不同字节。用受信交付清单逐包核对摘要。首次建仓审核并提交各项目 `packages.lock.json`，之后强制 `--locked-mode`。如收到配套的 `Business-MCP-F4-Guide-v5.zip`，先核对交付方另行提供的压缩包摘要。解压后进入含 `feed/` 的 `guide-kit/`，按 `SHA256SUMS.txt` 核验各文件。没有独立的摘要来源时，不能用包内清单自证可信。双工具示例 `Partner-F4.zip` 另行解压。此包不含第三方依赖缓存。如仅获得 Partner 复验包，可按第 6 节复测双工具，包内不含建仓模板和 CLI。

## 2. 给任何 AI 的统一任务约定

### 2.1 先判定变更类型

| 类型 | 例子 | 可以做什么 |
|---|---|---|
| A 接入和授权 | 首次登记、改映射、新增能力或退出 | 提交申请，由平台审批身份、网络、审计和目录。新工具同时走 T |
| T 工具契约 | 加工具或字段、改描述、结果含义、固定行为 | 单独审查契约与兼容性。破坏性变化用新工具版本并保留迁移窗口 |
| R 纯规则 | 在事先约定的策略范围内调阈值 | 只改任务列出的领域文件，仅 1.0 可新增明确指定的测试。只替换目标业务镜像 |
| S 业务依赖 | 升级本服务的 SDK 或包锁 | 单独验兼容性，禁止夹在 R 中 |
| D 数据能力 | 新表、新列、行级权限或写入 | 交数据团队审批。本指南不提供写入路径 |
| P 平台演进 | 新 SDK 接口、通用委托能力或底座修复 | 提交平台需求。业务仓不复制、不修改公共实现 |

**每张 R 单只调整一个工具。独立单工具仓走 1.0，共享宿主双工具仓走第 6.3 节的 1.1。工具级独立部署按第 6.4 节交付。** 两个独立工具可以各读一次。一个工具不能连读两次。缺能力时先停止。不能把一个多步骤任务拆成隐藏请求来绕开限制。

### 2.2 可直接交给 AI 的指令

将以下内容连同脱敏需求、任务单、业务仓文件或最小代码片段交给工具。不要依赖它自动加载 `AGENTS.md`。

```text
只在本业务仓工作。先读 SPEC.md、AGENTS.md、spec.lock.json、
capabilities.lock.json、task.schema.json、result.schema.json 和外部任务。
先列出变更类型、验收边界、允许文件、下游目标、参数映射及次数。
缺少必需能力时优先 BLOCKED，说明最小申请，不改任何文件。
能力已具备但任务要求触碰冻结项时，整单 REJECTED，列出冲突。
首次登记仅按批准的 A/T 范围建仓，不得把初始化步骤用于已冻结的 R。
R 只修改授权的 Domain 文件，仅 1.0 可新增指定 Tests 文件。1.1 只改目标工具自己的 Domain，必须同时复验两个工具。先验证边界，再实现。
禁止修改宿主、原测试、锁、规范、基线、包源、工具权限、资源和部署。
禁止直连、额外读取、重试、并发扇出、后台任务和读取凭据。
有执行能力就运行批准的验证流程，保留真实退出码与原始输出。
无法执行只交 PATCH_ONLY、补丁和待运行步骤。未执行的检查逐项写明。
禁止自批、自发版或声称验证器未证明的结论。报告实际差异和剩余风险。
```

纯文本工具可返回统一 diff 或一段明确定位到文件及原表达式的替换建议。由受信执行方在同一批准基线应用并复验。下面是不能执行时的**人工交接记录**，满足模板的结果字段约束。`code: 4` 表示证据未齐，不能把它当成 CLI 实际执行记录。已知的摘要应据实填写。

```json
{
  "status": "PATCH_ONLY",
  "code": 4,
  "changes": ["Reserve.Domain/StockPolicy.cs"],
  "reason": "已附单文件补丁。未执行还原、测试和独立验证。",
  "taskId": "INV-042",
  "taskHash": null,
  "commit": null,
  "snapshot": null
}
```

缺能力的示例答复为 `BLOCKED`，原因写明“已有一次 `get_stock_items(itemId → id)`，还需一次 `get_orders(orderId → id)`。请审批第二次读取、orderId 的可信来源、可见字段和总预算。现有单读契约无法完成。”不得猜测地址、增加 scope 或自行签发授权。

### 2.3 黑盒交付与双人复核

将演练包解压到平台仓库以外的目录。业务工作区只挂载业务仓、指南和已核验的包源。关闭与任务无关的文件、终端和 MCP 连接。纯文本工具只接收指南、必要的业务文件和合成任务，按文件名分隔。外部模型无需上传 nupkg。平台侧另行操作受控环境，禁止把平台工作区、凭据或终端日志作为补充上下文。

| 角色 | 收到什么 | 交付什么 |
|---|---|---|
| 业务开发 AI | 指南、批准的用户故事、模板生成的业务文件、已有仓的外部任务 | 可审查的最小补丁和未执行清单 |
| 独立测试 AI | 相同的故事、输入输出、测试夹具与公开签名 | 独立预期算法、固定例、边界例和拒绝例。避免照抄生产公式 |
| 受信执行方 | 业务仓基线、补丁、独立测试和核准摘要 | 检查路径和原文唯一匹配，人工审查后应用，锁定还原并复验。不要执行模型返回的任意脚本 |
| 平台方 | 已通过复验的业务提交、原始 SDK 数据、登记单或 R 发布请求 | 受治理发布和回执。测试用例、登记单、业务补丁不直接包含集群命令 |

**补丁和结果分开存放。** 自定义的 `file/old/new` 或 `edits` 只是补丁附件，不能直接送入结果 Schema。要求模型另交第 2.2 节的八字段记录，或把单行替换写入 `reason`。所有已执行结果由受信执行方重新产生。验证 JSON 可用 `Get-Content <结果路径> -Raw | Test-Json -SchemaFile ./result.schema.json`，返回值必须为真。格式校验通过后，仍要核对任务号、文件、原始摘要和实际退出码。

### 2.4 如何把模板换成全新业务

例如 **Carton 整箱出货**。将演练 01 的生成命令改为 `dotnet new genericmcp-business -n Carton --service carton -o consumer`。需求是可见库存能装满多少箱，余数允许，达到获批起订箱数才可出货。按下表完成首次登记，跳过 Reserve 专用的文本替换。

| 文件或检查点 | 首次 A/T 登记 | 后续 R 变更 |
|---|---|---|
| `SPEC.md`、`spec.lock.json`、`capabilities.lock.json` | `can_dispatch.v1`，`carton.check`，本地名 `can_dispatch`。`itemId → get_stock_items(id)` 一次。`quantity` 为每箱件数，正整数。允许门槛为 2 或 3 | 全部冻结 |
| `Carton.Host/Program.cs` 和 `CheckStock.cs` | 对齐工具名、描述、声明和结果白名单。可见返回 `ready` 或 `short`，不可见返回 `not_visible`。保留原行校验 | 冻结，原始 SDK 快照须字节相同 |
| `Carton.Domain/StockPolicy.cs` | 正数条件下判断 `available / required >= CartonThreshold`，初始常量 2。避免 Int32 乘法溢出 | 仅把常量 2 改为 3 |
| `Carton.Tests` | SDK 固定例用 8 件、每箱 2 件，两版均可出货。独立测试用 `(long)quantity * cartons`，通过 `FIXTURE_CARTONS` 传入预期门槛 | 使用同一套测试。另用 2 件、每箱 1 件区分 A、B、回退 A，依次应为 `ready → short → ready` |

将后续命令的项目名、服务名、文件名和测试变量替换为本表对应值。规则任务使用 `carton__can_dispatch` 和 `Carton.Domain/StockPolicy.cs`。先用相同预期跑基线，再按新预期跑候选。**固定快照证明契约稳定，区分向量证明规则确实改变。** 换成其他业务时也要同时准备这两类证据。

## 3. 从空仓创建单工具服务

下面的 **Reserve 演练** 从一套独立的 NuGet 包开始。按编号在同一个全新 PowerShell 会话执行。起始目录只需有已核验的 `feed/`，不要在平台仓库或其他仓库内操作。示例创建唯一工作目录，任务、缓存、工具、测试证据与成品均保留在业务仓外。所有数据均为合成数据。

### 3.1 安装和生成

```powershell
# 演练 01
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$feed = (Resolve-Path ./feed).Path
$env:MCP_BUSINESS_FEED = $feed
$work = (New-Item -ItemType Directory -Path (Join-Path $PWD ("lab-" + [guid]::NewGuid()))).FullName
$env:DOTNET_CLI_HOME = $work
$env:NUGET_PACKAGES = "$work/cache"
$version = '1.0.0-preview.1'
Set-Location $work
dotnet --list-sdks
git --version
dotnet new install "$feed/GenericMcp.Business.Templates.$version.nupkg"
dotnet tool install GenericMcp.Business.Cli --version 1.0.0-preview.2 --tool-path "$work/tools" --source $feed
dotnet new genericmcp-business -n Reserve --service reserve -o consumer
Set-Location "$work/consumer"
git init -q
Get-Content SPEC.md, AGENTS.md, spec.lock.json, capabilities.lock.json
```

`-n Reserve` 决定项目名前缀，`--service reserve` 决定服务身份。生成后的 `consumer/` 就是独立仓根。模板自带库存样例，更换服务名不会自动生成新的业务语义。

| 位置 | 职责 | 规则任务边界 |
|---|---|---|
| `Reserve.Domain/StockPolicy.cs` | 纯函数，只处理标量、比较和业务决策 | 本例唯一允许修改的文件 |
| `Reserve.Host/Program.cs` | 工具名、说明、参数验证、结果白名单及绑定 | 冻结 |
| `Reserve.Host/CheckStock.cs` | 调用 `ISingleRead`，核对返回行、转换为领域输入 | 冻结 |
| `Reserve.Tests/` | 单次读取、非法输入、真实 SDK 快照和规则边界测试 | 保留原测试。只能按任务增加新测试文件 |
| 仓根规范、Schema、依赖、构建文件和项目包锁 | 约束 AI、SDK、能力和构建 | 冻结 |

### 3.2 把需求写成可审查的契约

示例需求为“核对可见库存扣除所需数量后是否仍保有批准的安全库存”。服务名用 `^[a-z][a-z0-9]{0,23}$`，本地工具名用 `^[a-z][a-z0-9_]{0,63}$` 且不可含双下划线。请平台查重并排除 `generic`、`gateway`、`delegation` 等保留名。

| 合同项 | 本例 |
|---|---|
| 服务、内部受众、换票 scope | `reserve`、`reserve-mcp`、`reserve.check` |
| 本地工具与对外名称 | `check_stock_v2` 与 `reserve__check_stock_v2`。双下划线由目录组合 |
| 输入 | 必填 `itemId` 为非空 UUID，`quantity` 为 1 到 2147483647 的整数。不接受额外字段 |
| 只读映射 | 仅一次 `get_stock_items`，传入 `id = itemId`。数量只用于本地比较。需平台确认现有库存投影和数据读取权限 |
| 可见行 | 校验返回的 `id` 与请求一致，`available` 为非负整数。仅输出 `sufficient` 或 `insufficient` |
| 不可见与错误 | 不存在或无权查看统一为 `not_visible`。错行、字段损坏、读取失败均按错误处理，不伪装为库存不足 |
| 输出 | 仅 `result` 和宿主生成的 `traceId`。不返回原行、令牌、私有字段或原始异常 |
| 可变规则 | `available - quantity >= 安全库存量`。本次允许值为 5 或 10，初始为 5。库存 12、需求 2 始终满足，库存 1、需求 2 始终不足 |

对其他业务，先做同样的契约表。将 `capabilities.lock.json` 中的 `service/scope/tools` 与宿主的 `Workload(service, scope, tool, target)` 对齐。工具方法用 `ReadOnly = true` 并校验参数集合，在 `BusinessExecution.RunAsync` 绑定原始 UUID 和输出白名单。适配器通过 `reader.ReadAsync(原始UUID, ct)` 取得一次结果，校验后只把必要值传给 Domain。用 `CancellationToken` 传递取消，不捕获后重试。身份、换票、限流、审计、跟踪由宿主处理。测试必须实际观察发出的请求，不能只复述登记表。

### 3.3 创建 v2 基线并冻结

**只在尚未登记的全新模板执行一次。** 这是模拟已批准的 A/T 初始化。已有 `check_stock` 的 v1 契约承诺“库存等于需求即充足”，直接增加保留量会破坏原语义。已上线的 v1 应保留，另行审批新工具并安排迁移。禁止对已冻结业务执行以下替换。

```powershell
# 演练 02
$rule = 'Reserve.Domain/StockPolicy.cs'
$hostFile = 'Reserve.Host/Program.cs'
$catalogTest = 'Reserve.Tests/CatalogTests.cs'
function Set-ReserveFixtureText([string]$Path, [string]$Old, [string]$New) {
    $text = Get-Content -LiteralPath $Path -Raw -Encoding utf8
    if (!$text.Contains($Old)) { throw "模板或基线不匹配 $Path" }
    $text.Replace($Old, $New) | Set-Content -LiteralPath $Path -NoNewline -Encoding utf8NoBOM
}
foreach ($file in $hostFile, $catalogTest, 'capabilities.lock.json') {
    Set-ReserveFixtureText $file 'check_stock' 'check_stock_v2'
}
Set-ReserveFixtureText $hostFile '满足所需数量' '满足所需数量及获批安全库存'
Set-ReserveFixtureText $catalogTest 'available = 2 }' 'available = 12 }'
Set-ReserveFixtureText $catalogTest '[InlineData(2, "sufficient")]' '[InlineData(12, "sufficient")]'
Set-ReserveFixtureText $rule 'available >= required' 'available - required >= 5'
Set-ReserveFixtureText 'spec.lock.json' 'check_stock.v1' 'check_stock_v2.v2'
Set-ReserveFixtureText 'SPEC.md' '库存等于需求时充足。' '库存减需求达到获批安全库存量时充足。可变值仅 5 或 10。'
Get-Content capabilities.lock.json, spec.lock.json
```

为避免“快照相同但没改对阈值”，在冻结前加入独立行为测试。下列演练用环境变量将预期值传给**测试项目**，Domain 不读环境。真实 CI 由受保护任务决定预期值，不能让候选实现决定自己的答案。

```powershell
# 演练 03
@'
using GenericMcp.Business.Testing;
using System.Text.Json;

public sealed class ReserveVectors
{
    [Fact]
    public async Task ApprovedBoundary()
    {
        var floor = int.Parse(Environment.GetEnvironmentVariable("FIXTURE_RESERVE")!);
        Assert.True(floor is 5 or 10);
        var id = Guid.NewGuid();
        var context = new GenericMcp.Business.Testing.TestContext(new string('b', 32));
        var ct = Xunit.TestContext.Current.CancellationToken;
        foreach (int need in new[] { 1, 2, 15, int.MaxValue })
        foreach (int stock in Enumerable.Range(0, 30).Append(int.MaxValue))
        {
            var fixture = new SingleReadFixture(id, JsonSerializer.Serialize(new { id, available = stock }));
            var actual = await new CheckStock(fixture).ExecuteAsync(new(id, need), context, ct);
            var expected = (long)stock >= (long)need + floor ? "sufficient" : "insufficient";
            Assert.Equal(expected, actual.Result);
            Assert.Equal(1, fixture.Calls);
        }
        var invalid = new SingleReadFixture(id, "null");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new CheckStock(invalid).ExecuteAsync(new(id, 0), context, ct));
        Assert.Equal(0, invalid.Calls);
    }
}
'@ | Set-Content Reserve.Tests/ReserveVectors.cs -Encoding utf8NoBOM
$env:FIXTURE_RESERVE = '5'
$env:MCP_CATALOG_OUTPUT = "$work/baseline"
dotnet restore Reserve.slnx
dotnet restore Reserve.slnx --locked-mode
dotnet test Reserve.slnx -c Release --no-restore -warnaserror
$baseline = "$work/baseline/reserve.json"
$snapshot = (Get-FileHash $baseline -Algorithm SHA256).Hash.ToLowerInvariant()
Get-Content $baseline -Raw
git status --short
```

**验收点**　检查三份包锁和已解析版本，确认无平台项目引用、仓外绝对路径或凭据。`reserve.json` 应包含 `workload`、只读 `tools` 和 `samples.check_stock_v2`。检查成功输入、拒绝输入、脱敏结果、嵌套 `lookup.name` 及唯一参数 `id`。本例要求 `id` 等于原始 `itemId`，快照中的动态跟踪值由测试规范化。核对后提交。

```powershell
# 演练 04
git add -- .
git diff --cached --stat
git commit -m "Register reserve visibility and safety stock contract v2"
$base = git rev-parse HEAD
if (git status --porcelain --untracked-files=all) { throw '基线仓不干净' }
"base=$base"
"snapshot=$snapshot"
```

首次上线者在这里就可直接按第 5.2 节打包当前提交并走 A/T 登记。第 4 节模拟基线获批后收到新任务。演练中的 Git 提交、摘要和任务文件没有生产审批效力。

## 4. 在已批准的基线上改一条规则

### 4.1 领取并核对外部任务

示例任务 `INV-042` 要把安全库存量从 5 提到 10。需求量为 2 时，可见库存 7 和 11 从满足变为不足，12 刚好满足。只有差额在 5 到 9 之间的结果可以改变。不可见、非法参数、固定样例和读取次数不变。

实际项目从任务系统领取独立保存的原始 JSON，使用受信的工具目录和包源。先在干净克隆中核对 `HEAD` 与批准的 `base`，按批准的旧预期复测原始快照。

**从已有 Reserve 仓开始**。跳过演练 01～05。在独立工作目录准备 `feed/`、从可信包安装的 `tools/mcpbiz`、原始 `INV-042.json` 和干净的 `consumer/` 克隆。在 `consumer/` 根执行下面这段。由任务系统在会话中提供独立核准的 `APPROVED_TASK_SHA256`。本例仅适用于同一 v2 契约和从 5 到 10 的任务，其他业务须替换仓名、路径、向量及差异断言。

```powershell
# 已有仓的入口，不与演练 01～05 重复执行
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$work = (Resolve-Path ..).Path
$env:MCP_BUSINESS_FEED = (Resolve-Path "$work/feed").Path
$env:NUGET_PACKAGES = "$work/cache"
$rule = 'Reserve.Domain/StockPolicy.cs'
$taskFile = (Resolve-Path "$work/INV-042.json").Path
$taskHash = (Get-FileHash $taskFile).Hash.ToLowerInvariant()
if ($taskHash -cne $env:APPROVED_TASK_SHA256) { throw '任务摘要未获确认' }
$approved = Get-Content $taskFile -Raw | ConvertFrom-Json
$snapshot = $approved.snapshot
if ((git status --porcelain --untracked-files=all) -or (git rev-parse HEAD) -cne $approved.base -or
    $approved.changeClass -cne 'R' -or $approved.service -cne 'reserve' -or
    $approved.tool -cne 'reserve__check_stock_v2' -or $approved.allowedFiles.Count -ne 1 -or
    $approved.allowedFiles[0] -cne $rule) { throw '仓库、任务或允许范围不匹配' }
$env:FIXTURE_RESERVE = '5'
$env:MCP_CATALOG_OUTPUT = "$work/baseline-$([guid]::NewGuid())"
dotnet restore Reserve.slnx --locked-mode
dotnet test Reserve.slnx -c Release --no-restore -warnaserror
if ((Get-FileHash "$env:MCP_CATALOG_OUTPUT/reserve.json").Hash.ToLowerInvariant() -cne $snapshot) {
    throw '基线与批准快照不符'
}
```

核对任务的能力映射与第 3.2 节完全一致，确认只读一次且不修改宿主，再从演练 06 继续。

**从空仓演练继续**。下面生成任务的代码只用于本地演练，真实任务不能由候选提交反推。

```powershell
# 演练 05
$taskFile = "$work/INV-042.json"
$task = [ordered]@{
    specVersion = '1.0'
    taskId = 'INV-042'
    changeClass = 'R'
    base = $base
    service = 'reserve'
    tool = 'reserve__check_stock_v2'
    snapshot = $snapshot
    allowedFiles = @('Reserve.Domain/StockPolicy.cs')
    capabilities = @(@{ target='get_stock_items'; from='itemId'; to='id'; maxCalls=1 })
}
$task | ConvertTo-Json -Depth 6 | Set-Content $taskFile -Encoding utf8NoBOM
$approved = Get-Content $taskFile -Raw | ConvertFrom-Json
if ((git rev-parse HEAD) -cne $approved.base -or $snapshot -cne $approved.snapshot) {
    throw '基线不匹配，停止并重新领取任务'
}
$taskHash = (Get-FileHash $taskFile -Algorithm SHA256).Hash.ToLowerInvariant()
Get-Content $taskFile
```

`base` 是业务仓 40 位小写提交号。`snapshot` 是批准的原始 SDK 文件字节的 SHA-256，不能格式化后重算。`taskHash` 另算任务文件原始字节摘要。两者都不是镜像摘要。JSON 的键名、大小写和结构须与 `task.schema.json` 一致，不得加审批、自然语言、隐藏向量或密钥字段。业务目标及批准记录由外部系统另行关联。`tool` 写对外全名，`target` 写现有下游本地名。

### 4.2 只改允许的领域文件

本例的冻结向量已覆盖新旧边界。在真实仓可另加任务明确列出的 `Reserve.Tests/新文件.cs`，不可改原测试。R 至少要修改一个原有 `*.Domain/*.cs` 文件，测试只能新增，不支持删除、重命名、嵌套目录或链接。禁止用额外配置绕过限制。

```powershell
# 演练 06
$env:FIXTURE_RESERVE = '10'
$env:MCP_CATALOG_OUTPUT = "$work/candidate"
$old = Get-Content $rule -Raw
if (!$old.Contains('available - required >= 5')) { throw '预期的旧规则不存在' }
$old.Replace('available - required >= 5', 'available - required >= 10') |
    Set-Content $rule -Encoding utf8NoBOM -NoNewline
git diff -- $rule
dotnet restore Reserve.slnx --locked-mode
dotnet test Reserve.slnx -c Release --no-restore -warnaserror
$candidateSnapshot = (Get-FileHash "$work/candidate/reserve.json").Hash.ToLowerInvariant()
if ($candidateSnapshot -cne $approved.snapshot) { throw '固定契约漂移' }
git add -- $rule
git commit -m "INV-042 Raise safety stock from 5 to 10"
git diff --name-status $approved.base HEAD
if (git status --porcelain --untracked-files=all) { throw '存在未提交内容' }
```

核对差异恰为 `M Reserve.Domain/StockPolicy.cs`。这里使用减法，因为两个输入都在非负的 Int32 范围内。直接计算 `required + 10` 在最大值附近可能溢出。领域项目只做纯计算，禁止网络、文件、数据库、环境、进程、反射、令牌、线程和后台工作。

## 5. 验证与打包

### 5.1 规则验证器

在独立业务仓根执行，保留标准输出与退出码。验证器只看 Git 已提交内容，从提交导出、锁定还原、构建、检查领域程序集，先跑受保护测试，再验证快照与映射，最后跑获准新增的测试。它不会替你审批任务、签名镜像或发布服务。

```powershell
# 演练 07
$cli = Join-Path $work 'tools/mcpbiz'
$prior = $PSNativeCommandUseErrorActionPreference
try {
    $PSNativeCommandUseErrorActionPreference = $false
    $raw = & $cli verify --task $taskFile --format json
    $exit = $LASTEXITCODE
} finally {
    $PSNativeCommandUseErrorActionPreference = $prior
}
$raw | Set-Content "$work/verify.json" -Encoding utf8NoBOM
$raw
$result = $raw | ConvertFrom-Json
if ($exit -ne 0 -or $result.code -ne 0 -or $result.status -cne 'PASS' -or
    $result.taskId -cne $approved.taskId -or $result.taskHash -cne $taskHash -or
    $result.commit -cne (git rev-parse HEAD) -or $result.snapshot -cne $approved.snapshot -or
    $result.changes.Count -ne 1 -or $result.changes[0] -cne $rule) {
    throw "停止交付，检查 $work/verify.json"
}
```

| 退出码 | 本版 CLI 状态 | 处理 |
|---|---|---|
| 0 | `PASS` | 核对报告绑定的提交、任务、差异和快照，移交独立 CI |
| 2 | `REJECTED` | 检查越界差异、禁止 API、契约漂移、构建或测试失败。不能通过删测试放行 |
| 3 | `BLOCKED` | 任务不受支持或能力未获准。交回任务或平台负责人 |
| 4 | `BLOCKED` | 还原、运行环境、证据或命令不完整。修复后在同一批准基线上复验 |

`PATCH_ONLY` 是交接状态，CLI 不会据此签发 PASS。CI 应从受保护的任务源和包源重建，拒绝空报告、未知退出码、提交不一致和任何非零退出。不要只搜索输出里是否有 PASS 字样。

### 5.2 生成独立业务制品

首次登记可在演练 04 后执行。R 变更须先通过演练 07。保留与当前提交对应的 `FIXTURE_RESERVE` 测试预期。发布目录始终放在仓外，以免被打入下次构建。真实发布由受保护 CI 从干净提交重复以下步骤。

```powershell
# 演练 08
if (git status --porcelain --untracked-files=all) { throw '请使用干净提交' }
$commit = git rev-parse HEAD
$out = (New-Item -ItemType Directory -Path "$work/release-$commit").FullName
$env:MCP_CATALOG_OUTPUT = "$out/observed"
dotnet restore Reserve.slnx --locked-mode
dotnet test Reserve.slnx -c Release --no-restore -warnaserror
dotnet publish Reserve.Host/Reserve.Host.csproj -c Release --no-restore -p:UseAppHost=false -p:IncludeSourceRevisionInInformationalVersion=false "-p:PathMap=$($PWD.Path)=/_/reserve" -o "$out/app"
if (!(Test-Path "$out/app/Reserve.Host.dll")) { throw '缺少应用入口' }
if ((Get-FileHash "$out/observed/reserve.json").Hash.ToLowerInvariant() -cne $snapshot) {
    throw '发布快照与批准值不一致'
}
Get-FileHash */packages.lock.json, "$out/observed/reserve.json", "$out/app/Reserve.Host.dll" |
    Format-List Path, Hash
```

交付的是 `app/` 中的完整应用，入口为 `dotnet Reserve.Host.dll`。`dotnet publish` 只产生发布目录。CI 还要将它装入已批准的 .NET 10 ASP.NET 运行时镜像，生成唯一版本，推送到批准仓库，回读不可变摘要并绑定提交。已有服务不重打 SDK、Core、Generic 或其他业务镜像。

### 5.3 两个干净克隆如何证明宿主没变

不同绝对路径或提交元数据可能让同一份宿主源码生成不同的 DLL。只看 `git diff` 或 SDK 快照无法证明产物一致。**在首次 A 发布前确定统一的构建路径、SDK 版本、编译参数和入镜文件清单。** 例如 Carton 的 A、B 在各自仓根完成锁定还原后，用相同的虚拟根构建。在每个干净克隆中先将 `$dest` 设为仓外独立空目录。

```powershell
dotnet publish Carton.Host/Carton.Host.csproj -c Release --no-restore -p:UseAppHost=false -p:IncludeSourceRevisionInInformationalVersion=false "-p:PathMap=$($PWD.Path)=/_/carton" -o $dest
```

当禁用程序集信息版本中的提交后，必须另行在镜像标签、构建证明和发布台账绑定完整业务提交。已发版的 A 若未指定路径映射，先按原构建记录复现 A，再让 B 使用同一编译根。不要改写 A、覆盖旧标签，或把旧 DLL 手工复制进新发布目录。

以下检查示例覆盖两份发布目录中的 DLL 和 JSON。将 `$dirA`、`$dirB` 分别设为 A、B 的发布目录。平台还须校验实际入镜的完整文件清单、基础层、入口与配置，嵌套目录也要按相对路径逐一对比。

```powershell
$before = Get-ChildItem $dirA -File | Where-Object Extension -in '.dll','.json'
$after = Get-ChildItem $dirB -File | Where-Object Extension -in '.dll','.json'
if (Compare-Object $before.Name $after.Name) { throw '发布文件集合变化' }
$changed = @($before | Where-Object {
    (Get-FileHash $_.FullName).Hash -cne (Get-FileHash "$dirB/$($_.Name)").Hash
} | ForEach-Object Name)
if ($changed.Count -ne 1 -or $changed[0] -cne 'Carton.Domain.dll') {
    throw '预期只变更 Carton.Domain.dll，暂停发布并查明原因'
}
```

上例适用于确实改变业务程序集的单项目规则任务。发现宿主漂移时，先核对包锁、工具链、生成文件、源码路径和版本标记。修正编译条件后，使用最终待入镜程序集重跑受保护测试并复核原始快照，检查通过才允许推送。禁止直接放宽允许差异列表。

## 6. 同一服务接入两个只读工具

### 6.1 先复测独立 Partner 包

如果平台交付了 `Partner-F4.zip`，先对照交付方的 SHA-256，在独立目录解压，进入含 `consumer/`、`feed/` 与 `partner.json` 的 `partner-kit/`，另开 PowerShell 会话。此包使用自己的锁和包源，不能同名混装。以下命令不需要底座源码。

```powershell
# Partner 复验
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:MCP_BUSINESS_FEED = (Resolve-Path feed).Path
$env:NUGET_PACKAGES = "$PWD/cache"
$env:MCP_CATALOG_OUTPUT = "$PWD/observed-$([guid]::NewGuid())"
dotnet restore consumer/Partner.slnx --locked-mode
dotnet test consumer/Partner.slnx -c Release --no-restore -warnaserror
if ((Get-FileHash partner.json).Hash -ne (Get-FileHash "$env:MCP_CATALOG_OUTPUT/partner.json").Hash) {
    throw '双工具 SDK 快照发生漂移'
}
```

预期 4 项测试通过且快照一致。这是参考消费项目的复验。正式独立交付还要用自己的业务仓、契约、提交和证据完成平台登记。

### 6.2 从新模板建立自己的双工具绑定

1. 在新的独立目录按演练 01 生成服务。以 `-n Partner --service partner` 为例，保留 `GenericMcp.Business.Sdk`。在 `Directory.Packages.props` 的 `ItemGroup` 增加 `<PackageVersion Include="GenericMcp.Business.Hosting" Version="[1.0.0-preview.2]" />`，在 `Partner.Host.csproj` 增加 `<PackageReference Include="GenericMcp.Business.Hosting" />`。版本需事先批准。
2. 用本服务的工具替换模板初始样例。定义 `spec.lock.json` 和 `SPEC.md` 的契约、版本及登记模式。`capabilities.lock.json` 为每个工具写一条记录，例如下表。每条另含 `to: id`、`maxCalls: 1`、`readOnly: true`。不可将两个工具都绑定到第一条规则。
3. 使用 `WorkloadHost.Run<PartnerTools>(WebApplication.CreateBuilder(args), suite)`。`suite` 是 `new ReadSuite("partner", "partner.check", orderBinding, stockBinding)`。每条 `ReadBinding` 依次给出本地名、来源字段、目标、受限读取器工厂和专属结果校验函数。工厂返回 `IBusinessTool<Guid, ReadAnswer>`，每次只使用传入的 `ISingleRead`。领域函数只根据已核验且获准的标量做决策。
4. 工具类标记 `[McpServerToolType]`，注入 `ReadDispatch`。每个方法显式设置 `[McpServerTool(Name = "本地名", ReadOnly = true)]`。签名必须为对应名称的单个 `Guid` 参数和 `CancellationToken`，将原值传给 `dispatch.InvokeAsync`。禁止自行按请求中的目标字符串选择能力。
5. 逐个补齐实际 SDK 列表、调用、输出、下游查找、非法参数、身份与审计测试。按第 3 节的首次还原、锁定还原和测试顺序生成 `partner.json`，在新服务批准后冻结。发布时按第 5.2 节替换项目名、路径和快照，不沿用 Reserve 的环境变量。

| 本地工具 | 绑定参数 | 唯一允许的下游调用 | 结果白名单 |
|---|---|---|---|
| `order_seen` | `orderId` | `get_orders(id = orderId)` | `order_visible`、`not_visible` |
| `stock_seen` | `itemId` | `get_stock_items(id = itemId)` | `stock_visible`、`not_visible` |

两者共用 `partner-mcp` 受众、`partner.check` 换票 scope 和服务资源预算。工具授权、允许参数、目标、结果与审计路径逐项区分。平台为每个工具分别注入 `Audit:Tools:<本地名>:Key`，不得与服务证明或其他工具复用。

### 6.3 让双工具支持独立规则变更

**首次登记时确定规则归属。** 第 6.1 节的历史 Partner 共用一个领域项目，仅可复验登记与退出。已有共享 Domain 的服务需先单独审批拆分、复测工具映射并重建基线。不能把拆分、升级依赖和调整阈值放进一张 R 单。

v4 和 v5 包均提供 `dual-starter/`，已将示例拆成两个项目。将它的全部内容（含隐藏文件）复制到空业务仓。不要与第 6.1 节的项目混放。先替换示例身份、路径、命名空间、能力映射、业务函数、输出白名单、审计路径及测试，再按第 3 节初始化锁和基线。以下是具体约束。

| 文件 | 双工具约束 |
|---|---|
| `<项目>.slnx` | 一个 Host、一个 Tests、两个独立的 `<项目>_<本地工具名>.Domain` 项目。项目目录、工程文件和程序集名使用同一前缀。两份规则均为纯函数，彼此不引用 |
| Host | 每个 `ReadBinding` 固定调用其对应的领域函数。不可根据输入切换处理器。首次评审分别追踪两个调用路径，检查没有共享可变规则状态。固化结果白名单，包括获准的所有边界结果 |
| `capabilities.lock.json` | 两条完整记录，服务与 scope 对应。工具名唯一，两个 UUID 来源字段不同且不允许只以大小写区分。每项只允许一次按 id 读取 |
| `task.schema.json` | 用双工具样例的 1.1 版本。每张 R 单一个公开名、一条能力、一个领域目录。只准修改直接位于目录中的已有普通 C# 文件。禁止新增测试、变更锁或在白名单中夹带同伴路径 |
| 受保护测试 | 固定样例用于两版完整 SDK 快照逐字节对照。另用能区分 A/B 的独立向量验证阈值，覆盖另一工具、不可见行、错误 UUID、跨字段和混参拒绝。向量与预期由任务系统提供 |

例如 Depot 在首次登记时使用以下 `spec.lock.json`。仅替换契约标识时，需同步更新本业务的规范。

```json
{"specVersion":"1.1","sdk":"1.0.0-preview.1","hosting":"1.0.0-preview.2","verifier":"1.0.0-preview.2","contract":"depot.v1"}
```

**领取任务。** 示例选择第二个工具。不能以工具在数组中的位置推断归属。外部任务系统提供下列原始文件以及独立批准的摘要，其他服务应使用自己的真实基线、工具和哈希。

```json
{
  "specVersion": "1.1",
  "taskId": "DEPOT-2",
  "changeClass": "R",
  "base": "ac3b84cbb5ee898a7fc983c256b7909fa577ffdb",
  "service": "depot",
  "tool": "depot__stock_signal",
  "snapshot": "e1107b60719735cc53bc3a17ad043d55d5e06cb668e2c0eb02d7f5bee294d6fa",
  "allowedFiles": [
    "Depot_stock_signal.Domain/Policy.cs"
  ],
  "capabilities": [
    {
      "maxCalls": 1,
      "to": "id",
      "from": "itemId",
      "target": "get_stock_items"
    }
  ]
}
```

**独立复验。** 只修改 `Depot_stock_signal.Domain/Policy.cs` 的补货条件，从 `available >= 2` 改为 `available >= 3`。使用第 5.1 节的验证流程，将命令中的任务文件和变更断言换为上例。两次构建使用独立干净克隆、相同编译根映射和同一套已批准包。示例中 `EXPECTED_STOCK_AT_TWO` 是测试进程读取的预期值，A 设为 `stock_ok`，B 设为 `replenish`，必须在运行测试和验证器前由 CI 注入。禁止在运行宿主中使用此变量。固定 SDK 样例使用库存 10，两版都返回 `stock_ok`。缺少边界复验时不能仅凭快照通过发布。

按第 5.3 节对照镜像应用层，把唯一允许变化的程序集设为 `Depot_stock_signal.Domain.dll`。若 `Depot_order_route.Domain.dll`、Host、其他依赖或配置不同，立即停止。核验第 7 节六个文件后，平台按下面的 `acceptance.json` 逐工具执行。任务的 `tool` 与 `rule.tool` 必须逐字相同。参数对象只列额外参数，此处两个 UUID 由平台按绑定注入。

```json
{
  "version": 1,
  "service": "depot",
  "scope": "depot.check",
  "isolation": "read-v1",
  "revisions": [1,24,31],
  "tools": [
    {"name":"order_route","from":"orderId","target":"get_orders","arguments":{},"expected":"dispatch_queue","missing":"not_visible"},
    {"name":"stock_signal","from":"itemId","target":"get_stock_items","arguments":{},"expected":"stock_ok","missing":"not_visible"}
  ],
  "rule": {"tool":"depot__stock_signal","expected":"replenish"}
}
```

**判定与回退。** 同一对单工具 PAT 贯穿 A、B、回退 A。每轮各自只见一项，互调和直接调下游都应被拒绝。库存为 2 时应依次返回 `stock_ok → replenish → stock_ok`。订单路由始终返回 `dispatch_queue`，两项不可见结果都保持 `not_visible`。两次滚动窗口分别实调同伴、Generic 与独立订单 MCP。任何非目标漂移都要中止、保留台账并按第 10 节对账。不得通过放宽授权或重发目录解决。

这里独立发布的单元是业务服务镜像。单工具只拥有自己的源码和规则程序集。两工具仍共用一个服务的进程、Pod、资源预算和滚动窗口。如果要求各自单独重启、限流或抗进程故障，应在首次登记时设计为独立服务并重新核准容量。

### 6.4 两个工具各自运行、发版和恢复

**选择方式。** 要求单个工具停机时同伴仍能服务，选交付契约 `version: 2` 和 `tool-v1`。用户仍从同一个 MCP 入口获取工具。业务团队持有一份逻辑业务登记、两个独立的工具仓和两条构建流水线。每个工具都有自己的进程、Deployment、Pod、Service、网络策略、证书、换票受众、工作负载证明、审计密钥、镜像及预算。第 6.3 节的共享宿主方案继续使用交付契约 v1，仅适用于允许两个工具一起重启的场景。

**先决定名称。** 逻辑名用 1～19 位小写字母和数字，以字母开头。平台用固定后缀 `unit1`、`unit2` 区分两个登记身份。后缀是首次审批时确定的稳定槽位，不能按数组位置重新编号。平台保留这些后缀给独立工具。Depot 的对应关系如下。

| 归属 | 对外工具 | 换票 scope | 受众 | 唯一读取 |
|---|---|---|---|---|
| Depot 订单分派 | `depotunit1__order_route` | `depotunit1.check` | `depotunit1-mcp` | `orderId → get_orders(id)` |
| Depot 库存补货 | `depotunit2__stock_signal` | `depotunit2.check` | `depotunit2-mcp` | `itemId → get_stock_items(id)` |

从共享服务迁移时，旧的 `depot__…` 公开名和 `depot.check` 授权不能沿用。先做 A/T 评审，盘点调用方、更新工具选择与配置、安排重新授权和回退窗口。新旧服务同时在场须按并集验算预算。这里的默认预算不支持旧 Depot、新工具对和订单对照同时运行。示例使用空白隔离环境，未执行生产原地迁移。

**从空仓操作。**

1. 两次按第 3 节使用单工具模板，分别以 `-n Route --service depotunit1` 和 `-n Signal --service depotunit2` 创建独立仓根。也可以从 v5 指南包 `tool-starter/` 下的两个源码目录开始。若从原始单工具模板开始，在首次 A/T 审批时将 `SPEC.md` 的 B15 档位改为 `tool-v1`，并按实际批准的验证器版本更新 `spec.lock.json`。每个仓独立执行 Git 初始化、锁定还原、测试、提交和发布。不要交叉引用项目，也不要复制另一工具的 DLL。
2. 每个 Host 仅声明一个本地工具。限定自己的 UUID 字段、单次行读取和结果白名单，分别导出 `depotunit1.json`、`depotunit2.json`。在各仓固化契约和锁。首次接入交两份独立 A 镜像证明。由独立 CI 核验制品来源、入口、唯一宿主和实际镜像内容。
3. 每张 R 任务使用单工具 `specVersion: "1.0"`，因为目标仓只包含一个工具。它与业务交付包的 `version: 2` 各有用途。按第 5 节使用已批准的 `mcpbiz`，将任务、报告、提交和目标工具名绑定。此档只许修改目标仓已有 Domain 文件。禁止同伴仓变更、扩大白名单和修改服务映射。
4. 示例只将库存补货线由 2 提至 3。库存仓 CI 将测试预期 `EXPECTED_STOCK_AT_TWO` 在 A 设为 `stock_ok`，在 B 设为 `replenish`，固定样例库存为 10。批准的业务差异只涉及 `Signal.Domain/StockPolicy.cs` 和 `Signal.Domain.dll`。订单镜像直接复用原摘要。
5. 将下表所列数据放入干净的交付目录，交给平台的同一条 `inspect → stage → run` 流程。交付方不能提供集群命令、SQL、故障脚本或目标地址。

```json
{
  "version": 2, "service": "depot", "isolation": "tool-v1", "revisions": [1,41,47],
  "tools": [
    {"unit":"depotunit1","name":"order_route","from":"orderId","target":"get_orders","arguments":{},"expected":"dispatch_queue","missing":"not_visible"},
    {"unit":"depotunit2","name":"stock_signal","from":"itemId","target":"get_stock_items","arguments":{},"expected":"stock_ok","missing":"not_visible"}
  ],
  "rule": {"tool":"depotunit2__stock_signal","expected":"replenish"}
}
```

| 文件 | 内容 |
|---|---|
| `acceptance.json` | 一份逻辑登记，两个不同本地工具和固定身份，现场预期和三个递增目录版本 |
| `<unit>.sdk.json` × 2 | 从各工具独立导出的原始快照按身份重命名，保留原始字节 |
| `<unit>.a.json` × 2 | 分别按第 7.2 节生成的单工具证明，只改文件名，不改内部结构 |
| `<目标 unit>.b.json` | 只有目标工具提供第二份证明。所有镜像必须使用不同的不可变摘要 |
| `task.json`、`verify.json` | 目标仓的外部原始任务及 CLI 报告。`service` 取工具身份，`tool` 必须和 `rule.tool` 一致 |

只做登记与退出时令 `rule` 为 `null`，交前五份文件。完整演练交八份文件，包含受控故障注入。该通道仅限获批隔离环境。未获得故障审批时不得运行完整演练，不能把登记通过当作故障隔离通过。

**预算与验收。** 每个工具常驻 1 个副本，主容器 500m CPU、256 MiB、并发 1、每用户每分钟 6 次，独立边车限制委托并发为 1。使用 `Recreate`，无滚动增量副本。目标工具在升级和回退时会短暂不可用。平台不得为消除目标停机擅自增开副本。连同订单对照，热点池峰值 4，按两代分钟配额合计 48。CPU 和内存还要按含边车的 Pod 实际值核对命名空间余量。

受控演练先删除目标 Pod 并核对替代 Pod 的 UID，再将目标副本缩为零，实调失败后采样 Generic、订单和同伴。恢复至原摘要，保持同一对 PAT 验证 A → B → A 的结果与互拒。退出时两个身份一起从目录撤出，先验证旧 PAT 和旧摘要失效，再清理两套资源、保留历史追踪。发生异常先停止推进，优先恢复原副本并对账。不要为目标工具重启其他业务或重发公共镜像。

## 7. 提交平台登记申请

准备一份可独立复核的交付目录。下列结构是交接建议，平台只从证据目录读取已批准名称的 SDK 数据文件。不要把整个工作区交给平台采集器执行。

```text
交付目录/
  observed/reserve.json       SDK 测试产生的原始字节
  contract/                   SPEC、两个规范锁、输入输出及错误向量
  build/                      业务提交号、各项目包锁、依赖清单与制品摘要
  tests/                      测试报告、拒绝反例、对照结果
  rule/                       仅 R 附原始外部任务引用、任务摘要和 verify.json
  release/                    审批引用、镜像摘要、环境和回退目标
```

业务源码放在自己的 Git 仓。允许独立 CI 按指定提交拉取。**所有材料先脱敏**，禁止携带真实令牌、私钥、用户行、环境配置、凭据文件、缓存和完整构建环境转储。测试快照只用合成值，原始 SDK 文件不得事后编辑。

下面可复制到工单。登记单和 CLI 的 `task.json` 是两种输入。未确定的内容标记待批，不允许编造。

```text
类型与环境     A + T，隔离验收。负责人、审批人、时间窗、通知与退出联系人待填
服务与契约     reserve / check_stock_v2.v2 / reserve__check_stock_v2
业务用途       仅判断当前用户可见库存是否满足数量和批准的安全库存
身份与能力     reserve-mcp / reserve.check / get_stock_items(itemId → id) / 1 次
数据前提       已有库存行读取、字段 id 和 available、现有行权限，禁止新增列
公开结果       sufficient / insufficient / not_visible 和 traceId
未授予操作     直读、列表、导出、写入、第二次读取
资源与对照     read-v1 或 tool-v1，列明受影响时间窗、Generic 和另一业务的正常流量及预算
证据引用       业务仓地址和完整提交、包锁摘要、SDK 文件及摘要、测试报告
镜像与回退     不可变镜像、构建来源、前一兼容版本或首次接入的撤出方案
签收条件       首次授权、负例、审计对账、原服务不变、撤权及排空证明
```

平台收到后负责以下工作。业务 AI 只核对回执，不直接改平台仓。

- 校验 `<service>.json` 为不超过 1 MiB 的常规 UTF-8 JSON 文件，拒绝链接、重复键、缺件和摘要漂移。采集器接收 `--evidence` 目录，既有服务证据由平台合并。独立复核 `workload`、`tools`、`samples`、实际参数及读取行为。
- 在受保护登记 `partners.v1.json` 中批准 `service`、`scope`、`tools[{name,from,target}]`、`snapshotSha256` 和发布序列。在 `isolation-services.json` 中独立批准 `read-v1` 或成对的 `tool-v1`。拒绝顺带变更保留服务权限、映射、契约、镜像、数据投影或可见性。
- 配置证书、换票客户端、服务证明、逐工具审计凭据、网络和运行预算。业务方只交付逻辑名称和用途。应用提供内部 `/healthz` 与 `/mcp`，不能自行开放公网监听。用户通过批准的统一入口授权。
- 将业务提交、包锁、镜像与测试证据绑定到同一审批。反馈受审计划摘要、版本、目标环境、实测结果以及需要重新授权的范围。

### 7.1 交付机器可读的验收契约

F4 隔离环境已提供通用入口。新增业务只交数据。平台按数据生成隔离登记和工具探针，**无需修改平台验收脚本、底座代码或公共目录**。下文以分配额度服务 Ration 为例。它判断申请领用件数是否超过可见库存的一定比例。初始上限为 50%，规则变更后为 40%。现场合成库存为 2，申请 1 件，应先允许、再拒绝、回退后重新允许。

下表仅用于 v1 交付。v2 独立工具按第 6.4 节命名并组装。将文件放在一个新建的交付目录中。这个目录仅供自动验收，与上面的工单附件分开存放。文件均为 UTF-8 无 BOM、普通文件、各不超过 1 MiB。不能含重复键、链接、子目录、脚本或其他附件。

| 文件 | 谁出具 | 内容 |
|---|---|---|
| `acceptance.json` | 业务和平台复核 | 按下面的格式声明工具、测试输入、预期和批准的三个目录版本 |
| `sdk.json` | 独立 CI | `MCP_CATALOG_OUTPUT/<service>.json` 原始字节，仅改文件名 |
| `a.json` | 受信镜像构建方 | 基线 A 的提交、不可变镜像、包锁、快照及实际入镜文件清单 |
| `b.json` | 同上，仅 R | 与 A 同格式，必须是新的提交和镜像摘要 |
| `task.json` | 任务系统，仅 R | 批准的一张 R 单的原始字节，参见 4.1 和 6.3 |
| `verify.json` | 独立 CI，仅 R | `mcpbiz verify` 对 B 的原始成功报告，严格执行 5.1 的退出码检查 |

```json
{
  "version": 1,
  "service": "ration",
  "scope": "ration.check",
  "isolation": "read-v1",
  "revisions": [
    1,
    12,
    19
  ],
  "tools": [
    {
      "name": "allow_pick",
      "from": "itemId",
      "target": "get_stock_items",
      "arguments": {
        "units": 1
      },
      "expected": "within_cap",
      "missing": "not_visible"
    }
  ],
  "rule": {
    "expected": "over_cap"
  }
}
```

- `revisions` 由平台指定，固定为“接入前、接入、退出”三个递增整数，首项为 1，后两项不必连续。R 发布、回退在同一接入版本和 epoch 内完成。
- 每个工具提供本地名、来源 UUID 字段和唯一数据目标。`arguments` 只填其他必填的正整数业务参数，名称必须和 SDK 一致。没有其他参数时写 `{}`。不提供真实行 ID。平台按 `get_stock_items` 或 `get_orders` 选择合成行，自动注入 UUID，再以不存在的 UUID 核对 `missing`。结果码用小写字母开头，后接小写字母、数字或下划线。
- `expected` 是 A 在现场数据上的预期。`rule.expected` 必须能区别 A 和 B，且与不存在的结果不同。固定 SDK 样例另选两版结果相同的记录。不能从候选运行结果自动填充预期。
- 仅接入和退出时使用 `"rule": null`，只交前三个文件。允许一个或两个工具，各自填写一组输入输出。双工具会分别签发只选该工具的 PAT 并交叉拒绝。双工具 R 要求 `rule.tool` 显式指定公开名，单工具 R 仍只提供 `rule.expected`。进入完整规则演练必须提交全部六份文件。
- 新数据目标、字符串或复杂业务参数、写操作和超出两个工具的服务暂不在此隔离配置范围内。走独立的能力或平台演进申请。不要通过自定义脚本、SQL、地址、令牌、任意镜像路径或测试开关绕过入口。

### 7.2 从构建证明装配 A 和 B

两份证明的键必须恰好为 `commit`、`image`、`lock`、`snapshot` 和 `files`。下例供受保护构建任务使用。`$image` 是仓库回读的 `<registry>/<path>:<tag>@sha256:<digest>`，`$hostLock` 指向当前业务 Host 的 `packages.lock.json`，`$sdkFile` 指向这次复验的原始快照，`$payload` 是实际打入应用层的平铺文件目录，`$delivery` 为交付目录，`$slot` 为 `a` 或 `b`。在对应业务提交的仓根执行。

```powershell
if ($slot -cnotin 'a','b' -or (git status --porcelain --untracked-files=all)) { throw '要求干净提交和有效版本' }
$files = [ordered]@{}
foreach ($f in Get-ChildItem -LiteralPath $payload -Force | Sort-Object Name) {
    if ($f.PSIsContainer -or $f.LinkType) { throw '只接受平铺常规文件' }
    $files[$f.Name] = 'sha256:' + (Get-FileHash -LiteralPath $f.FullName).Hash.ToLowerInvariant()
}
[ordered]@{
    commit = git rev-parse HEAD
    image = $image
    lock = (Get-FileHash -LiteralPath $hostLock).Hash.ToLowerInvariant()
    snapshot = (Get-FileHash -LiteralPath $sdkFile).Hash.ToLowerInvariant()
    files = $files
} | ConvertTo-Json -Depth 4 | Set-Content "$delivery/$slot.json" -Encoding utf8NoBOM
```

`files` 必须包含 `<项目>.Host.dll`。单工具和 v2 每个独立工具使用同前缀的 `<项目>.Domain.dll`。共享宿主的双工具 R 要求两份 `<项目>_<本地工具名>.Domain.dll`，逐文件记录 `sha256:` 开头的小写摘要。A、B 文件集合相同，只能改变任务目标的领域程序集。其他两个摘要字段用 64 位小写十六进制，不带前缀。镜像构建方还须独立核验基础层、运行入口、制品来源和实际推送内容。校验程序核对受信证明之间的一致性，无法替代签名和审批。

交付完成后，业务团队只需接收批准摘要、隔离运行回执及退出证明。平台操作见 [通用自动化验收手册](业务MCP契约驱动自动化验收.md)。外发演练包中的业务指南可单独使用，不需要平台工具源码。

### 资源预算是准入条件

当前 `read-v1` 的每服务常规副本为 1，滚动时最多增加 1。每 Pod 并发 1、每用户每分钟 12 次，业务主容器上限 1 CPU 和 512 MiB。全部工具共享预算。边车委托读取并发 1，连接超时 2 秒、读取空闲超时 8 秒，禁用代理重试。

以下为共享宿主 `read-v1` 的核算方式。`tool-v1` 按第 6.4 节核算。按上线前后**服务并集**计算。两个业务同时滚动的并发峰值为 4，占用单个热点连接池 6 中的 4 个名额，保留 2。每用户分钟峰值为 48，Generic 限额 60，保留 12。当前配置不允许第三个服务直接并存。申请人应选择独立试点环境、先完成已批准的退出排空，或另走容量审批。不得增加共享池、绕过限流或擅停其他业务。

## 8. 发布、复验与隔离

| 检查点 | 首次接入或契约变更 | 已登记服务的 R 发布 |
|---|---|---|
| 发起 | 业务和数据审批，受审目录、身份、权限与网络计划 | 受保护 CI 对同一提交、外部任务和制品重新验证 |
| 目标 | 目录使用更高 revision，实际发布后回读 epoch、策略和归档摘要 | 只更新目标业务应用容器镜像。目录 revision、epoch、授权和非目标制品保持不变 |
| 授权 | 提前通知切换窗口。旧策略绑定的 PAT 应失效，按当前能力重新授权 | 使用同一枚未撤销且未过期的 PAT 发起新调用，不应因规则升级要求重新授权 |
| 失败 | 停止切流并对账，走新的受审目录修正或退出 | 先确认现场状态，再按第 10 节回退。禁止重发平台目录 |

### 业务团队如何发版

1. 在业务 CI 选择批准的业务提交，锁定还原、测试、导出 SDK 快照、生成制品，并从镜像仓回读 `仓库/服务@sha256:…`。仅标签、临时覆盖 DLL、可写应用挂载都不足以证明运行内容。
2. 首次接入提交第 7 节的登记单。R 发版向受保护发布通道提交 `service`、`image`、`commit`、`version`、`evidence`，最后一项为受信证据的 64 位小写 SHA-256。平台复核现场资源、环境台账和当前版本。业务仓不能持有台账写权限。
3. 要求发布方提供计划、独立审批引用和执行回执。R 的计划经 `propose → begin → reconcile`，执行前重读现场状态并校验 Deployment UID、资源版本、容器名和旧镜像。发布期间发生撤权、目录变化或另一次发布，旧计划应失效。
4. 在发布前、发布中及发布后执行第 9 节的对照。取得探针回执，确认台账已生效才关闭工单。后续平台发布也要保留最新获批业务镜像，不能恢复旧版本或已退出的服务。

没有受保护通道时，交付候选与阻塞原因，不在本机直接执行集群变更。新服务接入可能重载公共配置，不能承诺零中断。R 变更不得触发平台重建、重发公共包、数据库迁移或目录激活。

### 平台验收前的交接检查

请平台在隔离环境确认下面四点。任何一项缺失都要写入工单，业务方不自行修补底座。

1. 试点空间有独立名称与 UID，平台持有已批准的镜像锁、拉取身份和测试数据安装包。先离线核对所需 SQL、身份夹具、基础配置和依赖是否齐备。半初始化的空间不能充当干净起点。
2. 使用第 7 节的机器可读交付目录运行通用流程。检查回执中的服务集合、工具清单、审计映射、目录前序和撤出清单，禁止为新业务复制、渲染或修改脚本。
3. 登记前预留滚动容量。平台在 R 起点冻结共享资源、真实运行镜像、非目标 Pod UID、重启数、部署规格、授权和目录。资源配额若需调整，必须在基线采集前另行审批，不能在 R 切换中调整。
4. 准备一条能区分 A 与 B 的现场记录。先证明同一用户能按授权看到该记录。用只选目标工具的同一枚有效 PAT 重复调用，记录 A、B、回退 A 的预期和实测。另用有权的对照身份，在两次部署各自的开始与结束时间之内完成通用读取和非目标业务调用，留存时间戳。只测切换前后不能证明切换期间可用。

## 9. 在隔离环境验收

使用平台分配的测试用户、独立合成记录和已批准的 MCP 客户端。由平台提供统一入口、授权方式、可见与不可见记录的 UUID，以及未授权对照身份。不要把令牌粘贴给模型。下面是已完成 MCP 初始化后的一次工具调用示例。请用现场的可见测试行替换示例 UUID。

```json
{
  "jsonrpc": "2.0",
  "id": 1,
  "method": "tools/call",
  "params": {
    "name": "reserve__check_stock_v2",
    "arguments": {
      "itemId": "11111111-1111-4111-8111-111111111111",
      "quantity": 2
    }
  }
}
```

在客户端解析工具结果中的文本 JSON。若该行库存 12、预留 10，应得到 `result = sufficient` 和 32 位小写十六进制 `traceId`。输入 UUID 本身不能证明该行可见。下列任一必测项失败，停止放行并保留脱敏差异。

| 验收项 | 怎么测 | 通过判据 |
|---|---|---|
| 功能边界 | 固定需求量 2，检查库存 6、7、11、12、最大整数。另测 0 数量、空 UUID 和错行 | 预留 10 时前三项不足、后两项满足。非法参数不读取。错行不返回业务成功 |
| 可见性 | 访问自己、另一租户、不可见和不存在的行 | 可见行结果准确。不可见与不存在同为 `not_visible`，不泄漏私有字段 |
| 最小权限 | 先缺基础数据权，再通过批准的用户开通。个人访问令牌（PAT）仅选一个业务工具，调用 `tools/list` 和 `tools/call` | 缺权不可用。批准后只能发现和调用所选工具，直接读取与导出仍被拒绝。业务 scope 不代替数据权限 |
| 同服务双工具 | 为两个工具分别签发只选自身的 PAT。双向测试另一个工具、互换字段、同时传两个字段、两种底层直读 | 两次正例准确，十次反例均无成功结果。未授权通常为 403，缺参为 400，混参也可能为 MCP `InvalidParams` |
| 绑定与审计 | 平台测试人员用受控夹具核对错目标、换 UUID、重复兑换、交换审计键及伪造工具字段 | 反例全部失败。成功调用按同一 traceId 对账，能力检查、实际目标和业务工具各有独立 callId、结果及脱敏主体 |
| 故障与容量 | 在批准范围内模拟超时、取消、错误、审计不可达和短时突发，同时探测 Generic 与另一业务 | 无静默重试、越权或伪成功。记录样本数、p95、意外错误、重启数及审计缺口。按事先批准的预算判定 |
| 变更隔离 | 对照前后业务和公共镜像摘要、实际运行内容、包版本、非目标 Pod、部署规格、策略、目录与权限 | R 仅目标镜像和业务序号变化。A/T 单列获批配置变化与中断窗口。发现无关变动立即停发 |

历史 B15 的隔离测试口径为故障期 Generic 和非目标业务各至少 20 次，Generic 读取 p95 不超过 500 ms，库存核对 p95 不超过 2 s，意外错误均为 0，订单突发最多 8 并发。这些数值只适用于该次获批试验。新团队必须先确认自身场景和预算，不在共享生产环境发起故障演练。

## 10. 回退与退出

### 10.1 只回退一条规则

1. 暂停后续发布，记录失败计划、当前台账序号、业务提交、运行镜像、失败探针和时间窗。执行中断先让发布方查 `status`，未完成的 `reconcile` 先对账，不重复执行旧计划。
2. 从有验收回执的历史记录选择同一服务的兼容版本，核对活动策略、epoch、平台归档、契约、权限和包锁。若已改变，停止直接回滚，交平台重新评估兼容性。
3. 通过原发布通道提交带 `rollback` 历史业务序号的请求，引用旧的不可变镜像和对应证据。审批后生成**新的业务发布序号**。禁止重置台账、降级平台、恢复旧授权或覆盖原标签。
4. 使用原先仍有效的 PAT 发起新调用。例中库存 7、需求 2 应从 `insufficient` 恢复为 `sufficient`。确认 Generic、其他业务、目录、权限以及审计都符合回退前的约定。保留回执，并在下一次平台发布后复核此版本未被覆盖。

### 10.2 撤出服务或工具

| 顺序 | 执行方 | 动作与证据 |
|---|---|---|
| 1 | 业务方 | 提交 A 类退出单。列出环境、服务、工具、调用方、迁移期限、仍需保留的通用读取、历史审计、保留服务和回退联系人 |
| 2 | 平台方 | 停止目标入口新增调用，阻断旧授权签发与兑换，排空在途请求并按 traceId 对账。生成只保留获批能力的新目录，使用更高版本和新 epoch |
| 3 | 双方 | 在删除旧工作负载前验证旧工具不可用、旧 PAT 被拒、过期 `releaseDigest` 不能签发新令牌。隔离实测分别观察到旧 PAT 403、旧目录签发 409。新登录须建立自己的身份绑定 |
| 4 | 平台方 | 核实新目录和审计无缺口后执行该次退出清单，仅注销被移除的审计对。撤销目标身份、证书和凭据，清理不再使用的部署、Service、配置和网络规则。只退一个工具时保留仍在用的共享资源 |
| 5 | 双方 | 重新授权后核对目录，验证原有通用读取和其他业务，回查历史审计。留存注销回执和残留检查结果。重新接入另走审批，不能复用旧授权 |

仅删除镜像、缩容到零或应用新清单都不能证明已退出。未完成排空或审计对账时，保持入口停用并报告阻塞，不提前删除对账所需的资料。

## 11. 排错与最终交接

| 现象 | 优先核查 |
|---|---|
| 找不到模板、命令或包 | 确认 .NET 10 SDK、当前会话的 `DOTNET_CLI_HOME`、受信 `feed/` 的实际版本和 `tools/mcpbiz`。Partner 包只含复验依赖 |
| 锁定还原不通过 | 对照源、包哈希和批准锁，排除同版本候选混装。依赖变更转 S，不删锁重试 |
| `AI001` | 核对仓根、未跟踪文件、提交、`git diff --name-status <base> HEAD`、文件大小写和授权清单。报告和构建产物放仓外 |
| `AI003` | 清除 Domain 对外部 API、环境或宿主的访问，检查无限循环、递归和非批准依赖 |
| `AI004` 或 `AI006` | 核对冻结样例、描述、参数、结果、下游映射、原始字节哈希及 JSON 格式。用同一批准向量运行 `dotnet test` 看具体失败 |
| `AI007` | 看退出码。3 检查任务类型、目标、次数和能力映射。4 检查环境、还原、超时与缺失证据 |
| 工具不可见或 403 | 分别检查基础读取权、业务 scope、试点资格、身份绑定、PAT 选择和当前目录。不要扩大权限排错 |
| 计划冲突、授权过期或其他业务退化 | 停发，记录计划摘要及前后状态。重新取当前预览和审批，不自动回填摘要、重放计划或重置环境 |

**可复制的签收记录**。每项填真实值或“未执行 + 原因”。发布方和复核方各自确认，独立团队签收不能用示例包的历史成绩代替。

```text
业务仓与服务 / 变更类型 / 环境 / 负责人 / 复核人 / 时间窗
任务 ID 与摘要 / 基线提交 / 候选提交 / 实际变更路径
SDK 与检查器版本 / 包锁摘要 / 能力映射 / 快照 SHA-256
测试数量与失败项 / 验证器原始报告及退出码 / 负例拒绝证据
镜像摘要 / 审批引用 / 业务序号 / 目录 revision、epoch 与策略摘要
授权、审计与对照结果 / 非目标差异 / 故障预算实测
回退目标及回执 / 退出与残留检查 / 阻塞项 / 最终签收意见
```

下列链接供项目文档站内查阅，独立交付包可跳过。参见 [F4 实施与验收](业务MCP定开框架-F4实施与验收.md)、[F0～F3 实施与验收](业务MCP定开框架-F0-F3实施与验收.md) 和 [v1.1 技术方案](业务MCP定开框架与NuGet契约化改造技术方案-v1.1.md)。另见 [Carton 跨 AI 黑盒验收](业务MCP定开接入指南-Carton黑盒验收.md) 和 [Ration 契约自动化验收](业务MCP契约驱动自动化验收-Ration报告.md)、[Depot 双工具验收](业务MCP双工具规则变更-Depot验收报告.md)和 [工具级隔离实测](业务MCP工具级故障隔离-Depot验收报告.md)。这些材料不属于业务仓的构建依赖。
