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

- `generic-env` 提供 `Supabase__PublishableKey`、只读与审计连接、审计关联密钥。`adapter-env` 提供 `IDENTITY_DB`、`PUBLISHABLE_KEY`、委托与所选身份源的凭据。三个连接字符串的主机、端口和库名必须匹配批准目标，使用 `SSL Mode=VerifyFull;Root Certificate=/tls/ca.crt;GSS Encryption Mode=Disable`。清理任务仅从 `maintenance-env` 读取 `PGUSER`、`PGPASSWORD`，通过 `identity-db-ca/ca.crt` 校验服务端。保留独立的 `router-env` 和逐工具审计、工作负载密钥。
- 编译器绑定身份源、签发者、资源、内部服务地址和数据库目标，Secret 不得覆盖。业务 Pod 从 `workload-identity` ConfigMap 获取三个验证字段，统一使用 `https://entry:8445/internal/workload/jwks`。原生模式有业务服务时，由 Delegation 使用专用业务密钥签发。企业模式使用批准的 realm 和 `exchangeClient`。
- 候选镜像锁 `MCP_CATALOG_IMAGES` 仍覆盖完整的基础模板，包括 PostgREST。实际部署只使用 `runtime.batches`，默认没有底座镜像、PostgREST 边车、存储卷申请、固定 Entry IP 或 hostAliases。
- 首次按 `network → prerequisites → internal-entry → platform → business-<服务名> → maintenance → public-entry` 放行。逐批核验网络、Service 与外部配置、Entry 与 Docs 和目录激活、共享组件、各业务、清理首轮成功和公开入口。每个批次的 gate 和超时值以计划为准。
- `platform` 只部署 Generic MCP、Delegation、Gateway。先验收通用能力、授权与目录。已登记业务按服务名排序，每一批只含一个 Deployment，逐一验证 mTLS、授权调用、越权拒绝和审计。零业务时没有业务批次。Service、网络策略和网关配置由平台统一维护。
- 只创建一条指向 Entry 8090 的 HTTPRoute。MCP 客户端只连接精确路径 `/mcp`。根路径、文档、控制台、健康检查、发现、绑定和会话路径保留各自用途，仍受 Entry 及服务端控制。禁止公开内部 Gateway、Generic、业务服务和票据交换路径。
- 从自建环境切换前应独立核对数据、绑定、签发者、证书、流量和回退方案。生成计划不会迁移数据，也不会删除原有资源或卷。禁止把缺少的资源自动视为可清理对象。

### 底座就绪证明

正式上线前，受信发布作业必须在应用第一批资源前验证 `runtime.preflight.checks` 的全部检查，并将证据与获批计划一起归档。Supabase 必须已就绪，选用 Keycloak 时还要验证它的独立 realm。任一失败都应停止，禁止自动切换认证模式。

### 原地更新已部署的只读目录

适用于已升级的独立底座部署。首次升级需发布新版 Generic、Delegation 和网关规则。初次安装走下文批次。普通白名单更新不得重跑冷启动批次。

