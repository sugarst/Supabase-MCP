# 独立 K3s 环境的发布输入

默认复用同一 K3s 集群中已就绪的独立底座。应用团队只在 MCP 命名空间发布资源。底座所有者独立维护 Supabase 和可选的 Keycloak，包括数据库、签发密钥、版本、备份和网络入口。仅全套自建的隔离验收环境选择 `IsolatedLab`。下列示例不含现网地址、凭据或审批。

## 1. 生成待审批计划

使用现有 [GenericMcp.Catalog](../../../tools/GenericMcp.Catalog/Program.cs) 生成锁定镜像摘要的候选及请求。目录请求中的 `environment` 同时是独立命名空间和目录环境名。使用 `registered` 时必须带 `registry`、`registrySha256` 和正确的前序候选。将以下字段作为 `runtime` 对象加入请求。禁止在计划中嵌入 kubeconfig、Secret 值或签名私钥。

| 字段 | 来源及约束 |
|---|---|
| `authMode` | 省略或填 `Supabase` 选择 Supabase Auth service。企业环境显式填 `Keycloak`。当前已有 Keycloak 部署在重新生成计划前必须补上该字段。禁止按镜像或凭据自动推断身份源 |
| `dns`、`clusterDomain` | 从该集群验证过的 CoreDNS IPv4 与集群域，例如 `10.43.0.10`、`cluster.local`。模板允许到 kube-system 的 kube-dns UDP/TCP 53。NodeLocal DNS、自定义网络或纯 IPv6 需要先评审策略 |
| `origin` | MCP 规范 HTTPS 根地址，例如 `https://mcp.example.org:30443`，不含尾斜杠、路径或用户信息。8090、8445 为专用端口 |
| `foundations` | 默认必填，见第 2 节。省略 `layout`、`entryIp`，Entry 通过 Service DNS 寻址 |
| `layout`、`entryIp` | 仅隔离验收使用。指定 `IsolatedLab` 和预留的 Entry Service IPv4，已有 Service 须核对地址。此时禁止 `foundations` |
| `gatewayNamespace`、`gatewayName`、`listener` | 既有 Traefik Gateway 及允许该命名空间的 HTTPS 监听器。核对外部证书、域名、来源 Pod 标签和 Gateway API 版本。入口后端为 Entry 的 8090 |
| `images` | 默认取候选 `images` 的全部名称，去掉 `postgrest`，加入 `docs`。仅隔离验收保留 `postgrest` 并加入 `db`、`auth`，企业隔离验收再加入 `kc`。值使用完整的 `registry.example.org/team/name@sha256:<64位小写十六进制>`。候选内的名称须匹配其摘要 |
| `signingKid`、`signingModulus` | Delegation 内部网关签名公钥的 kid 和无填充 Base64URL 编码的 n。固定 RS256、指数 AQAB，至少 3072 位。核对与签发端公钥一致，和 Supabase Auth service、Keycloak 各自的签发密钥隔离 |
| `delegationCertificateSha256`、`configRevision` | Delegation 客户端叶证书 DER 的 SHA-256 小写十六进制指纹，及外部不可变配置清单的版本号（DNS 标签）。需由发布方核验版本与实际 Secret、CA、realm 导出物的对应关系。变更版本会滚动更新客户端。数据库证书轮换须单独安排维护窗口 |

