# 业务 MCP 契约驱动自动化验收

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

适用于受保护的 F4 隔离 k3s 平台流水线。业务开发团队只需按 [接入指南第 7 节](业务MCP定开接入指南.md) 交付数据。新服务不新增 Python、JavaScript、SQL、YAML 或分支判断。运行器不加载第三方源码，不执行交付包中的命令。这里的合成审批、测试身份、测试数据和一次性台账仅用于隔离验收。

独立部署见 [工具级隔离实测](业务MCP工具级故障隔离-Depot验收报告.md)。共享宿主双工具 R 见 [Depot 验收报告](业务MCP双工具规则变更-Depot验收报告.md)。单工具历史实测见 [Ration 自动化验收报告](业务MCP契约驱动自动化验收-Ration报告.md)。

## 一、入口与信任边界

| 输入 | 来源与校验 |
|---|---|
| v2 工具级隔离 | `acceptance.json` 加两套 `<unit>.sdk.json` 和 `<unit>.a.json`。完整演练再加目标 `<unit>.b.json`、`task.json`、`verify.json`。详见接入指南 6.4 |
| v1 交付目录 | `acceptance.json`、`sdk.json`、`a.json`。规则演练另外提供 `task.json`、`verify.json`、`b.json`，不接受其他文件 |
| 业务 CI | 按受信任务源复验 A 和 B 的完整提交，按受保护配置分别传入测试预期。所有 R 必须在干净克隆实际运行 `mcpbiz verify`，校验退出码、原始任务字节和候选提交。再按第 5.3 节生成可复核的镜像和文件清单 |
| 平台受信目录 | `images.json` 为 M4 十类不可变镜像。`refs.json` 至少含 `a`、`generic`、`inventory`，`a` 是保留订单服务的批准镜像。`proofs.json` 至少含同名构建证明、等于 `a` 的 `order` 及 `delegation` 证明。`locks.json` 含保留业务 Host 锁的 SHA-256。四份文件来自原有 F4 平台通道，不能由新业务覆盖 |
| 平台 SDK 证据目录 | 来自同一版本可信采集的 `delegation.json`、`discovery.json`、`generic-extended.json`、`generic.json`、`inventory.json`、`order.json`、`stock.json`。仅将获准的每份 SDK 快照按服务身份补入隔离副本 |
| 执行环境 | 受保护的已提交平台代码、Git、Python 3.12 与 M4 依赖 PyYAML、cryptography，Node 24、kubectl、单文件 KUBECONFIG、批准的 M0 归档及只读拉取配置。平台侧已在 `tools/GenericMcp.Catalog` 按包锁执行 `npm ci` |

先由平台核对测试仓库、镜像来源、入镜内容和运行入口，复核数据用途、资源预算、目录版本、结果语义和冲突。检查器不能独立证明提交、镜像和证明的真实性。独立审批系统应保存批准摘要、业务和数据审批引用，并限制签发及执行身份。仅有一份自洽的 JSON 不能代表真实批准。

### v1 共享宿主和单工具证明

- `rule: null` 继续接受历史双工具共享 Domain 和新式分项目登记。单工具 R 沿用 1.0 任务和 `rule.expected`。
- 双工具 R 要求 1.1 任务、两个独立领域程序集和显式 `rule.tool`，完整示例见 [接入指南第 6.3 节](业务MCP定开接入指南.md)。按公开名匹配唯一 SDK 样本和目标能力，同时核对同伴样本。服务、工具名、UUID 绑定、读次数、A 提交、任务哈希、B 提交和快照必须一致。
- 从唯一 Host 名和本地工具名推导两个规则程序集。任务白名单和实际变更限定在目标领域目录。两份入镜清单的唯一差异必须是目标 DLL，禁止同伴或宿主随改。独立 CI 仍需验证镜像内容、Host 到各领域函数的绑定和变化向量。检查器不从业务方接收任意路径映射或验证脚本。

### v2 以工具为部署单元

逻辑业务申请展开为两个固定身份。代理、权限、目录、工作负载和台账均按真实工具身份计算。工具名、受众、scope 和审计路径必须同时匹配。更换旧公开名需要另行通知和授权。每个独立仓都走单工具验证，运行器按 `rule.tool` 找到唯一拥有 B 证明的工作负载，拒收同伴 B 证明和重复镜像摘要。