1. 从活动台账取得前序版本和清单摘要，指定递增 revision。保留镜像锁、证书、业务映射、网关路由和平台 `configRevision`。使用 `registered` 重新编译并运行 `plan`。核验列、类型、过滤、导出、嵌套来源、RLS、可见性、客户端授权和当前平台差异。如果计划没有 `inPlace`，或现场与已批准的基础配置有差异，停止本路径，重新评审平台变更。
2. 从计划取唯一的 `catalog-live` ConfigMap，核对两份 UTF-8 文件的原始 SHA-256。仅更新这个对象，保留资源版本冲突保护。两端都将整个目录只读挂载到 `/catalog`，禁用 `subPath`。不要手工替换一个文件、调整 Pod 注解或修改 Secret。
3. 等待投影传播。受信发布方核实各 Deployment 的期望副本、现场就绪 Pod UID、模板、镜像与运行配置，排除滚动中或残留副本。逐 Pod 读取内部就绪响应（Generic 的 8099 `/ready` 转发至本机 `/healthz`，Delegation 使用 8081 HTTPS `/healthz`），避免通过负载均衡重复读到同一实例。Generic 和 Delegation 返回当前 `X-Catalog-Policy`、`X-Catalog-Projection`、`X-Catalog-Revision` 和对应的 `X-Catalog-Staged-*`。预备摘要仅表示文件已解析。核对网关进程使用的已绑定路由原始字节摘要以及挂载配置、Pod 未替换的现场证据。缺少证据时停止。
4. 在既有审批 JSON 中补充 `recipients`，包含 `environment`、`previousManifestSha256` 及 `pods` 数组。每项提供 `component`、`uid`、`ready`、`templateSha256`。模板按计划规范化，现场默认值只能按批准的差异规则处理。网关项另含 `routeSha256`，另外两个组件的每一项另含 `activePolicy`、`activeProjection`、`stagedPolicy`、`stagedProjection`、整数 `stagedRevision`。真实证据由受信发布方提供并保留，不能从计划复制出假确认。提交前重读现场，副本变化时重新收集。
5. 执行现有 `activation`，审查输出 SQL 后由授权角色执行一次。数据库同一事务校验前序、修订号并更新活动头和可见性。逐副本复核当前摘要，再通过唯一 `/mcp` 刷新列表并验证允许和拒绝的调用。激活前失败时将 ConfigMap 恢复到仍获批的内容。激活后优先阻断有风险的权限，按新 revision 向前修复。缺少匹配文件的实例拒绝请求，禁止回放旧票或旧审批。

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

[离线演练](../../../tests/architecture/Test-Projection.ps1)覆盖两种认证、零业务平台、两个已登记服务、单服务更新及回退，以及错误仓库、跨命名空间、平台漂移与错误摘要拒绝。

## 3. 隔离验收的部署输入（仅 IsolatedLab）

对照[两种认证模式接入说明](../../../docs/MCP-统一认证-双模式接入.md)准备身份源、权限和业务受众配置。编译器把 `runtime.authMode` 写入 Delegation 的 `AUTH_MODE`。不要在 Secret 中覆盖此值。以下清单仍针对独立验收环境，包含数据库、Supabase Auth service 和 PostgREST。

- 独立命名空间、固定 UID、资源预算、可用的 local-path 存储和预留地址。仅新建 2 GiB 的 RWO `pgdata`，已有卷核对归属和实际容量，禁止缩容或重新初始化。启用 NetworkPolicy，核对 Service DNAT 后目标端口、DNS 和外部 Gateway 标签。
- 保留卷重新挂载时，`fsGroup` 可能为数据目录增加组写权限，导致 PostgreSQL 拒绝启动。每次启动都由数据库用户 UID 100 将 `/pg/data` 目录本身权限收紧至 `0700`，不递归修改数据文件。若属主不符或无法修改权限，停止发布，核对卷归属，禁止清空目录重试。
- `harbor` 为拉取凭据。`identity-db-ca` 为含 `ca.crt` 的 ConfigMap。服务端证书 Secret 为各应用的 `<app>-tls`，包含 `tls.crt`、`tls.key`、`ca.crt`。SAN 要覆盖实际连接名，Entry 为公开域名，库为 db。核对 mTLS 客户端用途和 CN。独立环境应提供隔离的信任链。
- `db-pass/pw` 只供空卷初始化。`auth-env` 包含 `DB_PASSWORD`、`GOTRUE_JWT_KEYS` 和该镜像要求的 `GOTRUE_JWT_SECRET`。密码使用高熵 Base64URL 无填充值。使用非对称签发密钥，显式声明签名用途，实测 ES256 的 `key_ops` 为 `["sign","verify"]`。核对公开 JWKS 非空和真实令牌的 kid、算法、issuer、aud 与普通角色，禁止旧 ANON_KEY 或本地对称验签回退。保留镜像定义的环境变量名称。
- 仅 Keycloak 模式需要以下资源。`kc-env/KC_DB_PASSWORD` 绑定 kc 库的 lab_kc。`realm` 以 Secret 挂载受控的 mcp realm 导入文件。校验客户端、回调地址、受众、事件读取权限及关闭事件详情。已有 realm 的更新由身份管理员单独执行。
- `generic-env` 的只读和审计连接分别用 mcp_readonly、mcp_audit_login。`adapter-env` 的 IDENTITY_DB 使用授权的身份登录。三者均配置 `Host=db;SSL Mode=VerifyFull;Root Certificate=/tls/ca.crt;GSS Encryption Mode=Disable` 和各自的凭据。其余字段见[委托设置](../../../src/GenericMcp.Delegation.Host/Settings.cs)和[目录绑定](../../../tools/GenericMcp.Catalog/Manifests.cs)。仅 Keycloak 配置 ISSUER 指向公开 origin 下的 /realms/mcp。两种模式的 RESOURCE 为 /mcp 完整地址，AUTH_URL 为 `https://api/auth/v1`。PUBLISHABLE_KEY 与 Generic 的 Supabase__PublishableKey 对齐。两种模式均配置独立关联密钥和网关签名。Keycloak 提供换票和事件读取凭据。Supabase 模式有业务服务时配置独立的 WORKLOAD_TOKEN_ISSUER、WORKLOAD_SIGNING_KID 和 WORKLOAD_SIGNING_PEM。不得覆盖编译器绑定的目录字段。
- 业务 `<service>-env` 只挂载三个声明字段。Supabase 使用平台配置的业务签发方、`https://<公开主机名>:8445/internal/workload/jwks` 和 `mcp-delegation`。Keycloak 的 Issuer 保持公开签发者，JwksUrl 使用 `https://<公开主机名>:8445/realms/mcp/protocol/openid-connect/certs`。该端口只在集群内提供公钥，凭 hostAliases 指向 Entry。工作负载及逐工具审计密钥按候选 Secret 引用独立提供。业务服务没有 DB 权限。
- `router-env` 仅提供独立网关运行设置。`rest-env` 含受限 PostgREST 连接、签发者公开 JWKS 和角色配置。`maintenance-env` 为清理登录。两者数据库 TLS 使用 verify-full 和 /db/ca.crt。核对发布镜像内的二进制、用户、证书权限、资源限制及 NGINX 动态解析支持。