以下示例使用已由审批方提供的注册表、注册表摘要、锁文件、契约快照和非敏感环境配置。首次修订假定可见性已按要求准备好。新目录必须不存在。已有目录的变更需要从活动台账取得前序目录和摘要，不能复用首次发布参数。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:MCP_CATALOG_OUTPUT = (Resolve-Path 'artifacts/catalog').Path
$env:MCP_CATALOG_IMAGES = (Resolve-Path 'artifacts/approval/images.json').Path
$registry = 'artifacts/approval/registration.json'
$approved = (Get-Content -Raw 'artifacts/approval/registration.sha256').Trim()
$catalog = 'tools/GenericMcp.Catalog/bin/Release/net10.0/GenericMcp.Catalog.dll'
dotnet restore tools/GenericMcp.Catalog --locked-mode
dotnet build tools/GenericMcp.Catalog -c Release --no-restore
dotnet $catalog compile $registry $approved $env:MCP_CATALOG_OUTPUT artifacts/candidate
@{
    environment = 'mcp-isolated'
    profile = 'registered'
    registry = $registry
    registrySha256 = $approved
    directory = 'artifacts/candidate/r1'
    revision = 1
    previous = $null
    visibility = @{}
    runtime = Get-Content -Raw 'artifacts/approval/runtime.json' | ConvertFrom-Json -AsHashtable
} | ConvertTo-Json -Depth 12 | Set-Content artifacts/approval/request.json
dotnet $catalog plan artifacts/approval/request.json
```

`runtime.batches` 的每一项包括 `name`、`gate`、`timeoutSeconds` 和独立的 Kubernetes List `resources`。没有 runtime 的目录计划只用于候选复核，含未绑定的 DNS、JWKS 等占位值。不要直接应用 Kustomize 输出。目录工具只做本地渲染和审批校验，不连接集群、不执行 SQL。正式交付必须从干净提交重算，审批绑定 `planSha256`，不得二次替换域名或镜像。

## 2. 已就绪的独立底座（默认）

下面是企业模式的 `runtime` 片段，其余字段按上表补齐。使用默认 Supabase Auth service 时同时删除 `authMode` 和 `foundations.keycloak`。两种模式都需要 Supabase。认证模式与部署方式分别选择。

```json
{
  "authMode": "Keycloak",
  "foundations": {
    "supabase": {
      "namespace": "supabase",
      "issuer": "https://project.example.org/auth/v1",
      "databaseName": "postgres",
      "api": {"service": "api", "app": "gateway", "port": 443, "targetPort": 8443},
      "database": {"service": "postgres", "app": "db", "port": 5432, "targetPort": 5432}
    },
    "keycloak": {
      "namespace": "keycloak",
      "issuer": "https://sso.example.org/realms/team",
      "exchangeClient": "exchange",
      "api": {"service": "iam", "app": "sso", "port": 9443, "targetPort": 8443}
    }
  }
}
```

公开签发者与 MCP 入口分域。内部请求使用 `<service>.<namespace>.svc.<clusterDomain>:<port>`。命名空间彼此独立，API 与数据库使用不同 Service 和 Pod 标签。出站规则同时限定命名空间、Pod 的 `app` 标签与 DNAT 后的 TCP `targetPort`。底座方负责对应的入站规则。须确认实际 CNI、DNS、Service 端口映射和证书 SAN。当前不支持用集群外地址或 ExternalName 替代。

### 发布前核验

`runtime.foundations` 和 `runtime.preflight` 纳入计划摘要。后者列出发布方必须完成的检查，编译器不联网，也不代替放行审批。任一项未验证时停止发布。

1. 核验目标库、平台基线、目录状态、各受限登录与 TLS。已有库禁止重放 [install.sql](../../../docs/migrations/platform/install.sql)。核对 [双模式接入](../../../docs/MCP-统一认证-双模式接入.md) 所列身份函数权限。原生模式必须实际验证登录、注销和账号禁用。
2. Supabase 内网 HTTPS 入口提供 `/auth/v1` 和 `/rest/v1`。校验非空非对称 JWKS、公开 issuer、用户身份、Publishable Key 和刷新。REST 路由应指向底座为 MCP 准备的 PostgREST，使用 [mcp_gateway 登录](../../../docs/migrations/platform/009_permissions.sql)，核对用户 JWT、RLS、跨租户拒绝和候选连接池预算。不得直接假定共享 REST 实例满足权限要求。启用 Storage 等功能时一并核验对应 API。
3. 企业模式核验独立 Keycloak 的公开登录地址、回调、内网 TLS 和相同 realm 的公钥、内省、事件读取及令牌交换。MCP 的公开入口不代理 realm 或管理接口。只有 Delegation 和 Entry 可访问 Keycloak，Entry 只为业务提供指定 realm 的公钥。
4. 核验 `harbor` 拉取权限、各应用 `<app>-tls`、内部 mTLS 及 `/tls/ca.crt` 信任链。Entry 证书须覆盖 `entry`。Generic 与 Delegation 可访问 Supabase API 和数据库，清理任务只访问数据库。业务服务沿用平台调用与审计路径，无底座直连权限。

### MCP 侧配置及发布

两种运行布局的内部 Gateway 固定 2 个副本，滚动时最多增加 1 个，允许不可用数为 0。前置批次仅为 Gateway 下发允许 1 个自愿中断的 PDB。按主机软分散，单节点没有节点级冗余。发布前核实调度容量、集群支持 lifecycle.sleep 和端点摘除耗时。Pod 内应用 8097 与 edge 8098 分别检查存活，edge 8099 检查目录就绪。Service 仅保留 8443 mTLS。不得将探针端口或内部 MCP 地址接入公开路由。切换到无状态 Gateway 需同时启用新版身份库和 Delegation，见[切换步骤](../../../docs/自研MCP-Gateway无状态化与多副本水平扩展技术方案.md#8-发布顺序与回退)。

两种布局共用 Delegation 的[探针模板](../phase2/delegation.yaml)。启动只检查 TCP 8081。HTTPS `8081/healthz` 初始延迟 5 秒，周期 5 秒，超时 3 秒。各副本独立检查活动目录、密钥和当前身份源，首次成功前不接业务。默认预热 JWKS 和会话检查，Keycloak 模式先完成事件对账。仅采信 204 的目录确认头。禁止让 Delegation 依赖 Gateway、Generic、业务或可观测服务就绪。排查步骤见[冷启动方案第 4.5 节](../../../docs/Generic-MCP-数据库连接与K3s冷启动治理技术方案.md)。

- `generic-env` 提供 `Supabase__PublishableKey`、只读与审计连接、审计关联密钥。`adapter-env` 提供 `IDENTITY_DB`、`PUBLISHABLE_KEY`、委托与所选身份源的凭据。三个连接字符串的主机、端口和库名必须匹配批准目标，使用 `SSL Mode=VerifyFull;Root Certificate=/tls/ca.crt;GSS Encryption Mode=Disable`。清理任务仅从 `maintenance-env` 读取 `PGUSER`、`PGPASSWORD`，通过 `identity-db-ca/ca.crt` 校验服务端。仅业务容器持有自己的工作负载和逐工具审计密钥。
- 编译器绑定身份源、签发者、资源、内部服务地址和数据库目标，Secret 不得覆盖。业务 Pod 从 `workload-identity` ConfigMap 获取三个验证字段，统一使用 `https://entry:8445/internal/workload/jwks`。原生模式在零业务阶段也要备好独立的 `WORKLOAD_SIGNING_KID` 和 `WORKLOAD_SIGNING_PEM`，由 Delegation 持有，`WORKLOAD_TOKEN_ISSUER` 由计划绑定。企业模式使用批准的 realm 和 `exchangeClient`。
- 候选镜像锁 `MCP_CATALOG_IMAGES` 仍覆盖完整的基础模板，包括 PostgREST。实际部署只使用 `runtime.batches`，默认没有底座镜像、PostgREST 边车、存储卷申请、固定 Entry IP 或 hostAliases。
- 首次按 `network → prerequisites → internal-entry → platform → business-<服务名> → maintenance → public-entry` 放行。逐批核验网络、Service 与外部配置、Entry 与 Docs 和目录激活、共享组件、各业务、清理首轮成功和公开入口。每个批次的 gate 和超时值以计划为准。
- `platform` 只部署 Generic MCP、Delegation、Gateway。先验收通用能力、授权与目录。已登记业务按服务名排序，每一批只含一个 Deployment，逐一验证 mTLS、授权调用、越权拒绝和审计。零业务时没有业务批次。Service、网络策略和网关配置由平台统一维护。
- 只创建一条指向 Entry 8090 的 HTTPRoute。MCP 客户端只连接精确路径 `/mcp`。根路径、文档、控制台、健康检查、发现、绑定和会话路径保留各自用途，仍受 Entry 及服务端控制。禁止公开内部 Gateway、Generic、业务服务和票据交换路径。常规部署按列出的路径分流。`IsolatedLab` 必须使用独占域名，将该域名的 `/` 前缀完整交给 Entry，未知路径由 Entry 返回 404，避免落到共享网关的默认站点。
- 从自建环境切换前应独立核对数据、绑定、签发者、证书、流量和回退方案。生成计划不会迁移数据，也不会删除原有资源或卷。禁止把缺少的资源自动视为可清理对象。

