# 独立 K3s 环境的发布输入

使用仓库根目录和受信的 .NET 10、kubectl。这里给出独立订单环境的约束，不含任何现网地址、凭据、审批或可直接应用的清单。共享 Supabase 的 `Provision.cs` 不用于此流程。

## 1. 生成待审批计划

使用现有 [GenericMcp.Catalog](../../../tools/GenericMcp.Catalog/Program.cs) 生成锁定镜像摘要的候选及请求。目录请求中的 `environment` 同时是独立命名空间和目录环境名。使用 `registered` 时必须带 `registry`、`registrySha256` 和正确的前序候选。将以下字段作为 `runtime` 对象加入请求。禁止在计划中嵌入 kubeconfig、Secret 值或签名私钥。

| 字段 | 来源及约束 |
|---|---|
| `authMode` | 省略或填 `Supabase` 选择 Supabase Auth service。企业环境显式填 `Keycloak`。当前已有 Keycloak 部署在重新生成计划前必须补上该字段。禁止按镜像或凭据自动推断身份源 |
| `dns`、`clusterDomain` | 从该集群验证过的 CoreDNS IPv4 与集群域，例如 `10.43.0.10`、`cluster.local`。模板允许到 kube-system 的 kube-dns UDP/TCP 53。NodeLocal DNS、自定义网络或纯 IPv6 需要先评审策略 |
| `origin`、`entryIp` | 规范 HTTPS 根地址，例如 `https://mcp.example.org:30443`，不含尾斜杠、路径或用户信息。Entry 使用预留且可分配的 Service IPv4。8090、8445 为专用端口。已有 Service 必须核对同一地址 |
| `gatewayNamespace`、`gatewayName`、`listener` | 既有 Traefik Gateway 及允许该命名空间的 HTTPS 监听器。核对外部证书、域名、来源 Pod 标签和 Gateway API 版本。入口后端为 Entry 的 8090 |
| `images` | 对象键等于候选 `images` 中的所有名称，另加 `db`、`auth`、`docs`。只有 Keycloak 模式再加入 `kc`。值用完整的 `registry.example.org/team/name@sha256:<64位小写十六进制>`。平台部分逐个匹配候选摘要，其余随最终计划审批。数据库服务端与等待客户端独立锁定 |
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

## 2. 部署方负责的输入

对照[两种认证模式接入说明](../../../docs/MCP-统一认证-双模式接入.md)准备身份源、权限和业务受众配置。编译器把 `runtime.authMode` 写入 Delegation 的 `AUTH_MODE`。不要在 Secret 中覆盖此值。以下清单仍针对独立验收环境，包含数据库、Supabase Auth service 和 PostgREST。

- 独立命名空间、固定 UID、资源预算、可用的 local-path 存储和预留地址。仅新建 2 GiB 的 RWO `pgdata`，已有卷核对归属和实际容量，禁止缩容或重新初始化。启用 NetworkPolicy，核对 Service DNAT 后目标端口、DNS 和外部 Gateway 标签。
- 保留卷重新挂载时，`fsGroup` 可能为数据目录增加组写权限，导致 PostgreSQL 拒绝启动。每次启动都由数据库用户 UID 100 将 `/pg/data` 目录本身权限收紧至 `0700`，不递归修改数据文件。若属主不符或无法修改权限，停止发布，核对卷归属，禁止清空目录重试。
- `harbor` 为拉取凭据。`identity-db-ca` 为含 `ca.crt` 的 ConfigMap。服务端证书 Secret 为各应用的 `<app>-tls`，包含 `tls.crt`、`tls.key`、`ca.crt`。SAN 要覆盖实际连接名，Entry 为公开域名，库为 db。核对 mTLS 客户端用途和 CN。独立环境应提供隔离的信任链。
- `db-pass/pw` 只供空卷初始化。`auth-env` 包含 `DB_PASSWORD`、`GOTRUE_JWT_KEYS` 和该镜像要求的 `GOTRUE_JWT_SECRET`。密码使用高熵 Base64URL 无填充值。使用非对称签发密钥，显式声明签名用途，实测 ES256 的 `key_ops` 为 `["sign","verify"]`。核对公开 JWKS 非空和真实令牌的 kid、算法、issuer、aud 与普通角色，禁止旧 ANON_KEY 或本地对称验签回退。保留镜像定义的环境变量名称。
- 仅 Keycloak 模式需要以下资源。`kc-env/KC_DB_PASSWORD` 绑定 kc 库的 lab_kc。`realm` 以 Secret 挂载受控的 mcp realm 导入文件。校验客户端、回调地址、受众、事件读取权限及关闭事件详情。已有 realm 的更新由身份管理员单独执行。
- `generic-env` 的只读和审计连接分别用 mcp_readonly、mcp_audit_login。`adapter-env` 的 IDENTITY_DB 使用授权的身份登录。三者均配置 `Host=db;SSL Mode=VerifyFull;Root Certificate=/tls/ca.crt;GSS Encryption Mode=Disable` 和各自的凭据。其余字段见[委托设置](../../../src/GenericMcp.Delegation.Host/Settings.cs)和[目录绑定](../../../tools/GenericMcp.Catalog/Manifests.cs)。仅 Keycloak 配置 ISSUER 指向公开 origin 下的 /realms/mcp。两种模式的 RESOURCE 为 /mcp 完整地址，AUTH_URL 为 `https://api/auth/v1`。PUBLISHABLE_KEY 与 Generic 的 Supabase__PublishableKey 对齐。两种模式均配置独立关联密钥和网关签名。Keycloak 提供换票和事件读取凭据。Supabase 模式有业务服务时配置独立的 WORKLOAD_TOKEN_ISSUER、WORKLOAD_SIGNING_KID 和 WORKLOAD_SIGNING_PEM。不得覆盖编译器绑定的目录字段。
- 业务 `<service>-env` 只挂载三个声明字段。Supabase 使用平台配置的业务签发方、`https://<公开主机名>:8445/internal/workload/jwks` 和 `mcp-delegation`。Keycloak 的 Issuer 保持公开签发者，JwksUrl 使用 `https://<公开主机名>:8445/realms/mcp/protocol/openid-connect/certs`。该端口只在集群内提供公钥，凭 hostAliases 指向 Entry。工作负载及逐工具审计密钥按候选 Secret 引用独立提供。业务服务没有 DB 权限。
- `router-env` 仅提供独立网关运行设置。`rest-env` 含受限 PostgREST 连接、签发者公开 JWKS 和角色配置。`maintenance-env` 为清理登录。两者数据库 TLS 使用 verify-full 和 /db/ca.crt。核对发布镜像内的二进制、用户、证书权限、资源限制及 NGINX 动态解析支持。

## 3. 分批及验收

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