- 目录编译与 Python 台账分别读取受控的 `catalog/business/isolation.tool-v1.json`。独立身份必须成对、每个只登记一项。拒绝半对、超出共享容量、部署策略和限额漂移。普通工作负载仍按原来的滚动峰值核算。
- 全流程包含故障注入。必须预先批准目标、窗口、清场方式与性能门槛。仅限新建的 UID 绑定隔离命名空间。不要把 `run` 指向已有环境。只做离线检查时运行 `inspect`。仅登记和退出需另行批准 `rule: null` 输入。
- 故障阶段先签发两枚独立 PAT。删除目标 Pod，在替代期间实调另外三类对照。恢复并以原 PAT 实调成功后，直接以 Deployment UID 和资源版本作前置条件缩为 0，确认 Pod 消失。在实际限流下分四批，每批 5 次对照，批间间隔 62 秒。同时检查目标确实失败、双向越权被拒绝。目标无 Pod 期间允许观测 HTTP 500、502、503、504 或明确的 MCP 错误，前后必须实测目标恢复，且停机窗口内目标成功审计增量为零。上述例外不适用于任何对照。用第 19 个有序样本计算 20 次调用的 p95，Generic 不超过 500 ms，保留订单和同伴各不超过 2 秒，意外错误为 0。任何失败停止验收，已缩容时尝试恢复原副本，核对现场后清场。
- 恢复及 A → B → A 都必须保留非目标 Pod、镜像、重启计数、部署规格、网络与目录状态。检查 `receipt-fault.json`、`receipt-roll.json`、台账以及退出、排空、历史回执。业务容器按 `Recreate` 独立更新，目标可短暂停机。只有完整闭环通过才接受最终汇总。

## 二、检查和生成隔离登记