### 底座就绪证明

正式上线前，受信发布作业必须在应用第一批资源前验证 `runtime.preflight.checks` 的全部检查，并将证据与获批计划一起归档。Supabase 必须已就绪，选用 Keycloak 时还要验证它的独立 realm。任一失败都应停止，禁止自动切换认证模式。

### 一次性升级共享平台

部署对象仍为 Generic、Delegation、Gateway。现有 [Host 工程](../../../src/GenericMcp.Host/Program.cs) 使用同一个根 Dockerfile 产出可独立锁定的 Generic 和 Gateway 镜像，分别填入 `images.generic` 和 `images.gateway`。网关容器指定 `MCP_RUNTIME=gateway`，只运行[内部聚合](../../../src/GenericMcp.Host/Gateway/Aggregation.cs)。隔离演练的 `router` 镜像也须绑定这个版本。旧独立路由器镜像不能消费新配置。网关只读挂载签发公钥配置、成对目录和自己的 TLS 材料，没有数据库凭据、签名私钥、业务证明或用户令牌。

首次采用本运行方式需按平台变更审批，整体更新三个共享组件和证书、网络策略、挂载。禁止在混用两套镜像的副本上执行增量接入。新环境按冷启动批次执行。已有环境先评审切换、停流、数据保留和恢复，不能伪造空前序、重放安装脚本或清空活动台账。业务注册和既有业务规则升级不复用冷启动步骤。