## 4. 隔离验收的分批及验收（仅 IsolatedLab）

由获批发布作业按顺序处理各 List，记录每个 gate 的证据。计时从该批首次应用起算。任一检查失败、超时或目标漂移都要停止，保留旧入口与 PVC。不能把所有批次展平一次 apply。首次安装与已有库核验是两个互斥操作。

| 批次 | 放行前必须检查 |
|---|---|
| network | 集群、命名空间归属和隔离性已确认。默认拒绝和成对放行规则有效 |
| prerequisites | Service 全部已创建，Entry IP、外部引用和存储声明正确。local-path 延迟绑定时等数据库调度后再核对 Bound |
| database | 本地 pg_isready 和 TLS 可用。空库由库所有者建立 auth_admin、其 auth schema 及专用角色，仅 Keycloak 模式建立 kc 库和对应角色，准备 auth.uid()、auth.jwt()、anon 和 authenticated，按[空库安装入口](../../../docs/migrations/platform/install.sql)校验并安装，授权专用登录。已有业务库仅核验，禁止重放安装。容器不执行平台安装 SQL |
| identity | API 的 wait-db 成功后仅启动一次 Supabase Auth service。验证迁移、签发、用户角色和文档首页。Keycloak 模式还须检查 realm。Supabase 模式检查 auth.sessions 表及会话函数的执行权限。禁止对外开放管理端口 |
| internal-entry | 核对内部代理及信任配置。Keycloak 模式验证 OIDC、公钥路径与事件读取。Supabase 模式的业务 JWKS 由下一批启动的 Delegation 提供，在 platform 批次验证。核对并应用候选 prepare.sql，经独立审批的 activation SQL 仅在需要推进目录时执行一次 |
| platform | 核对副本、摘要、epoch、投影、mTLS、委托、审计及跨租户隔离。使用受限路径进行带真实域名的端到端检查 |
| maintenance | 维护登录、CA、授权已验证后才启用 CronJob。首个任务成功是放行条件，综合验收继续检查五个周期 |
| public-entry | 最后应用 HTTPRoute，核对 Accepted、ResolvedRefs 和原域名回归。已有环境更新保留原路由，切换前先确认旧实例排空策略 |

完整门槛、回退及容器测试见[冷启动治理方案](../../../docs/Generic-MCP-数据库连接与K3s冷启动治理技术方案.md)。M0～M4 的实验运行器使用自己的隔离资源协议，实验文件另含 `dns` 与 `clusterDomain` 并随文件摘要批准，不能直接接收上述独立环境计划。