从平台仓库根执行。以下示例使用 PowerShell 7.4，参数值由 CI 注入。`MCP_BUNDLE`、`MCP_PLATFORM_LOCKS` 和 `MCP_CONTROL_EVIDENCE` 分别指上表三个独立目录。`MCP_LAB_EXPORT` 为独占的全新绝对路径。运行前将 Python 环境切换至已安装 M4 依赖的解释器。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$py = (Get-Command python -CommandType Application | Select-Object -First 1).Source
$entry = 'tests/k3s/lifecycle.py'
$bundle = (Resolve-Path $env:MCP_BUNDLE).Path
& $py $entry inspect $bundle
```

`inspect` 不调用集群。检查业务映射、只读声明、UUID 参数、实际嵌套查找、镜像摘要、任务、报告、锁和文件差异。返回文件摘要、规范和整包 SHA-256。整包摘要的输入为按文件名排序的文件名到小写 SHA-256 的紧凑 JSON 对象，UTF-8 编码。分发原始文件时保留换行和编码。审批方基于核准内容提供 `MCP_APPROVED_BUNDLE`，执行方不可把本地输出自动当作审批。

```powershell
$approved = $env:MCP_APPROVED_BUNDLE
if ($approved -cnotmatch '^[0-9a-f]{64}$') { throw '缺少批准摘要' }
& $py $entry stage $bundle --approved $approved --platform $env:MCP_PLATFORM_LOCKS --evidence $env:MCP_CONTROL_EVIDENCE --destination $env:MCP_LAB_EXPORT
```

`stage` 从平台 HEAD 导出受信工具、数据安装材料、测试资源及必要配置，生成隔离的 `partners.v1.json`、`isolation-services.json` 和证据集合。它不会改动原仓登记、公共镜像或活动集群。平台新建独立的本地登记提交，输出 `PASS staged`、服务名和完整提交号。请核对其 `artifacts/m4/source.json`、`lifecycle.json`、工具指纹、镜像证明和登记差异，在受保护任务中绑定该提交号 `MCP_LAB_COMMIT`。审批后不要继续编辑副本。

## 三、运行和关停

只使用批准的隔离 k3s。切换到导出目录，设置单个 `KUBECONFIG` 文件与 `M0_RELEASE` 归档目录的绝对路径。环境变量 `LAB_PULL_SECRET` 为本次空间的拉取引用名称。新空间准备与拉取授权仍由平台基础设施负责。

```powershell
Set-Location $env:MCP_LAB_EXPORT
$commit = $env:MCP_LAB_COMMIT
if ((git rev-parse HEAD) -cne $commit) { throw '登记提交不匹配' }
& $py tests/k3s/m4.py prepare
$owner = Get-Content artifacts/m4/owner.json -Raw | ConvertFrom-Json
$ns = $owner.name
$ns
```

由受信运维通道为这个名称和 UID 配置获批的只读拉取引用。不要将凭据写入业务仓、契约或命令行。随后在同一目录执行一次以下命令。

```powershell
& $py $entry run $ns --approved $approved --commit $commit
Get-Content artifacts/m4/lifecycle-results.json -Raw
```

| 自动阶段 | 强制条件 |
|---|---|
| 校验及计划 | 核对登记提交、脚本指纹、原始字节和 UID，复算三份受治理归档及其前序。隔离审批与清单绑定，禁止业务方提供 SQL |
| 环境及初始对照 | 生成服务受众、scope、逐工具审计密钥、测试证书及网络授权。预留滚动容量，保留订单作为对照。接入前获取用户真实可见清单并拒绝目标工具 |
| 接入及权限 | 激活批准的目录，逐一签发单工具 PAT，核验可见与不可见、跨工具、直读、导出、订单核对、缺 UUID 和多余字段。逐条核对成功追踪、调用目标与审计 |
| 凭据刷新边界 | v2 带 R 任务时强制执行。核对 `receipt-refresh.json` 的签发和消费时间、两次调用的凭据代次、行隔离、导出拒绝和登出结果。核验五条订单审计链 |
| 双副本并发 | v2 带 R 任务时强制执行。核对 `receipt-concurrent.json` 的 OAuth、同一 PAT、同授权不同 PAT 三组竞争及两组在途撤权。每组正例只发两次、消费两次，每组撤权消费零次 |
| 独立工具故障验收 | v2 带 R 任务时强制执行。选中工具删除 Pod、恢复、缩至零、四批对照、恢复。必须有 `receipt-fault.json`，不能跳过失败样本或重试凑数 |
| 可选规则变更 | 建立独立业务台账。对 B 和回退 A 分别执行 propose、begin、受前置条件保护的单镜像更新、现场观察与 reconcile。同一组逐工具 PAT 贯穿 A、B、回退 A，复核清单、实际结果、不可见行、双向互拒、直读拒绝和撤权。两个部署窗口内分别复核同伴工具、通用读取与订单服务 |
| 退出及对账 | 签发退出用 PAT，记录成功追踪，发布更高版本。先验证全部旧 PAT 被拒绝及旧摘要签发 409，再排空并按渲染清单差集清理。撤销目标审计登记，验证历史审计与原服务清单，回读数据库发布链 |
| 结束 | 复核非目标服务、共享镜像、数据投影、订单 Pod 和脚本指纹。完整通过才生成最终 JSON。不存在 R 任务时没有 roll 回执，不得据此声称通过规则发布 |

本入口面向隔离验证，选择一个新增服务与既有订单业务同场运行。使用 M4 的受保护上游、两个 Delegation 副本、库存 2 件的合成行和当前用户的订单。单个工具仅能读取一次。未授权数据源、扩展规则类型、非约定参数或资源档位都应在审批前阻断。测试不能借修改模板或复制验收脚本自行扩大支持范围。

`artifacts/m4/receipt-*.json` 为逐阶段记录。只有命令退出码为 0、整包摘要与登记提交相符、应有阶段全部出现，才可签收 `lifecycle-results.json`。不将临时身份、凭据、整个工作目录或完整运行日志交给业务方。验收方应留存脱敏证据、归档引用、变更前后镜像和台账记录。

M4 合成数据令牌有效期为 80 秒，在剩余 60 秒时进入提前刷新窗口。专项以 8 小时桌面会话的到期时间反推建会秒，取其后第 20 秒为参考点。在单会话、初始代次为 0 的隔离数据库中，临时触发器仅延迟票据插入事务，最多 3 秒。首笔订单必须满足 `-3000 < issuedMs < 0 < consumedMs` 且代次仍为 0。立即移除触发器，下一笔订单经另一副本成功后代次须为 1。再核对三类不可见行的直读和嵌套读取、无权导出、登出后拒绝和会话状态清零。错过边界即失败。禁止在共享数据库安装该触发器。

双副本专项在原跨界测试之后执行。提前核对 027，空库、历史升级和已治理库均应通过独立 PostgreSQL 检查。在一次性 M4 数据库中，[并发探针](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tests/k3s/lifecycle_concurrency.py) 临时在工具配额写入前暂停已授权的第一笔请求，保持正常的签发、消费与撤权逻辑。[客户端](../tests/k3s/lifecycle-client.mjs) 使用两个不同 Pod 地址，保留 TLS 校验。第二笔请求必须实际触发同一记录的刷新等待，或通过真实撤权接口删除该记录。3.5 秒内未观察到预期事件即失败。记录的 `overlapMs` 是暂停到观察到事件的间隔，不能用作服务延迟指标。PAT 代次数组按 Keycloak、Supabase 排列。核对六条独立审计链、授权范围及清场，结束后移除探针。禁止在共享数据库运行。

故障阶段的客户端总时限为 360 秒，包含三次批间配额等待。替换恢复到停机之间不再等待。若发生委托 403，需比对签发、消费时间和凭据代次，记录失败并从头复验。不得跳过代次校验、延长令牌时间或排除失败样本。

**故障处理**　任一断言失败即停止。不要复用已执行部分步骤的空间重复运行。先确认实际目录 head、台账是否 pending、运行镜像及在途请求，保留复盘证据。已切换的规则不能直接猜测状态或重放计划。一次性实验可在对账后按原 UID 销毁，在新目录和新空间重新验收。首次接入和退出允许受审公共配置变动，不能用单次切换样本证明全程零中断。

无论成败，按平台清场流程回收本轮空间。以下命令由原执行方在原隔离目录使用。已销毁或 owner 不匹配时不得手工补造 owner。

```powershell
& $py tests/k3s/m4.py destroy $ns
if (kubectl get namespace $ns --ignore-not-found -o name) { throw '临时空间仍存在' }
```

## 四、回归与证据

提交前执行 `python -m unittest discover -s tests/k3s -p test_lifecycle.py -v`，再运行原有治理、目录和 k3s 脚本测试。CI 使用 `Test-MultiRule.ps1` 在隔离消费仓实际安装 CLI，执行正确调整、跨工具、白名单扩大、错误目标、版本降级和快照漂移等检查。CI 只运行离线检查。实际集群演练与镜像推送应走获批隔离通道。历史的 Partner 多代次重接入测试继续保留，新增业务走这里的三个命令，无需扩写历史专用测试。