### 原地更新目录和接入业务

1. 核验活动环境、前序目录和清单摘要，使用递增 revision。现有 `registered` 编译入口接收新服务的契约、镜像锁、身份与隔离预算。按 `shape.nested` 指定每个业务工具可见的最小字段。若原登记从未包含新服务，可用新登记序列的首项表示目标版本，将 `previous` 指向真实的前序归档。禁止为迁就编译重写历史候选。运行 `plan`，逐项检查 `inPlace.added`、`removed`、`targets` 和权限差异。未出现 `inPlace`、受保留的 Deployment 发生变化或真实基础配置与批准基线不符时，停止增量发布。
2. **预备新增服务**。仅为新增项准备服务证书（CN 和 DNS SAN 与服务名一致）、身份受众和授权、独立 Secret、Service、业务边车配置及 `business-<服务名>` 批次。先准备需要的网络策略和 `prepare.sql`，保留尚未退出的业务网络。零业务转首次接入时补充 `workload-identity`。验证业务就绪、证书、SDK 契约与凭据绑定，未激活的服务仍不可见。纯数据变更跳过业务部署。
3. **分发验证值**。每个 `<service>-proof` 中的 `workload` 和每个 `audit-<tool>` 必须分别使用独立的 32 字节随机数，编码为 64 位小写十六进制字符串。受信发布方按原始字符串的 ASCII 字节分别计算 SHA-256，以 64 位小写十六进制无换行存入两个固定名称的 Secret。Delegation 只挂载 `catalog-workload-verifiers`，键为服务名。Generic 只挂载 `catalog-audit-verifiers`，键为完整的 `服务名__本地工具名`。两个 Secret 都以完整目录挂载至各自的 `/proofs`，不要用 `subPath` 固定单个文件。运行时打开 Kubernetes 投影链接后，按同一文件句柄检查内容恰好为 64 字节并读取。零业务允许为空。保留现有键和在途所需键，禁止把原值、签名私钥或摘要文件写入 Git。不同业务不得复用凭据。现有业务换密钥须单独协调业务副本和新 revision。
4. **预置目录**。使用账本生成的补丁更新唯一的 `catalog-live`，同时放入 `generic.json`、`delegation.json`、对应的两份 `previous-` 前序文件及绑定四个摘要的 `transition.json`。合计超过 1 MiB 时禁止原地激活。三端以整卷只读挂载至 `/catalog`。使用资源版本保护，禁止 `subPath`、重建 Pod、改变 `configRevision` 或重发整套清单。仅改白名单通常只需更新这个对象。信任根、签名公钥、容量策略及软件升级单独处理。
5. **收集确认**。逐 Pod 读取内部就绪响应，Generic、Gateway 使用 8099 的 `/ready`，Delegation 使用 8081 HTTPS 的 `/healthz`。核对现场 Pod UID、镜像、就绪、期望副本和规范化模板。既有审批 JSON 需增加 `recipients`，包含 `environment`、`previousManifestSha256` 及 `pods`。每项填写 `component`、`uid`、`ready`、`templateSha256` 和下表的专属字段。证据由受信作业采集，不能从计划复制确认。滚动、扩缩容或副本替换后重新采集。

| 接收方 | 每个副本额外提供的字段和来源 |
| --- | --- |
| 三个共享组件 | `stagedPolicy`、`stagedProjection`、整数 `stagedRevision`，来自 `X-Catalog-Staged-Policy/Projection/Revision` 三个响应头 |
| Generic、Delegation | `activePolicy`、`activeProjection` 来自 `X-Catalog-Policy/Projection`。另交 `stagedVerifiers`，来自 `X-Catalog-Staged-Verifiers`。核对本角色候选所需键按名称序排列的 `名称=验证值\n` 拼接文本 SHA-256。同角色副本须一致 |
| Gateway | `activePolicy` 与 `activeProjection` 取自 `X-Catalog-Policy`、`X-Catalog-Projection`，须与前序一致。`routeSha256` 来自 `X-Gateway-Route`，核对已绑定公钥和资源的 `route.yaml` 文件原始字节。请求使用签名确认的版本 |
| 新增业务 | `contractSha256` 取实测并复核过的该服务完整工具契约摘要。另交 `readinessSha256`，指向该副本实际就绪、mTLS、身份和证明绑定的证据。缺少任何一项时不应审批 |

