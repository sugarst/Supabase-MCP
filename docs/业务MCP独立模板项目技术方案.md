# 业务 MCP 独立模板项目技术方案

> 本文记录 C1 之前的方案与验证。新项目请按[当前模板说明](../templates/README.md)使用 preview.3 和任务规范 1.2。旧模板与历史预览兼容脚本已退出，旧版本结果仅供追溯。

**修订稿 v1.1 · 模板实现与发布验收分开记录**
适用对象为平台、SDK、模板维护、业务开发、测试与发布团队。

复核基线为 [main 提交 7933420](https://github.com/sugarst/Supabase-MCP/commit/79334209b0719a07511c95e62c3f6ba09e64eeb2)。第 2 节说明基线与修订依据，第 6 节保留正式验收条件。候选包使用方法见[模板项目说明](../templates/README.md)。示例服务名和读取映射不代表平台授权。

## 1. 目标与决策

业务团队拿到 .NET 10 SDK、受信包源和业务需求后，安装一次模板，后续每个业务仓用一条 `dotnet new` 命令生成可还原、编译和测试的项目。平台团队维护公共 SDK 与运行治理。模板团队维护项目结构、依赖组合和创建体验。业务团队持有自己的 Git 历史、业务规则、测试与发布制品。

| 决策 | 实施约束 |
|---|---|
| 解决方案格式 | **全程只用 `.slnx`**。平台入口保留 `GenericMcp.slnx`，模板构建入口为 `templates/GenericMcp.Business.Templates.slnx`，每个生成仓根目录恰有一个 `<项目名>.slnx`。禁止生成、提交、打包或在 CI 中回退到旧式 `.sln` |
| 独立程度 | 先在现有仓库中建立可单独复制、还原、打包、测试的模板项目。业务仓从第一期起即可脱离平台源码。模板是否另建 Git 仓留到 T7 决策 |
| 发布单元 | 继续使用 `GenericMcp.Business.Templates`。模板包、业务 SDK、验证 CLI 分别发版。业务应用运行时不依赖模板包或验证 CLI |
| 兼容范围 | 保留 `genericmcp-business` 的库存示例行为。候选包同时提供 `mcpbiz`、`mcpbiz-dual`、`mcpbiz-isolated` |
| 能力范围 | 只读，每个工具每次调用最多一次获批的 UUID 查找。禁止直连数据库、动态选择下游、隐式重试、并发扇出和写入 |
| 责任边界 | 生成项目、通过本地测试、平台批准登记、上线分别验收。模板不签发任务、权限和凭据，不创建平台资源，不自动部署 |

**首期交付为 T1～T3。** 完成后即可在干净环境中从受信包创建单工具项目并交付候选制品。T4～T6 分别解决本地调试、多工具和交接自动化，T7 为可选拆仓。未达到对应阶段的验收条件时，不对外承诺该阶段能力。

## 2. 现有实现与改造依据

### 2.1 本次审查结论

1. **MCP 依赖必须与通用宿主一致。** [平台中央版本](../Directory.Packages.props)和[宿主包锁](../src/GenericMcp.Host/packages.lock.json)共同定义基准。当前 `ModelContextProtocol.AspNetCore`、`ModelContextProtocol`、`ModelContextProtocol.Core` 实际均为 `2.5.0`。业务 Host 直接引用与[通用宿主](../src/GenericMcp.Host/GenericMcp.Host.csproj)相同的 AspNetCore 包，其他两个沿用 SDK 的依赖链。生成仓不能导入平台路径。消费测试逐项比对三包的实际版本和 NuGet 内容哈希，缺包或不一致时阻断。升级先更新平台与 SDK，再同步模板和包锁，单独走 S 评审。
2. **单工具与双工具 Hosting 不能混选。** SDK 依赖允许后续预览版本，两个版本可以同时出现在同一个源。通用单工具和隔离仓显式锁定 Hosting preview.1，双工具显式锁定 preview.2。双工具验证器严格检查规范字段，禁止给 1.1 锁追加单工具的 `mode`。模板包独立升版，不覆盖原 preview.1。
3. **生成参数有三个不同的使用位置。** 工具名参与领域项目路径，UUID 来源名参与方法签名，服务身份参与协议和审计。限制替换值并分别检查生成文件、编译结果与真实 SDK 请求。项目占位符不能用 SDK 已有命名空间 `BusinessMcp`，否则替换会破坏导入。兼容命令保留旧示例语义。
4. **开发宿主与生产制品分开。** 本地仅模拟受限的下游传输，调用走实际工具注册和 SDK。不要把模拟分支、开发数据或验证工具编入生产 Host。容器只复制已验证的发布目录，不在镜像内存储私有包源或凭据。
5. **区分模板功能与平台接入。** 生成双工具仓不等于已完成跨工作负载的隔离试验。T6 的新 CLI 子命令需单独发版，T7 涉及仓库所有权。二者均不属于安装模板的先决条件。

### 2.2 基线证据

| 基线证据 | 已有能力及对方案的约束 |
|---|---|
| [原模板打包项目](https://github.com/sugarst/Supabase-MCP/blob/7933420/sdk/GenericMcp.Business.Templates/GenericMcp.Business.Templates.csproj) 与 [兼容模板定义](https://github.com/sugarst/Supabase-MCP/blob/0020a08621229d6687fc116809a7e40421748a86/templates/content/legacy-inventory/.template.config/template.json) | 基线从 `samples/InventoryMcp` 读取项目、源码和配置，再合并规范文件。原命令替换 `InventoryMcp` 和 `inventory`，保留库存工具、字段、返回值和测试 |
| [库存解决方案](../samples/InventoryMcp/InventoryMcp.slnx) 与 [宿主入口](../samples/InventoryMcp/InventoryMcp.Host/Program.cs) | 已有 Domain、Host、Tests 三项目布局。沿用 `WorkloadHost`、`BusinessExecution` 和单次读取接口，保留统一宿主治理 |
| [单工具验证器](../sdk/GenericMcp.Business.Cli/Program.cs) | 从已提交的干净 Git 仓导出源码，在根目录查找唯一 `*.slnx`，按文件名推导项目名、允许路径和 `net10.0` 领域程序集位置。不能任意将项目搬进 `src/` 或 `tests/` |
| [双工具验证器](../sdk/GenericMcp.Business.Cli/Suite.cs) 与 [共享宿主](../sdk/GenericMcp.Business.Hosting/ReadSuite.cs) | 1.1 规则验证要求两个工具、两个不同的 UUID 字段、独立领域程序集和指定包版本。仅让宿主注册两个工具不足以通过规则验收 |
| [当前 CI](../.github/workflows/ci.yml)、[单工具黑盒测试](../tests/phase2/Test-BusinessSdk.ps1)、[双工具规则测试](../tests/f4/Test-MultiRule.ps1) | 已有本地打包、隔离安装、生成、构建、测试及规则验证用例。新测试应复用正反例和判据，避免用样例仓测试代替对实际模板包的测试 |

下面复现 main 原有的 preview.1 兼容基线。要使用新模板请直接进入第 4 节，在另一个干净的 CLI 环境中安装 preview.2。两个版本使用同一包名，无需叠加安装。

```powershell
$env:MCP_BUSINESS_FEED = (Resolve-Path ./feed).Path
dotnet new install "$env:MCP_BUSINESS_FEED/GenericMcp.Business.Templates.1.0.0-preview.1.nupkg"
dotnet new genericmcp-business -n Warehouse --service warehouse -o Warehouse
```

本次模板包升为 `1.0.0-preview.2`。SDK、Contracts、Client、Testing、Analyzers 和单工具 Hosting 仍为 `1.0.0-preview.1`，Core 为 `0.4.0`，CLI 和双工具 Hosting 为 `1.0.0-preview.2`。原库存模板的 `spec.lock.json` 保留历史 verifier 声明 `1.0.0-preview.1`，接入指南和兼容测试安装 CLI `1.0.0-preview.2`。三个新模板均声明实际验证版本 preview.2。不得覆盖历史包或静默修改已冻结业务仓。

## 3. 项目边界与打包设计

### 3.1 模板源码布局

```text
templates/
├── GenericMcp.Business.Templates.slnx
├── GenericMcp.Business.Templates.csproj
├── Directory.Build.props
├── Directory.Build.targets
├── Directory.Packages.props
├── NuGet.Config
├── packages.lock.json
├── README.md
├── content/
│   ├── legacy-inventory/         # 原命令，保留原身份与库存行为
│   ├── common/                   # 三个新模板共用的读取、测试、LocalHost 与构建文件
│   ├── read/                     # 单工具与隔离工具共用的 BizSeed.slnx、三项目及锁
│   ├── single/                   # 单工具的 .template.config/template.json 与 SPEC.md
│   ├── dual/                     # T5，共享宿主双工具
│   └── isolated/                 # T5，每次生成一个工具仓
└── tests/                        # 模板包的安装、生成、构建及一致性测试
```

1. 构建入口只包含模板打包项目。平台 `GenericMcp.slnx` 也引用同一打包项目。各模板内的业务 `.slnx` 仅作为内容分发。打包阶段把 common 展开到 single、dual、isolated，再把 read 展开到 single、isolated。仅安装成品包，不能直接安装单个源码子目录。
2. 在 `templates/` 内显式定义框架、包标识、版本、许可证、源和构建设置，隔离父目录的 MSBuild 导入。用仅复制此目录的构建验证独立性。将打包项目从旧路径迁移后，同步更新 CI 中遍历 `sdk/GenericMcp.Business.*` 的打包逻辑和相关文档链接。
3. 包类型保持 `Template`，不输出运行程序集。按白名单将每套完整内容放到独立的 `content/<模板>/`，保留隐藏文件和相对路径。每套模板有独立的 `identity` 和 `shortName`，兼容模板保留原身份 `GenericMcp.Business`。新旧命令不能以同一个默认内容互相替代。
4. 不从 `samples/`、`src/`、`sdk/` 或开发机绝对路径采集文件。打包排除 `bin/`、`obj/`、Git 元数据、缓存、测试结果、凭据和业务项目包锁。模板打包项目自己的 `packages.lock.json` 只用于构建模板。业务项目的包锁在首次还原后产生。
5. 通用样例以模板内容为准。库存示例仓继续作为 SDK 消费回归样本。验证兼容命令的工具名、查找、规则边界、规范和 SDK 快照，避免两份示例长期偏离。原有库存测试不因通用模板改名而删除。

### 3.2 依赖与交付方向

| 单元 | 依赖 | 独立交付物 |
|---|---|---|
| 平台与 SDK | 平台自己的构建体系 | 经核验的公共 NuGet 包及兼容版本清单 |
| 模板 | .NET 10 SDK、模板目录内的打包文件。消费测试另需受信包源 | 模板 `.nupkg`、包摘要、支持矩阵、升级说明 |
| 业务仓 | 获批 NuGet 包和本仓内部项目引用 | 业务提交、依赖锁、测试报告、原始 SDK 快照、Host 发布目录 |
| 受保护验证环境 | 独立安装的验证器、外部任务、批准基线和独立预期 | 验证报告、审批与发布证据 |

模板与 CLI 安装在业务仓外。`dotnet new mcpbiz` 由 .NET 模板引擎执行，`mcpbiz verify` 由单独安装的 CLI 执行。创建项目不依赖 CLI，也不隐式执行 Git 提交、网络授权、任意初始化脚本或平台登记。

## 4. 业务开发体验与参数契约

### 4.1 单工具创建流程

以下为候选包命令。示例假定维护者已将模板和对应业务包放入已核验的 `feed/`。正式流水线按发布清单使用精确文件名和摘要。第三方依赖另需 NuGet.org 或批准的镜像。模板安装和消费缓存隔离在业务仓外。

```powershell
# 每个开发环境安装一次
$env:MCP_BUSINESS_FEED = (Resolve-Path ./feed).Path
$env:DOTNET_CLI_HOME = Join-Path $PWD '.template-home'
$env:NUGET_PACKAGES = Join-Path $PWD '.consumer-cache'
dotnet new install "$env:MCP_BUSINESS_FEED/GenericMcp.Business.Templates.1.0.0-preview.2.nupkg"
dotnet new list mcpbiz

# 每个业务仓执行一次
dotnet new mcpbiz -n OrderAuditMcp --service orderaudit --tool check_order --target get_orders --key orderId -o OrderAuditMcp
Set-Location ./OrderAuditMcp
dotnet restore ./OrderAuditMcp.slnx
dotnet build ./OrderAuditMcp.slnx -c Release --no-restore -warnaserror
dotnet test ./OrderAuditMcp.slnx -c Release --no-build --no-restore
```

最简命令 `dotnet new mcpbiz -n MyBusinessMcp --service mybusiness` 按项目名创建目录。它生成仅供本地测试的合成样例。指定真实目标后仍需业务方补充字段校验、结果语义、独立用例和登记材料。命令不根据表名猜测业务规则。

### 4.2 参数与派生规则

| 参数 | 约束及默认行为 | 生成位置 |
|---|---|---|
| `-n` | 推荐显式给出合法 C# 项目名，限定为 `^[A-Za-z][A-Za-z0-9_]*$`，避开关键字及文件系统保留名 | 解决方案、目录、项目、程序集、命名空间、测试引用 |
| `-o` | 省略时使用项目名目录。推荐空目录，遇到文件冲突停止，不自动强制覆盖 | 只控制输出位置，不能改变程序集名 |
| `--service` | 必填，`^[a-z][a-z0-9]{0,23}$`。平台负责全局查重、保留名和隔离槽位审核 | 服务标识、scope、受众、能力锁、测试和说明 |
| `--tool` | 本地名，`^[a-z][a-z0-9_]{0,63}$`，禁止双下划线。最简模式默认为 `check_record` | 工具声明、契约、测试和外部名称 |
| `--target` | 单次查找，采用 `^get_[a-z][a-z0-9_]{0,59}$`。省略时用保留的合成示例 `get_demo_records`，登记检查必须拒绝该值 | 下游绑定、能力锁、模拟服务和快照断言 |
| `--key` | 默认 `recordId`。支持 `^[a-z][a-zA-Z0-9]{0,63}$`，C# 参数使用转义标识符。输入必须为非空 UUID | 输入 Schema、参数验证、取值及查找映射 |
| `--local-dev` | T4 起可选，默认开启。关闭时不输出开发宿主和夹具 | 仅影响开发文件及开发项目引用 |
| `--docker`、`--ci` | T3 提供。Dockerfile 默认生成，CI 默认 `none`，首个可选值为 `github` | 构建文件、忽略规则和不含部署凭据的验证工作流 |

通用模板直接提供最简合成规则，库存演练使用兼容命令，不提供重复的 `--example` 参数。新模板通过 `derived`、正则转换和 `fileRename` 一致替换 `BizSeed` 及领域路径。模板引擎默认会排除部分锁文件，故显式声明排除列表，只去掉包锁、模板配置和构建目录，保留 `spec.lock.json` 与 `capabilities.lock.json`。

**校验分层。** 模板引擎检查必填项、槽位和固定选项。格式不合法的自定义标识符在替换前转为 `InvalidTemplateInput`，生成仓的 `CheckTemplateInputs` 在编译前拒绝，双工具还检查重名与同来源字段。此类错误可能在 `dotnet new` 返回成功后才显现。业务测试检查保留服务名、实际参数、绑定与快照。全局查重、示例清除和授权仍由平台审核，T6 的 `validate` 尚未提供。

**示例规则的边界。** 测试传输返回合成的 `{id, score}`，分数至少 5 时返回 `eligible`。即使 `--target get_orders`，模板也不推断真实订单存在 score 列。首次登记前必须替换投影校验、领域规则、说明、输出白名单和独立预期，不能把示例测试通过当成真实业务验收。

### 4.3 生成结果与一致性

```text
OrderAuditMcp/
├── OrderAuditMcp.slnx
├── OrderAuditMcp.Domain/
│   ├── OrderAuditMcp.Domain.csproj
│   └── Policy.cs
├── OrderAuditMcp.Host/
│   ├── OrderAuditMcp.Host.csproj
│   ├── Program.cs
│   ├── ReadHandler.cs
│   └── appsettings.json
├── OrderAuditMcp.Tests/
│   ├── OrderAuditMcp.Tests.csproj
│   ├── PolicyTests.cs
│   ├── CapabilityTests.cs
│   └── CatalogTests.cs
├── Directory.Build.props / Directory.Build.targets / Directory.Packages.props
├── global.json / NuGet.Config / .gitignore / README.md
├── SPEC.md / AGENTS.md
├── spec.lock.json / capabilities.lock.json
├── task.schema.json / result.schema.json
├── Dockerfile / .dockerignore                 # T3，可选
└── development/                               # T4，可选
    ├── OrderAuditMcp.LocalHost/
    └── fixtures/
```

根目录内 `OrderAuditMcp.slnx` 的基础内容如下。选用开发宿主时在同一文件追加开发项目，禁止再生成一份调试解决方案。

```xml
<Solution>
  <Project Path="OrderAuditMcp.Domain/OrderAuditMcp.Domain.csproj" />
  <Project Path="OrderAuditMcp.Host/OrderAuditMcp.Host.csproj" />
  <Project Path="OrderAuditMcp.Tests/OrderAuditMcp.Tests.csproj" />
</Solution>
```

- **Domain** 仅承载纯函数，并引用批准的分析器。沿用当前验证器的程序集和类型限制，不在领域层引入 HTTP、JSON、数据库或平台 SDK 依赖。
- **Host** 引用本仓 Domain 和业务 SDK。固定工具注册、参数集合、输出白名单及单次委托。校验响应行 ID 与请求一致，缺失或不可见统一返回 `not_visible`，错行、字段损坏和读取失败不得返回业务成功。
- **Tests** 引用 Host 和 Testing，使用合成数据。分别覆盖规则边界、实际下游请求及真实 SDK 工具发现与调用。不能只对两份配置文件作字符串比较。
- **规范与锁** 在 `SPEC.md` 记录业务语义、版本、可修改范围和 B15 资源约束。`AGENTS.md` 说明首次建仓与后续规则任务的区别。规范锁、能力锁和任务 Schema 保持验证器可识别的字段集合。草稿状态记录在说明和外部登记流程中，不给严格反序列化的锁随意加字段。

示例能力锁如下。公开名为 `orderaudit__check_order`，受众为 `orderaudit-mcp`。对外前缀由目录组合，宿主注册本地名 `check_order`。

```json
{
  "service": "orderaudit",
  "scope": "orderaudit.check",
  "tools": [
    {
      "name": "check_order",
      "target": "get_orders",
      "from": "orderId",
      "to": "id",
      "maxCalls": 1,
      "readOnly": true
    }
  ]
}
```

验收时从实际 SDK 快照和模拟下游收到的请求反查上述映射。快照的服务和 scope 取自 Host 注册使用的绑定，测试独立读取能力锁逐项对照。输入 `orderId` 必须原值传入 `get_orders(id)`。非法输入读取次数为零，合法固定例恰好一次。示例目标和合成字段不得直接作为生产投影约定。

固定样例的分数为 10，无法区分门槛从 5 调到 6。为此仓外验证脚本通过 `MCP_FIXTURE_SCORE_FIVE` 提供各工具对分数 5 的独立预期。测试经实际 MCP 入口逐个调用，基线均为 `eligible`，候选中只有被修改的工具变为 `ineligible`。同时检查下游目标、UUID 和读取次数。该边界调用不写入冻结快照。

## 5. 多工具、开发环境与生命周期

### 5.1 按运行边界选模板

| 模板 | 生成单位 | 规则任务规范 | 交付与故障边界 |
|---|---|---|---|
| `mcpbiz` | 一个仓、一个 Host、一个 Domain 和一个 Tests | 1.0 | 单服务发布，`read-v1` |
| `mcpbiz-dual` | 一个仓、一个 Host、两个 Domain 和一个 Tests | 1.1 | 共用进程和资源预算，交付契约 v1，任一规则更新均发布共享 Host |
| `mcpbiz-isolated` | 每次生成一个工具仓。完整工具对运行两次 | 每仓 1.0 | 两个独立工作负载，交付契约 v2，`tool-v1` |

这里的任务规范、交付契约、资源档位和 NuGet 包版本分别管理。共享宿主允许分开修改规则，但停机、回退和容量仍以整个 Host 为单位。

**共享宿主示例**

```powershell
dotnet new mcpbiz-dual -n ProcurementMcp --service procurement --tool1 check_order --target1 get_orders --key1 orderId --tool2 check_stock --target2 get_stock_items --key2 itemId
```

生成 `ProcurementMcp.slnx`，包含 `ProcurementMcp.Host`、`ProcurementMcp.Tests`、`ProcurementMcp_check_order.Domain` 和 `ProcurementMcp_check_stock.Domain`。每个 `ReadBinding` 固定绑定自己的处理器、查找和白名单。工具名唯一、来源字段忽略大小写后仍须不同，每个输入 Schema 只有一个必填 UUID。两个领域项目互不引用，宿主分别配置审计映射，密钥在受保护环境注入。

`spec.lock.json` 按 1.1 格式写入 `specVersion`、`sdk`、`hosting`、`verifier` 和 `contract`。`task.schema.json` 与验证器约束一致。每张 R 单只可修改指定工具领域项目根目录下的已有普通 C# 文件，同时复验两个工具的完整快照和行为。不能沿用旧 Partner 共享一个 Domain 的登记结构。

**工具隔离示例**

```powershell
dotnet new mcpbiz-isolated -n Route --logical-service depot --slot 1 --tool order_route --target get_orders --key orderId
dotnet new mcpbiz-isolated -n Signal --logical-service depot --slot 2 --tool stock_signal --target get_stock_items --key itemId
```

该模板以 `--logical-service` 和 `--slot` 替代 `--service`。逻辑名为 1～19 位小写字母或数字，以字母开头。槽位仅允许 1、2，生成稳定身份 `depotunit1`、`depotunit2`。公开名分别为 `depotunit1__order_route` 和 `depotunit2__stock_signal`。顺序调整不能重编号。每仓只有自己的 `Route.slnx` 或 `Signal.slnx`，独立还原、锁定、验证、构建镜像及回退。

平台按逻辑服务复核两仓登记关系、独立身份、资源预算和工具映射。已有共享服务切换至独立部署涉及公开名和授权变化，必须另走接入及契约审批，安排调用方迁移、重新授权与回退窗口。

### 5.2 本地运行与生产隔离

T4 采用独立 LocalHost 项目。生产 Host 提供可复用的业务注册入口，LocalHost 单向引用业务代码，并在本地使用合成身份、测试审计和模拟下游。生产 Host 不引用 LocalHost，不增加关闭真实认证的配置开关。不得修改生产宿主在缺少必要配置时拒绝启动的行为。

```powershell
dotnet run --project ./development/OrderAuditMcp.LocalHost/OrderAuditMcp.LocalHost.csproj --launch-profile LocalMock
```

开发服务仅监听回环地址，启动后输出本地 MCP 地址和当前夹具名称。用测试客户端或 MCP Inspector 验证初始化、工具发现、合法调用与拒绝结果。缺少夹具或目标不匹配时直接失败，禁止回落到真实平台。只发布指定生产 Host 项目，检查发布清单、依赖清单和镜像内容，排除开发程序集、模拟身份、夹具和测试配置。

### 5.3 从新仓到已登记业务

| 时点 | 业务方操作 | 受信方判据 |
|---|---|---|
| 首次创建 | 在空目录生成，首次还原、检查包来源和各项目 `packages.lock.json`，补齐业务定义和独立测试 | 合成占位值已清除，下游投影及读取权限已确认，输入、输出和错误语义可审核 |
| A/T 接入和契约审批 | 提交能力映射、SDK 原始快照、业务规则边界、测试向量、资源档位及回退安排 | 平台核对目录、授权、审计、容量。批准后冻结规范、依赖、宿主和基线提交 |
| R 纯规则 | 根据外部任务修改目标规则。1.0 仅允许额外新增明确授权的测试文件。1.1 不改测试 | 在干净提交上锁定还原，运行 `mcpbiz verify`。固定快照字节不变，独立的区分向量证明规则按预期变化 |
| S 依赖升级 | 独立评审 SDK 版本与包锁差异 | 验证兼容组合，重新执行回归。不得混入 R |
| 新工具、字段或数据能力 | 先确认属于 A/T、D 数据能力或 P 平台演进 | 现有能力不足时停止相关交付并申请变更，模板不扩权 |

新建模板只在初始化时使用。升级本机已安装的模板仅影响之后的创建操作。存量业务仓禁止通过覆盖生成来升级。迁移时在临时目录创建目标版本，逐项评审差异，按变更类别分开提交。

### 5.4 版本、分发与回退

- 发布清单至少记录模板版本、源码提交、模板包 SHA-256、支持的 .NET SDK、各模板匹配的 SDK、Hosting、CLI、规范版本及测试报告。对照独立渠道提供的摘要验包。同一版本不得覆盖。
- 本机出现过相同包 ID、相同预览版本但字节不同的旧缓存。隔离 `NUGET_PACKAGES` 的同时检查 `RestoreFallbackFolders`，禁止从回退目录混入旧的 GenericMcp 包。对本地未签名候选包，用还原锁中的 `contentHash` 对照交付包 SHA-512，失败即停。已冻结仓不得丢弃包锁重建。
- `NuGet.Config` 将 `GenericMcp.*` 映射到 `MCP_BUSINESS_FEED`，其余依赖来自受信第三方源或组织镜像。模板安装源和业务依赖源分别检查。只有内部包的目录不能宣称完整离线可用。
- 业务项目首轮还原后审核并提交包锁，后续 CI 一律 `--locked-mode`。禁止通过删除锁、自动改写哈希或回退到其他包源使验证通过。
- 模板缺陷时停止推荐问题版本，在独立环境重新安装上一个已核验版本，复测创建和构建。已生成仓按提交逐一评估。业务镜像回退沿用平台的受保护发布流程，不能通过降级模板或重发公共目录实现。

## 6. 分阶段实施与验收

阶段按 T1 → T2 → T3 推进。T4 与 T5 依赖 T3 的生成和验证能力，T6 统一验证所有已交付的模板变体，T7 按维护需求决定。每阶段保留实际提交、工具版本、执行命令、退出码和脱敏证据。以下清单用于正式签收，候选包的本机验证结果单列在第 7.4 节。

### T1　独立打包与兼容基线（P0）

**负责人**为模板维护团队，平台 CI 团队复核。输入为当前模板、库存示例和原有测试。

**实施内容**

1. 提取完整兼容模板到 `templates/content/legacy-inventory/`，保留原有命令、必填参数和语义。建立独立打包项目和 `GenericMcp.Business.Templates.slnx`。
2. 移除样例目录引用，隔离父目录构建配置，接入主流水线。将测试里硬编码的候选模板版本改为由受信发布清单指定，另保留历史版本回归。
3. 固化包内文件清单、原命令生成结构与库存 SDK 基线。保留样例仓独立构建检查。

**验收标准**

- [ ] 仅复制 `templates/` 到平台仓外空目录，使用独立缓存完成锁定还原、构建和打包。无需平台源码、父级配置或符号链接。
- [ ] 解包检查模板定义、隐藏文件、源码和配置齐全，包内无构建产物、旧格式解决方案、机器路径或业务项目包锁。
- [ ] 在新模板环境安装候选包，原命令生成 Warehouse。工具为 `warehouse__check_stock`，下游为 `get_stock_items`，库存边界、SDK 快照和原有规则验证正反例通过。
- [ ] 平台主解决方案仍能构建，CI 不重复打包同一包，不再从旧目录取模板文件。

**留存**模板包、摘要、解包清单、仓外构建日志及兼容测试报告。

### T2　通用单工具模板（P0，依赖 T1）

**实施内容**

1. 新建 `mcpbiz` 模板及参数映射，生成三项目方案、配置、示例规则、测试、规范和 Schema。首次创建不要求业务方手工修改项目引用。
2. 实现最简合成样例和显式绑定两条路径。加入未配置能力的登记拒绝检查，生成 README 说明首次建仓、测试、审批与冻结步骤。
3. 建立结构和契约一致性测试，覆盖命名、工具、查找、输入字段及下游结果转换。

**验收标准**

- [ ] 分别生成 MyBusinessMcp 与 OrderAuditMcp。两者根目录各有唯一同名 `.slnx`，基础布局恰好三个项目，工程引用均可解析，解决方案可还原、编译和测试。
- [ ] 项目名与服务名不相似时仍正确替换。检查全部生成文本，无未展开标记、库存类型、`check_stock`、`get_stock_items` 或平台相对引用。
- [ ] 指定订单参数时，工具发现、SDK 样例、能力锁和实际查找均符合第 4.3 节。最简样例可测试，但合成目标不能通过登记审查。
- [ ] 缺服务名、非法名称、无效查找、空 UUID、额外参数、错行和损坏响应分别触发预期拒绝。非法输入零读取，缺失和不可见返回同一结果。

**留存**两套生成清单、项目引用检查、参数拒绝矩阵、原始 SDK 快照和测试报告。

### T3　受信分发与独立建仓验收（P0，依赖 T2）

**实施内容**

1. 打通候选包、独立核验和正式分发流程。提供精确版本安装说明、受信源配置、兼容清单、Dockerfile 和可选验证 CI。
2. 在 Windows 与 Linux 的干净 .NET 10 SDK 环境中，从实际发布候选包生成业务仓。模板缓存、NuGet 缓存、工具目录和证据目录相互隔离。
3. 建立独立 Git 基线及外部 R 任务，执行锁定还原、测试、发布和验证器回归。由另一团队按交付说明复现一次。

**验收标准**

- [ ] 两个系统均无需平台检出目录、数据库、真实令牌或集群访问即可完成第 7 节流程。外部复验人员仅使用交付物即可重现。
- [ ] 新 CLI 环境可发现原命令和 `mcpbiz`，生成路径包含空格时仍能构建。项目包锁提交后，第二次从空缓存锁定还原无文件差异。
- [ ] 受信包缺失、摘要不符、包锁漂移分别阻断对应环节。无凭据入仓，Git 工作区在验证前后保持干净。
- [ ] 合法规则任务通过，越界文件、禁用 API、快照变化、超出调用次数的任务均被拒绝或阻塞。发布目录只含目标 Host 的生产依赖。
- [ ] Docker 开启和关闭、CI 关闭和启用均符合输出清单。启用容器时实际构建并核对入口，不包含包源凭据或开发夹具。模板回退演练成功。

**留存**操作系统与 SDK 矩阵、版本及摘要清单、独立签收记录、锁定还原日志、规则验证报告和生产发布清单。T3 通过后可交付首期单工具模板。

### T4　本地模拟与调试（P1，依赖 T3）

**实施内容**按第 5.2 节增加可选 LocalHost、模拟读取、合成数据、调试配置和连接说明。复用生产工具声明与领域逻辑，模拟实现只存在于开发依赖方向。

**验收标准**

- [ ] 无平台连接和真实凭据时可启动，客户端完成初始化、发现和调用。工具描述、参数 Schema 与生产注册一致。
- [ ] 覆盖可见、不可见、非法输入、错行、取消及下游失败。缺夹具时拒绝调用，观测到的外部网络请求为零。
- [ ] 开启开发模式时根目录仍仅一个 `.slnx`，基础三项目加一个 LocalHost。关闭时无开发项目和悬空引用。两种配置均通过锁定构建、测试和规则验证。
- [ ] 生产发布目录、依赖清单及镜像内无 LocalHost 或夹具。生产 Host 缺必要身份配置时不能用模拟模式启动。

**留存**本地调用记录、网络与依赖检查、两种生成清单及生产制品检查结果。

### T5　共享双工具与独立工具仓（P1，依赖 T3）

**实施内容**新增第 5.1 节的两个模板，提供各自的命名、锁文件、资源声明、测试和交付说明。复用现有双工具规则与工具隔离验收用例，逐步移除依赖手工复制、字符串替换的初始化步骤。

**验收标准**

- [ ] 双工具基础方案含四个项目，两个领域程序集名与目录名一致。各自查找正确，重复名称、仅大小写不同的 UUID 字段、互换字段、混参及错误绑定均被拒绝。
- [ ] 1.1 任务只改目标领域时通过，夹带同伴目录、测试或锁文件时失败。验证两工具完整快照、规则区分向量和同伴行为。
- [ ] 隔离模板生成两套独立仓。移除同伴仓后各自仍可锁定构建、测试、发布及执行 1.0 规则验证。身份、槽位、公开名和审计对应关系准确。
- [ ] 在获批隔离环境复验交付契约 v2。单个工具升级、故障和回退时，同伴调用成功且同伴镜像、授权与部署状态不变。仅完成本地测试时，该项标记未验收。

**留存**两种结构清单、双工具正反例报告、各仓制品摘要和隔离环境回执。

### T6　CLI 检查与交接自动化（P1，依赖已交付模板）

| 拟增命令 | 实施内容 | 验收标准 |
|---|---|---|
| `mcpbiz doctor` | 读取 SDK、模板、CLI 版本与包源可用性 | 正常环境通过。缺 SDK、未配置源和不兼容版本给出可定位的原因，不打印凭据，不修改环境 |
| `mcpbiz validate` | 检查唯一解决方案、项目引用、契约、能力锁、版本、原始快照和示例残留 | 正例通过。分别制造目录错位、错误映射、版本漂移、合成目标残留及缺证据，全部阻断交接 |
| `mcpbiz export` | 按白名单向仓外输出 `observed/`、`contract/`、`build/`、`tests/` 等材料和摘要 | 原始快照字节一致，缺失证据明确列出。无凭据、缓存、真实业务行、任意脚本或伪造批准记录 |
| 现有 `mcpbiz verify` | 保持外部任务和干净提交验证机制 | 既有 1.0、1.1 正反例及退出码兼容。不能用 `validate` 或 `export` 的成功替代外部任务验证 |

**留存**命令帮助、稳定的机器可读结果、退出码说明、脱敏交付样例和旧版回归记录。检查命令不自动修复冻结文件、生成批准摘要或写入业务仓。

### T7　可选独立 Git 仓迁移（P2）

**启动条件**为明确存在独立维护权限、发布周期或团队归属需求。若同仓独立构建已经满足要求，记录保留同仓的决定即可。

**实施内容**迁移模板目录、历史、测试、许可证和发布流水线。平台仓继续用指定版本的模板包验证 SDK 兼容性。切换前明确包发布责任和回退负责人。

**验收标准**

- [ ] 新仓仅凭自身文件及受信包源完成构建、打包和消费测试。平台仓不引用新仓文件路径。
- [ ] 旧包仍可安装，已有业务仓无需改动。每个版本只有一个发布方，禁止双写和覆盖发布。
- [ ] 使用同一兼容矩阵完成双向回归，并演练恢复上一个发布入口和已批准模板版本。

**留存**迁移决策、责任清单、流水线记录和回退演练结果。未启动 T7 不影响 T1～T6 的验收。

## 7. 可复用的验收流程

### 7.1 从包到业务候选

下列步骤可用于独立复验，使用 PowerShell 7.4 及以上。先在仓外创建独立工作目录，执行第 4.1 节至进入新项目目录即停止，首次还原改由下列步骤执行。正式执行前将订单示例替换成已批准的测试契约。不得把这些初始化步骤套用到已冻结的 R 任务。

```powershell
# 在生成的 OrderAuditMcp 仓根执行。证据和发布目录位于仓外
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$solution = './OrderAuditMcp.slnx'
$hostProject = './OrderAuditMcp.Host/OrderAuditMcp.Host.csproj'
$evidence = (New-Item -ItemType Directory -Path ../evidence).FullName
$env:MCP_CATALOG_OUTPUT = (New-Item -ItemType Directory -Path "$evidence/observed").FullName

# 在首次生成、尚无构建产物时检查整个交付树
$files = Get-ChildItem -Recurse -Force -File
$solutions = @($files | Where-Object Extension -eq '.slnx')
if ($solutions.Count -ne 1 -or $solutions[0].FullName -ne (Resolve-Path $solution).Path) {
    throw '业务仓必须只有根目录下的同名 .slnx'
}
if ($files | Where-Object Extension -eq '.sln') {
    throw '检测到旧格式解决方案'
}
dotnet sln $solution list

# 首次还原并由受信方审核依赖、来源和包锁
dotnet restore $solution
# 审核通过、提交包锁后，在干净检出中复验
dotnet restore $solution --locked-mode
dotnet build $solution -c Release --no-restore -warnaserror
dotnet test $solution -c Release --no-build --no-restore --logger trx --results-directory "$evidence/tests"
dotnet publish $hostProject -c Release --no-restore -o "$evidence/publish" -p:UseAppHost=false
Get-FileHash "$env:MCP_CATALOG_OUTPUT/orderaudit.json" -Algorithm SHA256
```

`dotnet sln` 是查询解决方案的 CLI 子命令，其输入始终为明确指定的 `.slnx`。还需解析 XML，核对预期项目集合、路径可达性、大小写、项目引用和程序集名称。仅检查扩展名或找到一个文件不够。平台主入口、模板打包入口、包内每套模板和生成仓分别检查，不能对包含多套模板的整个源码仓误用单一文件计数。

### 7.2 冻结后的规则复验

外部任务系统记录批准基线提交、允许文件、服务、公开工具、读取能力和 SDK 原始摘要。业务方在同一仓内提交候选规则，受信 CI 用独立安装的验证器执行 `mcpbiz verify --task ../task.json --format json`。报告写到仓外，保留原始标准输出和进程退出码。

| 验收用例 | 预期结果 |
|---|---|
| 规则变化符合批准范围，固定样例不变且区分样例符合新预期 | 验证器退出 0，独立业务向量也通过 |
| 修改 Host、冻结测试、包锁或未批准领域文件 | 退出 2，路径越界由 `AI001` 拒绝 |
| 领域规则使用禁用外部 API | 退出 2，`AI003` |
| 外部任务中的快照摘要与实测不符 | 退出 2，`AI004` |
| 单条任务要求两次读取 | 退出 3，`AI007`，提交能力评审 |
| 受信环境无法完成还原或关键证据缺失 | 验证未完成，按实际故障记录，禁止标记通过。验证器的环境阻塞退出码为 4 |

### 7.3 签收与回归清单

各阶段报告统一记录阶段、候选提交、模板与 SDK 版本、系统、执行人、复核人、案例编号、预期、实际结果、证据路径、失败原因及回退版本。结果使用通过、失败、未执行或不适用。不适用须说明原因。未执行的必测项不能计为通过。

| 变更 | 最低回归范围 |
|---|---|
| 模板内容或打包方式 | 解包检查、旧命令兼容、所有受影响模板从空目录生成、锁定构建与发布 |
| SDK、Hosting、CLI 或规范版本 | 新旧兼容矩阵、快照和外部任务正反例，特别检查 1.1 的严格版本匹配 |
| LocalHost、Docker 或 CI | 开关组合、生产依赖与镜像清单、无真实凭据的本地运行 |
| 双工具映射或隔离身份 | 两工具契约、目标归属、同伴行为及相关隔离验收 |

### 7.4 preview.2 候选包复验记录

本轮使用 Windows、.NET SDK 10.0.405 和本地候选源。仅复制模板项目到仓外目录，使用独立 `.slnx` 锁定还原、打包。业务包由 main 基线的源码构建，消费环境的缓存与业务仓隔离。以下命令在仓根执行，`feed` 应同时含两版 Hosting 和 CLI。Linux 流程已接入仓库 CI，尚未取得远端运行结果。

```powershell
./templates/tests/Test-Templates.ps1 -Feed ./feed -HostLock ./src/GenericMcp.Host/packages.lock.json
./tests/phase2/Test-BusinessSdk.ps1 -Feed ./feed
```

| 项目 | 本机证据 | 结论 |
|---|---|---|
| T1 打包及回归 | 核对包内四个定义和四份业务解决方案。原 Warehouse、Reserve 的正反例及 Partner 双工具兼容测试通过。主解决方案 168 + 265 项测试通过 | 本机通过 |
| T2 创建与参数 | Minimal、Approval、Pair、Route、Signal 各 6 项测试通过。错误标识符被转换并在构建检查拒绝，两份契约锁均随仓生成 | 本机通过 |
| T3 依赖与制品 | 五个项目均锁定还原、Release 构建、测试并发布生产 Host。比对三项 MCP 依赖的实际版本与内容哈希，检查开发文件未进入发布目录。示例镜像已在本机构建 | 未向公共源发布。独立团队复验、跨系统签收和正式发布回退仍待执行 |
| T4 回环调用 | 启动生成的 LocalHost，初始化并发现 `check_order`。两条合成记录及缺失记录分别返回 `eligible`、`ineligible`、`not_visible` | 本机功能通过，尚未单独记录完整出站流量 |
| T5 工具边界 | Approval、Pair、Route、Signal 四个独立提交经外部合成任务运行 `mcpbiz verify` 均返回 0，Pair 只修改第二工具 Domain | 建仓与规则复验通过。未在集群执行新模板的故障和回退实验 |
| T6、T7 | 保留已有验证器，同仓维护可独立打包的模板项目 | 新增 CLI 子命令及另建远程仓库属于后续工作 |

**复验差异。** 最初使用本机旧包回退目录时，同版本 Hosting 缺少当前 API。换用仅包含第三方依赖的回退源和新建业务仓后复验通过。测试脚本检查 GenericMcp 包与传入源的内容一致性。原有业务锁未被覆盖。此结果不能替代第三方源的离线完整性、签名或平台准入审核。

## 8. 配套资料

- [业务 MCP 定开框架与 NuGet 契约化改造技术方案 v1.1](业务MCP定开框架与NuGet契约化改造技术方案-v1.1.md)
- [业务 MCP 定开接入指南](业务MCP定开接入指南.md)
- [F0～F3 实施与验收](业务MCP定开框架-F0-F3实施与验收.md) 与 [F4 实施与验收](业务MCP定开框架-F4实施与验收.md)
- [业务 MCP 契约驱动自动化验收](业务MCP契约驱动自动化验收.md)
- [双工具规则变更验收](业务MCP双工具规则变更-Depot验收报告.md) 与 [工具级故障隔离验收](业务MCP工具级故障隔离-Depot验收报告.md)