6. **激活与退出**。受信作业提交前重新核对现场，执行现有 `activation`，审批输出 SQL 后由授权角色执行一次。数据库核对前序，切换活动头和可见性。通过唯一 `/mcp` 刷新列表并复验允许和拒绝的调用。退出先阻断目标并排空，激活移除版后再执行 `after-drain.sql`，移除退出项的网络、服务、身份、证明和验证值。保留仍被其他业务引用的投影。激活前失败时撤回候选并恢复仍获批准的目录。激活后按新 revision 向前修复。旧委托可能因全局 epoch 更新而失败，禁止重放。

常规计划调用 `activation REQUEST APPROVAL` 时，审批对象除 `planSha256`、`businessApproval`、`dataApproval` 外必须提供 `preflight`。键集与计划中的检查名完全一致，值为各自证据文件的 SHA-256 小写十六进制摘要。目录编译器只核验审批、检查项和摘要格式，不执行真实探测，证据留在审批系统。没有 runtime 的离线候选和 IsolatedLab 均不得用作常规部署审批。`governed` 仅在固定的 `m4-isolated` 演练中生成带实验审批标识的合成事务，要求一次性 M4 命名空间和 UID。该路径拒绝绑定 runtime 的计划，不能给常规环境生成激活审批。

### 已登记业务的单镜像发布与回退

| 变更 | 发布范围 |
|---|---|
| 仅修改已批准范围内的业务规则，契约、SDK 锁、权限、容量和部署配置均不变 | 只更新一个已登记的业务容器。禁止执行目录激活、重放平台批次或重装底座 |
| 新增、撤销或重映射工具和服务，改变依赖、权限、投影、服务部署参数 | 走目录或平台变更审批，重新计算差异、容量和网关配置。按影响范围发布，保留其他已批准业务镜像 |
| 变更认证模式或底座 | 由对应维护方独立安排迁移与验收，另行核对会话、绑定和授权 |

1. 归档干净提交的 `plan`、受信 manifest、原始非敏感 `runtime` 输入和 SDK 锁摘要。构建现有 `tools/GenericMcp.Release`。业务团队提交规则、测试与镜像摘要。受信作业核验源码、冻结用例、SDK、能力、数据范围与产物一致性，账本不检查镜像内部代码。
2. 用 `dotnet $catalog implementation ARCHIVE.json` 建立基线。ARCHIVE 包含 `directory`、`manifest`（批准的 manifest.json 摘要）、`environment`、`epoch`（实际生效的正整数）、`sdk`（按服务名登记的锁摘要）、原始 `runtime` 和获批计划顶层的 `runtimeSha256`。后者绑定已渲染的全部批次、底座和前置检查，区别于整份计划的 `planSha256`。缺少两项 runtime 输入的输出仅供离线演练。
3. 通过标准输入向 `dotnet GenericMcp.Release.dll 受保护账本.db` 提交 JSON。每次带上最新 `observed` 状态和 `objects` 现场快照。按计划包含全部受管资源，保留目标真实 UID、resourceVersion、名称及命名空间。受信作业应对照实际对象还原受管字段，例如排除 Service 自动分配的地址和 API 默认字段，保留策略、容器、配置与路由差异，保留 Deployment 的 generation、status 和业务 Pod 的 spec、标签、删除时间及就绪状态，用于核验容量和发布进度。禁止直接拿计划当作现场观测。首次核验后只执行一次 `initialize`，保管批准引用及账本。
4. `propose` 的 `candidate` 仅含 `service`、同仓库不可变 `image`、40 位源码 `commit`、`version` 和验证 `evidence` 摘要。独立审批返回的计划 ID 后，`begin` 提交 `plan`、`approvedId`、`approval` 与现场 `deployment`。只向目标 Deployment 提交返回的 JSON Patch。它检查命名空间、名称、UID、resourceVersion、容器名和旧镜像，唯一写入是替换该业务容器的镜像。
5. 检查目标就绪、正反授权、审计、通用工具及其他业务连续性。重新采集现场，使用 `reconcile` 提交 `id` 和 `receipt` 摘要。初始化和平台发布对账核验全部已登记业务，单业务发布对账核验目标服务。控制器必须已处理当前代次，实际、已更新、就绪、可用副本数均须达到期望且没有多余副本。业务 Pod 须处于 Running 和 Ready，应用与代理的镜像匹配，旧 Pod 已退出。未完成时保留待执行记录，待就绪后重新采集并对账。状态冲突时冻结排查。回退走同样流程，增加 `rollback` 指向同一活动基线下已生效的历史序号。隔离槽位使用 Recreate，更新该槽位可能短暂中断。共享容量和服务可用性仍需实测。
6. 后续平台变更通过账本 `platform` 对照新候选。使用 `implementation ARCHIVE.json APPROVED_STATE.json` 复核合成后的镜像，按计划批次和资源标识使用复核后的对象，防止旧归档覆盖最新业务版本。禁止将扁平的 objects 一次性应用。

### 独立发布、配置变更和中断恢复

**账本及观测输入**。使用受保护的单一 SQLite 文件，在升级前先用原版本收清未决记录并备份。新版首次打开 v1 时核验完整性、顺序与摘要，在同目录保留一次性 `.v1.bak` 并切到 v2。未决、损坏或备份路径已存在都应停下排查。禁止清空数据库重试。备份不替代底座和集群实际状态核对。副本证据需要 Deployment、ReplicaSet 和 Pod 的 UID、命名空间、控制器归属、Pod 状态、每个容器的 `imageID`、`ready`、`restartCount` 和 `state.running.startedAt`。运行摘要必须能与批准镜像直接匹配。仅有镜像标签或无法核实的多架构索引不足以放行。

**R 类**。在同一平台基线下，两个不同服务可分别获批、登记和完成。同服务互斥，平台变更与所有单服务发布互斥。所有服务的最大滚动增量已计入平台预算。同一单元不能重复占用。提案通过 `openPeers` 记录当时尚未结束的其他业务发布。若它们在审批期间完成，开始发布时按台账核对已批准的镜像变化，保留这些服务的最新状态。目标服务或平台发生漂移仍须重新提案。审批前后复核 UID、resourceVersion 和 generation。运行补丁只测试命名空间、名称、UID、resourceVersion、容器名和旧镜像，再替换一次镜像。受信作业完成原入口正反业务回归后保存收据摘要。使用 `status.confirmed` 取得已确认的合成状态，`status.open` 列出全部未完成记录，指定 `id` 可查 `record`。并发批准可能共享计划顺序锚点，回退使用 `begin.sequence` 返回的实际审计序号。

| 中断情况 | 受信作业调用现有 `reconcile` 的处理方式 |
| --- | --- |
| 未观察到补丁 | 返回 `not-applied`，保持占用。取消前撤销旧作业写权限，确保资源版本已变、部署代次未变、旧镜像就绪，再传 `stage=cancelled` |
| 已替换但故障 | 原计划 ID 加 `stage=recover` 和故障证据摘要 `evidence` 生成恢复提案，确认前一摘要仍获准后，带其 `approvedId` 和 `approval` 重新提交。对当前 UID 和版本执行返回的受保护补丁。恢复后核对原镜像、就绪和业务结果，再提交 `stage=restored` |
| 取消或恢复封存 | `evidence` 包含原计划 `id`、审批引用 `approval`、旧作业隔离证据摘要 `fence` 和与顶层一致的 `receipt`。封存后重试须保持阶段、收据与证据一致。禁止仅因超时解除占用 |
| 作业丢失回执 | 核实活动状态和原计划，重送相同收据。不同收据阻断。发生撤权、对象重建或共享基线漂移时停止，保留未决记录并重新评审 |

**G 类及业务接入**。向 `platform` 提供 `candidateObjects` 和 `candidate`。后者含目标状态 `candidate`、完整的已批准 `delivery` 计划及其 `planSha256` 作为 `evidence`。确认旧版本、镜像、容量并集、运行计划和实际对象一致。纯数据变更只使用 `begin.catalogPatch` 更新 `catalog-live`，先测试资源身份、版本及原始数据。该步骤不构建镜像，不重放部署清单。新增服务先按现有流程准备目标业务和内部网络资源。

1. `stage=prepared` 提交原活动头的 `observed` 和已装载候选的对象快照，证据含 `plan`（目录计划摘要）、当前 `manifest`、`epoch`、`receipt`。只有当前共享副本和已批准候选一致才继续。仍须按原有预检、双审批和 `recipients` 流程执行数据库激活。
2. 复读数据库头。已切换时直接用新的 `observed` 和证据登记 `stage=activated`，不得为了补收据再次执行激活 SQL。对仍处于双快照状态的同一对象，在旧请求排空后执行 `activated.finalizePatch`。补丁测试 UID、资源版本和完整预备数据，只移除两份前序文件和过渡记录。收据丢失时检查账本与实际对象，仍未清理才用相同证据重取补丁。只有实际清单恢复到批准的单快照目标后才提交 `confirmed`。
3. `stage=confirmed` 证据另含共享组件的 `builds`、`pushes`、`rollouts` 增量和按 Pod UID 索引的 `pods`。每项含 `policy`、`projection`、`revision`。三个增量均须为零，当前 Pod 集合、镜像、启动时间及重启次数与原观测一致。确认后完成业务回归，提交最终 `receipt`。
4. 激活前失败，先撤销候选、复核原状态并隔离旧作业，确认 `catalog-live` 的 `resourceVersion` 已变化、原补丁失效后再审批取消。激活后禁止重放旧授权。先封禁受影响访问，保留失败证据并处理未决记录。无法证明一致时保持阻断，后续修正使用更高 revision 和新审批。

**C 和 S 类**。保留服务的权限、契约或 SDK 指纹不允许通过 R 或配置更新直接覆写。采用两次批准的退出和重新接入，先撤权并排空，目标服务在间隔内不可用。再次登记变更过的服务时，`candidate.upgrades.<服务名>` 提供 `from` 和 `to`（前后服务对象的规范摘要）、`drain`（排空证据摘要）和 `approval`，并指定新制品。其他服务沿用原版本。

[离线演练](../../../tests/architecture/Test-Projection.ps1)覆盖两种认证、配置补丁、共享容器重启拒绝、并发发布、取消、恢复和重放。绑定目录审批的用例必须在干净工作树运行。脚本使用合成对象和模拟证据，不连接集群。

## 3. 隔离验收的部署输入（仅 IsolatedLab）

对照[两种认证模式接入说明](../../../docs/MCP-统一认证-双模式接入.md)准备身份源、权限和业务受众配置。编译器把 `runtime.authMode` 写入 Delegation 的 `AUTH_MODE`。不要在 Secret 中覆盖此值。以下清单仍针对独立验收环境，包含数据库、Supabase Auth service 和 PostgREST。

- 独立命名空间、固定 UID、资源预算、可用的 local-path 存储和预留地址。仅新建 2 GiB 的 RWO `pgdata`，已有卷核对归属和实际容量，禁止缩容或重新初始化。启用 NetworkPolicy，核对 Service DNAT 后目标端口、DNS 和外部 Gateway 标签。
- 保留卷重新挂载时，`fsGroup` 可能为数据目录增加组写权限，导致 PostgreSQL 拒绝启动。每次启动都由数据库用户 UID 100 将 `/pg/data` 目录本身权限收紧至 `0700`，不递归修改数据文件。若属主不符或无法修改权限，停止发布，核对卷归属，禁止清空目录重试。
- `harbor` 为拉取凭据。`identity-db-ca` 为含 `ca.crt` 的 ConfigMap。服务端证书 Secret 为各应用的 `<app>-tls`，包含 `tls.crt`、`tls.key`、`ca.crt`。SAN 要覆盖实际连接名，Entry 为公开域名，库为 db。核对 mTLS 客户端用途和 CN。独立环境应提供隔离的信任链。
- `db-pass/pw` 只供空卷初始化。`auth-env` 包含 `DB_PASSWORD`、`GOTRUE_JWT_KEYS` 和该镜像要求的 `GOTRUE_JWT_SECRET`。密码使用高熵 Base64URL 无填充值。使用非对称签发密钥，显式声明签名用途，实测 ES256 的 `key_ops` 为 `["sign","verify"]`。核对公开 JWKS 非空和真实令牌的 kid、算法、issuer、aud 与普通角色，禁止旧 ANON_KEY 或本地对称验签回退。保留镜像定义的环境变量名称。
- 仅 Keycloak 模式需要以下资源。`kc-env/KC_DB_PASSWORD` 绑定 kc 库的 lab_kc。`realm` 以 Secret 挂载受控的 mcp realm 导入文件。校验客户端、回调地址、受众、事件读取权限及关闭事件详情。已有 realm 的更新由身份管理员单独执行。
- `generic-env` 的只读和审计连接分别用 mcp_readonly、mcp_audit_login。`adapter-env` 的 IDENTITY_DB 使用授权的身份登录。三者均配置 `Host=db;SSL Mode=VerifyFull;Root Certificate=/tls/ca.crt;GSS Encryption Mode=Disable` 和各自的凭据。其余字段见[委托设置](../../../src/GenericMcp.Delegation.Host/Settings.cs)和[目录绑定](../../../tools/GenericMcp.Catalog/Manifests.cs)。仅 Keycloak 配置 ISSUER 指向公开 origin 下的 /realms/mcp。两种模式的 RESOURCE 为 /mcp 完整地址，AUTH_URL 为 `https://api/auth/v1`。PUBLISHABLE_KEY 与 Generic 的 Supabase__PublishableKey 对齐。两种模式均配置独立关联密钥和网关签名。Keycloak 提供换票和事件读取凭据。Supabase 模式从首次启动就配置独立的 WORKLOAD_TOKEN_ISSUER、WORKLOAD_SIGNING_KID 和 WORKLOAD_SIGNING_PEM。不得覆盖编译器绑定的目录字段。
- 业务 `<service>-env` 只挂载三个声明字段。Supabase 使用平台配置的业务签发方、`https://<公开主机名>:8445/internal/workload/jwks` 和 `mcp-delegation`。Keycloak 的 Issuer 保持公开签发者，JwksUrl 使用 `https://<公开主机名>:8445/realms/mcp/protocol/openid-connect/certs`。该端口只在集群内提供公钥，凭 hostAliases 指向 Entry。工作负载及逐工具审计密钥按候选 Secret 引用独立提供。业务服务没有 DB 权限。
- 网关以 `MCP_RUNTIME=gateway` 启动并加载绑定后的 `route.yaml`。`maintenance-env` 为清理登录。核对发布镜像内的二进制、用户、证书权限、资源限制及 NGINX 动态解析支持。
- **仅 IsolatedLab** 的 `rest-env` 必须提供 `PGUSER` 和 `PGPASSWORD`，对应同一受限 PostgREST 登录。保留签发者公开 JWKS 和角色配置。发布前将原连接串中的登录信息拆到这两个字段，移除原 `PGRST_DB_URI`，不要写入计划或命令行。模板固定访问 `db:5432/postgres`，与清理任务一样使用 `verify-full` 和 `/db/ca.crt`。不要使用管理员、清理或身份服务账号。常规独立底座不需要此 Secret。
- 每个隔离 Generic Pod 仅允许生成器添加一个 `wait-db`，复用锁定的 psql 镜像，只读取上述两个登录字段和只读 CA。在 Pod 内执行 `SELECT 1`，连接超时 3 秒，瞬态错误间隔 1 秒重试，每次初始化执行限时 60 秒。登录、证书及未知错误立即失败。初始化失败时 Kubernetes 可能重新执行，发布作业仍须遵守批次截止时间。
- Generic 的 `8099/ready` 保留目录版本确认。仅使用本地边车时，宿主先以 1 秒预算检查 `127.0.0.1:3001/ready` 的连接池和结构缓存。未就绪时返回 503，不签发就绪确认。管理端口只监听回环地址，禁止添加 Service 或 HTTPRoute。启动及存活检查仍使用 Edge 的 `8098/live`。

## 4. 隔离验收的分批及验收（仅 IsolatedLab）

由获批发布作业按顺序处理各 List，记录每个 gate 的证据。计时从该批首次应用起算。任一检查失败、超时或目标漂移都要停止，保留旧入口与 PVC。不能把所有批次展平一次 apply。首次安装与已有库核验是两个互斥操作。

| 批次 | 放行前必须检查 |
|---|---|
| network | 集群、命名空间归属和隔离性已确认。默认拒绝和成对放行规则有效 |
| prerequisites | Service 全部已创建，Entry IP、外部引用和存储声明正确。local-path 延迟绑定时等数据库调度后再核对 Bound |
| database | 本地 pg_isready 和 TLS 可用。空库由库所有者建立 auth_admin、其 auth schema 及专用角色，仅 Keycloak 模式建立 kc 库和对应角色，准备 auth.uid()、auth.jwt()、anon 和 authenticated，按[空库安装入口](../../../docs/migrations/platform/install.sql)校验并安装，授权专用登录。已有业务库仅核验，禁止重放安装。容器不执行平台安装 SQL |
| identity | API 的 wait-db 成功后仅启动一次 Supabase Auth service。验证迁移、签发、用户角色和文档首页。Keycloak 模式还须检查 realm。Supabase 模式检查 auth.sessions 表及会话函数的执行权限。禁止对外开放管理端口 |
| internal-entry | 核对内部代理及信任配置。Keycloak 模式验证 OIDC、公钥路径与事件读取。Supabase 模式的业务 JWKS 由下一批启动的 Delegation 提供，在 platform 批次验证。核对并应用候选 prepare.sql，经独立审批的 activation SQL 仅在需要推进目录时执行一次 |
| platform | 确认 Generic 初始化成功，边车结构缓存就绪。核对副本、摘要、epoch、投影、mTLS、委托、审计及跨租户隔离。使用受限路径进行带真实域名的端到端检查 |
| maintenance | 维护登录、CA、授权已验证后才启用 CronJob。首个任务成功是放行条件，综合验收继续检查五个周期 |
| public-entry | 最后应用 HTTPRoute，核对 Accepted、ResolvedRefs 和原域名回归。已有环境更新保留原路由，切换前先确认旧实例排空策略 |

完整门槛、回退及容器测试见[冷启动治理方案](../../../docs/Generic-MCP-数据库连接与K3s冷启动治理技术方案.md)。M0～M4 的实验运行器使用自己的隔离资源协议，实验文件另含 `dns` 与 `clusterDomain` 并随文件摘要批准，不能直接接收上述独立环境计划。
