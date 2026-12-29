# Generic MCP 数据库连接与 K3s 冷启动治理技术方案

> 依据 [main 基线 c67985afadd6](https://github.com/sugarst/Supabase-MCP/commit/c67985afadd64ec008c4b2cba062e778c94e33c1) 和 2026-12-28 的独立 K3s 环境记录编写。基线记录不计入新版本验收。代码实施、本地验证、集群验证分开记账，等待时间均为起始预算。

> 本文中同命名空间自建数据库、身份服务和 PostgREST 的八批流程适用于 `runtime.layout=IsolatedLab`。常规发布复用已就绪的独立底座，六批流程和前置检查见[部署输入](../deploy/k3s/overlays/README.md)。

## 1. 决策与范围

目标是让全新部署从第一次启动就能进入服务状态，同时消除 `libgssapi_krb5.so.2` 加载错误。两件事分开验证。

| 现象 | 决策 | 验收结果应当是什么 |
|---|---|---|
| Generic 和 Delegation 首次建立数据库连接时尝试加载 Kerberos 库 | 三条 Npgsql 连接显式关闭 GSS 会话加密协商，继续使用严格 TLS | 实际建立物理连接后无缺库日志，错误 CA 和错误主机名均无法连接 |
| Supabase Auth service 首次迁移时数据库连接被拒绝 | 数据库先就绪，API Pod 内先用数据库客户端验证同一网络路径，再启动 Supabase Auth service | 延迟在预算内时主容器只启动一次，超时后停止发布并给出失败原因 |
| Entry、Gateway、业务边车加载 NGINX 配置时找不到上游 | 先创建 Service，跨服务上游使用动态 DNS，保留证书名称和请求转发约束 | 上游暂时不可解析时 NGINX 不退出，恢复后新请求可达 |
| 现场部署包含仓库目录编译器未管理的基础服务 | 在现有部署目录声明环境差异，分阶段检查就绪，最后发布入口 | 全新部署可重复执行，例行更新不销毁数据库或重建入口 |

本方案面向现有独立订单只读环境。保持 .NET 10、MCP NuGet 精确版本 `2.5.0`、已批准的列投影、7 个 Generic 工具和 1 个订单核对工具。复用现有项目、目录编译器、部署脚本、镜像及测试框架。不新增独立项目、命令行工具、常驻监控程序或集群探针服务。下文的探针均指 kubelet 自带的容器生命周期检查。

本轮不迁移共享 Supabase 的账号或业务数据，不改变其签发方式，不引入旧密钥回退，不为解决启动问题扩大权限。共享底座与独立验收库的所有权及安装入口必须明确分开。

### 1.1 复审后的设计约束

- 现有目录编译器会复算候选和审批摘要。独立环境的最终 DNS、镜像、入口、JWKS、分批清单和非敏感配置版本必须一同进入现有计划摘要。不能只审批占位模板，再手改生成物。共享库准备程序不承接独立库的部署或凭据轮换。
- 预先创建全部 Service 需要防止依赖环。Entry 的内部 TLS 身份路由应独立于公开 HTTPRoute 启动，签发域名的内部地址应与 Service 的实际地址一致。不能令 Entry 的就绪条件反向依赖 Delegation 的身份守卫。
- 初始化容器必须能在客户端自身超时失效时终止。等待预算覆盖 DNS、TLS 和查询全过程，失败后不继续启动 Supabase Auth service。只允许 API 使用等待容器，不能给目录中的业务 Pod 开放任意初始化代码。
- 正常冷启动、注入故障、已有环境更新分开验收。离线渲染成功、一次容器启动和三次真实集群冷启动提供的证据不同。当前阶段不连接或发布到 K3s，真实集群项保留为发布前门槛。

## 2. 实测基线与证据边界

### 2.1 缺库日志与容器退出

现场 Generic 和 Delegation 分别运行两个副本，四个容器均记录过以下错误，四个容器重启次数均为 0。Order 主容器没有记录这一错误。

```text
Cannot load library libgssapi_krb5.so.2
Error: libgssapi_krb5.so.2: cannot open shared object file: No such file or directory
```

运行时为 Ubuntu 24.04 x86-64，两个宿主均基于 .NET ASP.NET 10.0.16，项目在 [Directory.Packages.props](../Directory.Packages.props) 固定 Npgsql 10.0.4。三条实际连接串均设置了 `SSL Mode=VerifyFull` 和根证书，均未显式指定 GSS 模式。抽查时可见的 PostgreSQL 会话使用 TLS 1.3，未使用 GSS 认证或加密。该快照不能代替分别触发只读、审计和身份连接的验收。

[Npgsql 的 GSS 会话加密说明](https://www.npgsql.org/doc/security.html) 说明了 10.0 默认使用 `Prefer`。Linux 环境缺少 Kerberos 库时，驱动可在检查 GSS 凭据时记录上述错误，然后继续尝试非 GSS 连接。当前数据库使用密码认证及 TLS，实际业务和审计均可完成。没有证据表明该日志导致下表中的重启。

### 2.2 七次启动重启

时间为 UTC+8。重启次数来自 Pod 状态，错误来自每个容器保留的最近一次退出日志。Kubernetes 未保留每次退出的完整日志，不能据此逐次还原全部七次失败。

| 工作负载 / 容器 | 重启 | 最近一次退出 | 确认的错误 |
|---|---:|---|---|
| api / auth | 2 | 10:50:29 | Supabase Auth service 执行数据库迁移时连接 `db:5432` 被拒绝 |
| entry / edge | 2 | 10:50:34 | NGINX 无法解析 `delegation` |
| gateway / edge | 2 | 10:50:38 | NGINX 无法解析 `delegation:8080` |
| order / edge | 1 | 10:50:37 | NGINX 无法解析 `delegation:8080` |

- PostgreSQL 在 10:45:42 已报告接受连接。API Pod 在 10:50:28 创建，约一秒后连接已解析出的数据库 Service IP 失败。**尚不能断言数据库未启动，或确定是 NetworkPolicy、Service 转发和端点传播中的哪一环。** 复现时需要同时记录 EndpointSlice、Pod 就绪变化和来自 API Pod 网络的连接结果。
- Entry 在 10:50:32 创建，Delegation Service 在 10:50:36 才创建。Gateway 和 Order 在该 Service 创建后约一秒内启动。Entry 明确存在创建顺序错误，另外两个边车也暴露了启动时静态解析的风险。
- 后续 9 个 Deployment、11 个常驻 Pod、18 个容器均就绪。`delegation-cleanup` 是每两分钟运行一次的短任务，正常的 `Pending → Running → Completed` 与常驻容器崩溃分开统计。

## 3. 数据库连接策略

### 3.1 三条连接统一处理

在已有配置加载或连接工厂内使用 `NpgsqlConnectionStringBuilder`，通过类型化属性设置 `GssEncryptionMode.Disable`，避免拼接字符串和重复键。目标环境应提供以下非敏感参数。

```ini
SSL Mode=VerifyFull
Root Certificate=/tls/ca.crt
GSS Encryption Mode=Disable
```

上述为参数示意。证书路径来自各工作负载实际挂载，不能强制所有环境使用同一文件路径。数据库主机名必须匹配证书 SAN。显式要求 GSS 的部署应报配置冲突，禁止悄悄降级。区分 GSS 会话加密与数据库身份认证，此方案只针对已确认使用密码和 TLS 的连接。未来如确有 Kerberos 需求，应单独评审系统包、凭据和认证策略。

| 配置来源 | 当前使用位置 | 拟改造点 |
|---|---|---|
| `generic-env` 中的 `Database__ReadOnlyConnectionString` | [DatabaseOptions](../src/GenericMcp.Core/DatabaseOptions.cs)、[Generic Program](../src/GenericMcp.Host/Program.cs) | 绑定一次、规范化一次，校验后把同一份选项交给依赖注入与直接消费者 |
| `generic-env` 中的 `Audit__ConnectionString` | [PostgresAuditSink](../src/GenericMcp.Host/PostgresAuditSink.cs) | 在创建数据源前应用策略，保留独立审计角色、连接池上限、命令超时及关联密钥校验 |
| `adapter-env` 中的 `IDENTITY_DB` | [Delegation Program](../src/GenericMcp.Delegation.Host/Program.cs) | 在现有 builder 中显式设置，保留 VerifyFull、连接池限制和错误信息保护 |

基线中 `Configure<DatabaseOptions>` 与 `Get<DatabaseOptions>()` 分开绑定。本次由 [PostgresConnection](../src/GenericMcp.Host/PostgresConnection.cs) 统一校验，Generic 只绑定一次，向依赖注入提供同一份选项。[CatalogGate](../src/GenericMcp.Host/CatalogGate.cs)、[ToolRoles](../src/GenericMcp.Host/ToolRoles.cs)、[SchemaIntrospector](../src/GenericMcp.Tools/SchemaIntrospector.cs) 和 [NpgsqlReadOnlySqlExecutor](../src/GenericMcp.Tools/NpgsqlReadOnlySqlExecutor.cs) 共享规范化结果。审计及身份连接复用该实现，禁止记录连接串。

[配置样例](../src/GenericMcp.Host/appsettings.json) 已对齐 VerifyFull。非开发环境的只读和审计连接会拒绝 Require、VerifyCA 及未指定严格校验的输入。开发夹具可以显式使用本地非 TLS 连接。Delegation 始终要求 VerifyFull。更新前须核对 CA 和 SAN。

### 3.2 实施边界

- 在环境 Secret 的受控生成来源同步声明策略，保持配置和运行时一致。使用 KeyPerFile 且关闭热加载的服务需要滚动更新，单独修改 Secret 不能证明新连接已生效。
- 保持 [Generic 运行镜像](../deploy/k3s/Runtime.Dockerfile)、[根构建入口](../Dockerfile) 和 [Delegation 镜像](../src/GenericMcp.Delegation.Host/Dockerfile) 的精简基础层。无需安装 Kerberos 软件包、降级 Npgsql 或过滤错误日志。
- 不把 Npgsql 参数复制给 PostgREST、Supabase Auth service、Keycloak JDBC 或 `psql`。它们各自使用对应驱动的 TLS 参数。Order 未直接使用上述三条数据库连接，不因包含 Npgsql 程序集而增加数据库凭据。

## 4. 解决跨服务 DNS 与启动顺序问题

### 4.1 从配置源修改 NGINX

现场边车为 NGINX 1.30.5。开源版本从 1.27.3 起支持 upstream 中的 `resolve`。根据 [NGINX upstream 文档](https://nginx.org/en/docs/http/ngx_http_upstream_module.html#resolve)，需同时提供 DNS resolver 和用于该上游组的共享内存区。部署前以实际镜像执行版本检查及 `nginx -t`，不可只审核模板文本。

| 配置来源 | 调整内容 |
|---|---|
| [公共 NGINX 模板](../deploy/k3s/phase2/nginx.conf) | 在 `http` 层统一设置集群 DNS、刷新周期和解析超时，保留客户端证书、证书验证、SNI 和 `proxy_next_upstream off` |
| [目录生成器 Manifests.cs](../tools/GenericMcp.Catalog/Manifests.cs) | 给 Gateway 生成的 Delegation 和每个已注册业务 upstream 添加独立 zone、完整 Service DNS 名和 `resolve`。覆盖新增业务，不写死订单名称 |
| [业务服务模板](../deploy/k3s/business/service.conf) | 处理业务到 Delegation 的委托兑换及到 Generic 的审计转发，保留限流、超时、调用方证书及逐工具路径 |
| [Generic 边车模板](../deploy/k3s/business/generic.conf) | 同 Pod 回环地址继续直接转发，不引入 DNS。核查生成的审计路径仍与业务端一致 |
| 环境侧 Entry 配置 | 为 Delegation、Keycloak、Docs 创建独立动态上游组，逐条迁移内部和外部 location。内部管理路由继续仅对指定身份服务调用方开放 |
| API 边车 | Supabase Auth service 在同一 Pod 内，继续使用回环地址 |

以 Gateway 到 Delegation 为例，下列为**渲染前示意**。占位符由受控配置生成步骤替换，不能原样提交给 NGINX。

```nginx
resolver __CLUSTER_DNS__ valid=10s;
resolver_timeout 3s;

upstream delegation_pool {
    zone delegation_pool 64k;
    server delegation.__SERVICE_DOMAIN__:8080 resolve;
    keepalive 16;
    keepalive_timeout 30s;
    keepalive_time 2m;
}

# 位于既有 server 内
location = /generic {
    proxy_ssl_name delegation;
    proxy_pass https://delegation_pool;
}
```

1. 从部署环境取得受信的 DNS 地址、集群域及命名空间，校验合法性。NGINX 自行解析时使用完整域名，不依赖 Pod 搜索域。按集群网络能力设置地址族，禁止将单个集群 IP 固化到通用模板。
2. 生成时确认每个上游组都有唯一 zone，所有占位符均已替换。保留当前 `proxy_ssl_name` 与证书 SAN 的对应关系，避免切到 FQDN 后 TLS 名称校验失败。测试反向代理路径、查询串、OAuth 回调、请求头白名单及流式响应。
3. 保持 DNS 的 UDP/TCP 53 出站规则，并核对实际 DNS 路径。使用 NodeLocal DNS 等环境时应按实际目标限制出站。解析器仅接受部署配置中的受信地址，不允许客户端请求决定上游。
4. 公共代理建连上限 3 秒，业务兑换等路径保留更短的 2 秒上限。上游暂不可用时请求快速失败，NGINX 保持运行。依赖恢复后用**新请求**验证自动恢复，不自动重放 MCP 调用、OAuth 交换、审计或数据库迁移。TTL 是刷新参数，不是恢复时间承诺。
5. 独立计划中 Order 只允许在 Entry 的 8445 读取 Keycloak 公钥。Delegation 使用 8443 访问内部签发与事件路径。8090 仅允许受控 Gateway 访问，9000 不公开。Order、Delegation 使用 `hostAliases` 将公开签发域名定向到内部 Entry。该映射不随 Service IP 自动改变。常规更新保持 Entry Service 身份稳定。若必须重建，先重新取得真实地址，更新相关 Pod 模板并滚动验证，或采用受控的集群内域名解析方案。不得把外部签发地址改成内部 Service 名，也不得让内部事件查询绕到公开入口。

### 4.2 Supabase Auth service 的数据库等待

在独立环境的 API Pod 使用 Kubernetes [初始化容器](https://kubernetes.io/docs/concepts/workloads/pods/init-containers/)，复用已锁定摘要的 PostgreSQL 客户端镜像。它与 Supabase Auth service 共享 Pod 网络及网络策略。单独的外部 Job 成功不能证明新 API Pod 已能连库。

| 检查 | 设计要求 |
|---|---|
| 就绪前提 | 数据库 Service 有就绪端点，数据库接受连接。数据库的本地就绪使用 `pg_isready`。API Pod 直接用 `psql` 检查 DNS、TLS、登录和查询，避免前置的 `pg_isready` 把证书错误归为网络超时 |
| 可用性验证 | 使用与 Supabase Auth service 相同的数据库地址、端口、目标库、身份和 CA，以 `sslmode=verify-full` 执行 `SELECT 1`。`pg_isready` 单独成功不足以证明认证和 TLS 正确 |
| 最小权限 | 从同一受控配置源提供客户端所需的最少字段。只读挂载 CA 和必要凭据，禁止超级用户、默认 ServiceAccount 令牌、明文命令行口令及输出完整 URI |
| 重试边界 | 单次连接超时 3 秒，重试间隔 2 秒。外层 `timeout -k 2 60` 在 60 秒时发出终止信号，必要时 2 秒后强制退出。对临时连接失败重试，遇到明确的证书、授权或配置错误应尽早失败 |
| 失败行为 | 输出失败阶段、耗时和脱敏错误类别，退出非零。发布流程另设截止时间，阻断后续批次和 HTTPRoute 切换。Deployment 可能重试失败的初始化容器，不能把单次 60 秒误当作整个发布的超时 |
| 成功行为 | 等待容器退出 0 后由原 Supabase Auth service 入口执行自身迁移。只重试连通性检查，禁止包装迁移命令反复执行 |

[清理任务模板](../deploy/k3s/phase2/cleanup.yaml) 已采用先等待再执行 SQL 的模式，可复用设计思路。其维护身份和 SQL 仅用于周期性清理，不供 Supabase Auth service 使用。

### 4.3 容器检查与发布判定

Kubernetes 的 [启动、就绪和存活检查](https://kubernetes.io/docs/concepts/workloads/pods/probes/) 分别解决初始化时间、能否接流量和进程是否失去响应的问题。进程自行退出时，增加 `startupProbe` 无法阻止重启。优先修复动态解析和数据库等待，再补必需的检查。

| 组件 | 现状与建议 |
|---|---|
| PostgreSQL | 用本地 `pg_isready` 判断进程启动和就绪，给卷挂载及恢复留时间。来自 API Pod 的真实 TLS 查询另行验证。避免在恢复期间用激进 liveness 反复重启数据库 |
| Supabase Auth service / API | Supabase Auth service 只监听回环地址。API 边车以 `8098/live` 检查自身启动，以 `8099/ready` 转发到 `127.0.0.1:9999/health`，另验签发和 JWKS |
| Keycloak | 按[健康检查说明](https://www.keycloak.org/observability/health)启用管理 HTTP 9000 的 `/health/started`、`/health/ready` 和 `/health/live`，不创建对外 Service 端口。为首次导入和启动配置独立预算，OIDC 发现、签名密钥及事件读取作为发布门槛 |
| Entry | 检查本地 NGINX。内部身份代理先就绪，不以所有上游可用作为 Entry Pod 加入 Service 的前提 |
| Docs | 两种布局均在容器启动 3 秒后开始检查 `8080/docs/`。每 5 秒检查一次，超时 3 秒，连续 3 次失败判定未就绪。滚动更新保留旧副本直至新副本连续就绪 5 秒 |
| Generic / Order | 保留边车 `8099/ready` 对各自宿主的检查。Generic 启用本地 PostgREST 时先检查其连接池和结构缓存，再检查批准目录、激活版本与验证文件。独立底座跳过本机 PostgREST 检查。发布时另测真实查询、审计和业务调用 |
| Gateway | Edge 将 `8099/ready` 转发给内部网关 `1975/ready`，成功返回 204 及路由摘要和目录确认信息。转发能力需通过真实初始化和工具调用验证 |
| Delegation | TCP 8081 仅检查本机监听。各副本独立初始化，HTTPS `8081/healthz` 实时确认目录、身份守卫和密钥。详见第 4.5 节 |
| 清理 CronJob | 按 Job 成功结束、耗时、失败次数和并发策略检查，不要求成功退出的 Pod 持续 Ready |

对于没有可独立判断进程卡死的端点，先保留进程退出后的原生恢复机制，避免用外部依赖做 liveness。初始建议为就绪检查每 5 秒一次，超时 3 秒，连续 3 次失败移出流量。对慢启动服务单独测量初始化耗时并设预算。服务端口只向必要调用方开放，检查接口不得泄露连接配置和身份数据。

### 4.4 Docs 与 PostgREST 启动时序

数据库长期就绪只能证明已有实例可用。新 Pod 获取地址后，网络允许规则可能稍后生效。已观察到新 PostgREST 进程第一次连接被拒，约一秒后成功。仅凭客户端日志无法确定是哪条网络规则导致。Docs 的首次探测也可能早于 NGINX 监听。下面的改造分别处理两种时序。

| 阶段 | 适用条件与实现 | 验收要求 |
|---|---|---|
| P0 文档 | 两种布局。仅 Docs 使用单副本 RollingUpdate，`maxSurge=1`、`maxUnavailable=0`，预留额外一个 Pod 的资源。其他基础组件保持原策略 | 三轮更新连续访问首页及静态资源，检查旧副本保留至新副本稳定，正常启动无探针告警和重启 |
| P1 本地数据库等待 | 仅 IsolatedLab。使用 [wait-db 模板](../deploy/k3s/infrastructure/postgrest-wait.yaml)和锁定的 psql 镜像，在新 Generic Pod 里以同一受限 PostgREST 登录完成 TLS 查询 | 连接暂时不可达时先等待，不启动正式容器。错误 CA、登录或权限直接失败，不输出连接资料。正常启动时 PostgREST 无初始连接重试 |
| P2 就绪检查 | 仅当 `Supabase__UsePostgrestSidecar=true` 时检查回环管理端点 `127.0.0.1:3001/ready`。专用客户端使用 HEAD、1 秒超时，不带用户令牌、不跟随重定向 | 只有 200 才继续目录检查。异常、超时及其他状态返回 503。恢复后再返回原有确认头。存活检查独立，不对外映射管理端口 |
| P3 模式边界 | 常规部署继续复用已就绪的 Supabase，按需接入 Keycloak。两种登录模式均通过唯一 `/mcp` 入口和内部网关聚合业务 | 离线投影覆盖两种认证与两种布局。常规部署无 PostgREST 容器、等待容器或 rest-env 依赖。单独更新业务镜像不改变平台和底座 |

检查等待容器的执行记录与边车日志时应分开统计。前置查询确认的是当时的连接能力，后续网络波动仍由 PostgREST 原生恢复机制处理。等待、探针延迟和滚动策略均不能保证任意负载下永无瞬态告警。上述现场验收需要实际发布后单独记录。

### 4.5 Delegation 独立初始化与就绪治理

**现场基线**　`36225ef` 的三轮验收中，前两轮新 Pod 无该告警。第三轮一个 Delegation 副本于 18:16:19 启动，18:16:22～33 出现 4 次就绪 503，18:16:38 就绪。另一副本约 3 秒就绪，两者都没有重启。旧版 Keycloak 后台对账在失败后固定等 15 秒，探针同时检查身份、目录和密钥。记录符合首次失败后等待下一轮的特征，缺少分阶段错误，无法追认具体失败点。4 次探针失败也不代表身份服务发生了 4 次故障。

**边界**　底座就绪后，新副本仍须从自己的网络路径建立 TLS 连接、核验活动目录和密钥，并完成所选身份源的首次检查。每个副本只运行一个[初始化任务](../src/GenericMcp.Delegation.Host/DelegationReadiness.cs)。常规部署复用预置 Supabase，按需选择 Keycloak。启动不请求 Gateway、Generic MCP、业务 MCP 或遥测服务。业务通过 SDK 复用 Generic MCP，独立发布不触发平台重新初始化。对外仍只有一个 MCP 路径 `/mcp`，业务由内部 Gateway 渐进聚合。

```mermaid
flowchart TD
    A[Delegation 本地配置通过] --> B[TCP 8081 监听]
    A --> C[后台核验活动目录和密钥]
    C --> D{部署选定身份源}
    D -->|Supabase Auth service| E[预热 JWKS 并检查会话函数]
    D -->|Keycloak| F[获取读取凭据并核验事件配置]
    F --> G[读取管理员事件并登记撤权]
    E --> H[首次初始化完成]
    G --> H
    B --> I[HTTPS 就绪请求]
    I --> J{首次初始化已完成}
    H --> J
    J -->|否| K[限时等待后仍未完成返回 503]
    J -->|是| L[实时检查目录 身份状态和密钥]
    L -->|成功| M[204 和目录确认头]
    L -->|失败| N[503 暂停接流量]
```

以下 P0～P4 仅指 Delegation，沿用现有宿主、测试项目和清单。

| 阶段 | 实施与前提 | 验收标准 |
|---|---|---|
| P0 诊断 | 使用现有日志和 Meter。初始化成功记录模式、尝试次数与总耗时。失败记录阶段、错误类别、尝试次数、启动后耗时和下次等待 | 能区分 `catalog`、`keys`、`pat_keys`、`portal_keys`、`jwks`、`native_ready`、`reader_token`、`events_config`、`admin_events`、`observe` 与运行期 `event_freshness`。不输出异常原文、URL、凭据、用户或事件正文。关闭遥测仍可运行 |
| P1 独立初始化 | 本地配置、证书和目录文件继续严格校验。后台先确认活动目录和密钥。默认模式预热非对称 JWKS 并检查 `native_ready`。企业模式要求启用管理员事件、关闭事件详情，读取事件并执行 `observe` | 首次成功前业务与兑换返回 503。探针共享初始化结果，探针断开不会取消后台任务。两模式互不回退 |
| P2 有界恢复 | 启动快重试窗口 30 秒。连接、解析、超时、瞬态数据库错误及 HTTP 408、502、503、504 按 250、500、1000、2000 毫秒退避，此后维持 2000 毫秒，每次另加 0～99 毫秒抖动 | HTTP 429 仅有有效 Retry-After 时允许快重试，遵守服务端等待下限。证书、权限、配置、无效响应及窗口不足转入至少 15 秒间隔的复查。后台只读事件请求遇到缓存凭据 401 可刷新一次。登录、兑换和业务写入不重放 |
| P3 就绪与运行期 | [部署模板](../deploy/k3s/phase2/delegation.yaml) 的 TCP 启动探针周期 3 秒、超时 2 秒、失败阈值 40。HTTPS 就绪探针初始延迟 5 秒、周期 5 秒、超时 3 秒、失败阈值 3、成功阈值 1 | 初始快重试期间探针最多等待 1.5 秒，含实时检查共用 2.7 秒取消预算。首次成功后不再等待。运行时逐次核对活动目录、身份和启用的密钥，只有 204 可作为放行证据。外部依赖不参与存活检查 |
| P4 回归 | 在现有 [Delegation 测试](../tests/GenericMcp.Delegation.Tests/DelegationReadinessTests.cs)和[部署投影测试](../tests/architecture/Test-Projection.ps1)覆盖两种认证及两种布局 | 验证并发、瞬态恢复、持续拒绝、目录与密钥失效、事件过期与恢复，以及无额外初始化容器。集群验收单独记录 |

**运行期**　Keycloak 每轮对账结束后等待 15 秒，限流时遵守更长的等待下限。只有完整成功才刷新时间，距上次成功达到 60 秒即未就绪。Supabase Auth service 首次成功后退出后台任务，探针继续检查 JWKS 缓存有效性及会话函数，普通验签和首次成功后的刷新保留 30 秒限频。两种模式都保留请求级身份、授权与撤权检查。可选指标为 `mcp.delegation.initialization.duration`（毫秒）和 `mcp.delegation.reconciliation.failures`，后者包含启动及后续后台失败。就绪失败按阶段查日志，严禁凭 503 携带的目录头放行。

**后续现场验收，尚未执行**　保留底座与数据，单独滚动 Delegation，按新 Pod UID 统计至少 20 个样本，从容器启动到首次 Ready 的 P95 目标不超过 10 秒。再做三轮应用冷启动。正常条件下目标为新 Pod 零启动探针告警、零就绪告警、零重启。单列旧 Pod 排空和故障注入事件。受控中断身份或数据库后核验拒绝、恢复和无重启，再测登录、委托、跨租户拒绝、业务读取与审计。持续故障必须暴露，禁止靠放宽身份检查或延长新鲜度窗口消除告警。

## 5. 声明式部署与启动顺序

### 5.1 明确仓库和环境的职责

现有 [K3s 部署说明](../deploy/k3s/README.md) 和 [Provision.cs](../deploy/k3s/Provision.cs) 只涵盖部分数据库准备工作。该程序当前固定指向共享 `supabase` 命名空间，仅支持 `secret` 和 `database` 操作。**不得将现有命令直接用于独立命名空间，不得在已包含业务数据的数据库重放安装。**

[独立环境输入与分批检查](../deploy/k3s/overlays/README.md)定义了实际字段、外部依赖和阶段顺序。只有向现有 `plan` 请求传入 `runtime` 才会生成独立部署资源。无该字段时只产生目录计划。

| 位置 | 职责 |
|---|---|
| 现有 `deploy/k3s/phase2/`、`deploy/k3s/business/` 和 `tools/GenericMcp.Catalog/` | 继续作为 Generic、Delegation、Gateway、业务服务、PostgREST 边车及清理任务的唯一模板来源 |
| `deploy/k3s/infrastructure/` | 独立 PostgreSQL、Supabase Auth service 与 API 边车、Keycloak、文档服务的工作负载、卷声明及最小网络策略。文档构建继续复用现有 `deploy/docs/` |
| `deploy/k3s/entry/` | Entry 两类监听、内部身份代理、公开路径白名单、静态文档转发及 HTTPRoute 模板 |
| `deploy/k3s/overlays/` | 说明环境名称、域名、DNS、镜像摘要和 Secret 引用。存储类固定为 local-path，资源预算在模板中维护。凭据、证书私钥、真实账号及临时验收数据不进入仓库 |
| 现有部署程序和验收流程 | 现有目录编译器的 [ColdStart.cs](../tools/GenericMcp.Catalog/ColdStart.cs) 生成八批 List、放行条件和截止时间。应用、等待、核对目标和证据采集由外部受控发布作业负责。对共享底座和独立空库分别做目标校验，不根据现有资源猜测部署模式 |

现有 [LabDeployment.cs](../tests/GenericMcp.K3s.Runner/LabDeployment.cs) 和 [ClusterTarget.cs](../tests/GenericMcp.K3s.Runner/ClusterTarget.cs) 继续拒绝实验清单中的 `initContainers`。Catalog 在 IsolatedLab 单独为 API 与 Generic 各生成一个受控的 `wait-db`。两者使用各自的受限登录。配置前先核对[隔离验收 Secret 字段](../deploy/k3s/overlays/README.md)。业务服务没有数据库凭据，不允许通过运行参数注入初始化代码。

目录编译和审批需覆盖实际部署结果。先明确可由环境替换的字段，在最终渲染后校验目标、上游地址、网络策略、证书名称、镜像和配置摘要。通过已有发布计划绑定候选，保留环境差异的可复核记录。重新生成目录时不得丢失 DNS 和等待配置。配置变化应触发相应 Pod 更新，禁止只热改线上 ConfigMap 后把本次差异遗留在集群中。

### 5.2 IsolatedLab 首次部署的依赖关系

```mermaid
flowchart TD
    A[核对目标和候选摘要] --> B[配置 卷 网络策略 全部 Service]
    B --> C[PostgreSQL 就绪]
    C --> D[空库安装或已有库只读核验]
    D --> E[API 初始化检查与 Supabase Auth service]
    D --> F[可选 Keycloak]
    D --> G[Docs 首页检查与滚动更新]
    E --> H[Entry 内部代理]
    F --> H
    E --> I[验证签发 公钥与事件读取]
    H --> I
    D --> J[准备审计登记与目录]
    I --> K[启动平台与业务工作负载]
    J --> K
    K --> R[Delegation 独立初始化和就绪检查]
    R --> L[验证目录 身份 业务与审计]
    K --> P[Generic Pod 内 wait-db 验证 TLS 查询]
    P --> Q[本机 PostgREST 连接池和结构缓存就绪]
    Q --> L
    G --> M[入口切换]
    L --> O[清理任务首次成功]
    O --> M
    M --> N[原域名回归与连续五轮清理验收]
```

1. **准备资源。** 校验集群、命名空间 UID、数据库归属、存储卷、镜像拉取和证书。先创建全部 Service 及必要访问规则，再创建消费者。检查源 Pod 到目标的实际路径。Service 名能解析不代表服务端口可用。
2. **准备数据库。** 全新空库按 [安装清单](migrations/platform/install.sql) 执行，已有库只核验结构、登录权限和目录状态。订单夹具只进入明确授权的隔离环境。保持现有数据卷，任何重建不得误触共享库。
3. **建立身份链路。** 启动 Supabase Auth service 及 Entry 内部身份代理。检查签发者、JWKS、令牌受众和普通用户角色。仅企业模式启动 Keycloak 并核验管理员事件读取。独立环境中曾出现测试账号角色为空，需验证正常注册或受控预置流程能生成 `authenticated`，不能以后置手工改库作为验收前提。
4. **准备候选。** 核验业务和数据批准记录、投影、工具列表及镜像摘要。先执行候选 `prepare.sql` 登记审计工作负载，核对可见性，再按受控流程发布。全新环境须在接入流量前确认 revision、epoch、证书指纹与运行策略一致。已有环境只在实际目录变更时按预期前序版本推进，禁止重复激活原计划。
5. **启动应用。** Generic、Delegation、Gateway 和已登记业务并行启动。Entry 内部身份路径可以先于公开业务路径工作。避免让 Entry 就绪等待 Delegation，同时 Delegation 又等待 Entry 提供身份事件读取。
6. **验证后开放。** 通过受控测试路径在保留预期主机名和 TLS 校验的前提下检查链路，再开放或切换 HTTPRoute。首次部署若尚无回调入口，使用受限验收路由验证，正式路由切换后再跑完整登录。清理任务须在数据库权限与网络验证后启用。

例行发布保留已有 Service、PVC 和入口。多副本服务逐批更新，检查可用副本及旧连接排空。单实例数据库、身份服务或采用 Recreate 的工作负载需明确维护窗口，不能承诺零停机。发布顺序用于减少竞争，单个 Pod 在节点重启、驱逐后仍须自行处理依赖尚未恢复的情形。

## 6. 分阶段实施与验收

阶段号仅用于本文。一次性收敛指同一份候选完成全部验收，实施时仍按阶段保留独立检查点。

| 阶段 | 前置条件 | 实施内容 | 可判定的验收标准 |
|---|---|---|---|
| P0 基线 | 确认代码版本、目标、隔离边界和可回退版本 | 记录部署清单、镜像 ID、配置摘要、事件、重启次数、前次日志及原数据校验值。隔离复现三类错误 | 每种现象均有时间线和观测字段。无法复现的原因标为待验证，不凭日志数量推断失败次数 |
| P1 连接策略 | P0 完成，三条连接的 CA 和 SAN 已核实 | 统一配置绑定、数据源及 Secret 生成，补齐示例、单元和真实连接测试 | 三条连接均显式禁用 GSS 协商并使用 VerifyFull，首次及重建物理连接无缺库日志。错误 CA、错误主机名均连接失败 |
| P2 动态 DNS | P0 完成，确认边车版本、服务域和 DNS 出站权限 | 修改公共模板、Gateway 生成器、业务和 Entry 配置，重新生成新旧业务组合候选 | 实际边车镜像语法检查通过。延迟创建 Service、短暂 DNS 故障及上游 IP 更换时 NGINX 不退出，恢复后新请求成功，mTLS 和访问限制仍生效 |
| P3 数据库等待 | P0 完成，明确 API Pod 网络和认证来源 | 增加受限等待容器、总时限、可分类错误及部署超时处理 | 延迟 30 秒时 Supabase Auth service 主容器只启动一次。超出预算、错误证书或权限不足时阻止接流量，无迁移重复执行和凭据输出 |
| P4 启动与就绪 | P1 至 P3 完成，明确每个检查的语义 | 按组件配置原生检查、Service 优先顺序、内部身份代理及入口切换条件 | 依赖中断时受影响调用安全失败，无循环等待和级联重启。恢复后可接流量，管理端点未公开 |
| P5 可重复交付 | P4 通过，明确环境模板及外部治理边界 | 固化基础服务和环境配置，更新已有运行器校验、部署说明、站点文档及交互图 | 相同输入两次渲染的非敏感配置一致。无未替换占位符或未批准漂移。全新安装与例行更新两条路径均可复核，已有库安装请求被拒绝 |
| P6 综合回归 | P5 完成，候选已批准，具备隔离集群和回退条件 | 干净构建、锁定摘要、连续三轮冷启动、故障恢复、登录业务和审计验证 | 达到第 7 节全部硬指标，形成逐轮证据。缺少真实环境时只记录离线结果，保留待验项 |

## 7. 试验设计和发布门槛

### 7.1 每轮如何计数

- 在隔离环境进行三轮独立冷启动。每轮从工作负载尚未创建时开始记录，持续到全部就绪、业务回归通过且完成至少五次连续成功的清理任务。三轮均使用同一候选摘要，至少一轮验证全新空库，另验证保留数据卷重建 Pod 的场景。不得为冷启动测试删除业务库或生产卷。
- 按命名空间、工作负载、Pod UID 和容器名记录启动时间、退出码、重启增量、事件和前次日志。记录 ReplicaSet 与 Pod 替换，防止只看最终 Ready 状态漏计失败。初始化容器重试、主容器重启、正常滚动替换和短任务完成分别统计。
- 每轮主动触发两份 Generic 和两份 Delegation 副本上的新物理连接，至少覆盖一次目录校验、真实读取、审计入库和身份会话。通过连接池重建或受控重建副本再验证，不能依赖未触发数据库访问的空闲日志。用 `pg_stat_ssl`、`pg_stat_gssapi` 检查会话，与客户端参数和证书反例交叉验证。
- 使用统一时区，记录 Service 创建、EndpointSlice 就绪、DNS 首次成功、SQL 首次成功及进程启动的时间点。证据只保存摘要、角色、错误类别及计数，排除密码、令牌、私钥、完整连接串及个人数据。

### 7.2 硬指标

| 类别 | 通过条件 |
|---|---|
| 启动 | 连续 3 轮正常冷启动全部通过，常驻主容器和边车非预期重启均为 0，初始化容器在预算内一次完成，无异常替换掩盖故障 |
| 日志 | 每轮 `libgssapi_krb5.so.2` 加载错误、NGINX `host not found in upstream`、Supabase Auth service 因数据库连接失败退出均为 0。不得通过降低日志等级达标 |
| 工作负载 | 在本次独立配置下 9 个 Deployment、11 个常驻 Pod、18 个常驻容器均就绪，Generic 和 Delegation 各 2/2，实际 imageID 与批准摘要相符。清理任务连续 5 次成功且不重叠 |
| 身份和入口 | 健康检查 204，匿名 MCP 401 且包含发现地址，OIDC、资源发现、控制台及文档可用。管理路径不可公开访问，旧路径不重新开放 |
| 只读业务 | 两个合成用户均能登录、绑定、初始化、枚举并调用 8 个工具。校验表、视图、六列描述、计数、列表、单行、CSV 和订单核对结果。跨用户、同用户不同租户均不可见 |
| 委托与审计 | 每人各核对匹配、金额差异、他人数据及租户不匹配，8 次核对均有业务审计和对应下游读取。单工具 PAT 仅获批准范围，撤销后调用被拒绝，退出后会话失效 |
| 数据与文档 | 既有用户、订单、绑定和历史审计的基线核对通过，新增测试审计单独统计。站点构建、链接和中英文搜索通过，入口、认证与架构图与实际链路一致 |

### 7.3 故障注入与停止条件

故障试验与正常冷启动单独统计，只在隔离环境执行。对 DNS 暂停、上游延迟或数据库短暂不可用，记录开始、恢复及首次重新成功时间。建议在依赖恢复并具备就绪端点后 60 秒内恢复新请求，最终预算以实测结果确定。

| 场景 | 必须观察到的行为 |
|---|---|
| Delegation Service 延迟创建、DNS 短时不可用 | Entry 和业务边车保持运行。恢复后通过正常请求重新解析，不能靠人工重启 |
| 上游 Service 换 IP | 动态上游更新成功，SNI 与客户端证书验证仍成立。Entry 的静态映射依赖按第 4.1 节单独验证 |
| 数据库延迟、拒绝连接或 API Pod 初始网络未就绪 | 等待动作发生在初始化阶段。延迟超预算时停止发布，保留诊断，不启动第二套迁移 |
| CA、主机名、密码、JWKS 或批准摘要错误 | 在相应环节拒绝连接或业务访问。禁止降级 TLS、绕过目录或恢复历史验签方式 |
| 运行期间数据库、身份服务短暂中断 | 新请求受控失败，关键检查失败时停止接流量，不能触发全链路重启。依赖恢复后复查数据隔离及审计完整性 |

## 8. 回退与交付物

1. **接流量前失败。** 停止后续阶段，保留上一可用入口和故障证据。首次部署无旧入口时保持不对外开放。不得删除 PVC、清库或覆盖共享身份配置。
2. **切换后异常。** 先限制新增流量。按批准记录成套恢复镜像、模板、配置引用和证书映射，不混用不匹配的投影与授权。若数据库目录已经推进，按 [目录治理 SQL](migrations/platform/023_catalog_governance.sql) 以新的 revision 和有效审批前向发布补偿版本，不回写 epoch 或重放旧审批。
3. **恢复后复核。** 重验 TLS、登录、工具范围、跨用户隔离、核对及审计。确认上一版本依赖已无请求后再按目录流程处理撤出。不得以回退为由降低证书校验要求。
4. **交付证据。** 归档源提交、候选与环境摘要、脱敏差异、逐轮启动时间线、异常分类、数据库校验、业务断言和回退结果。同步 [部署说明](../deploy/k3s/README.md)、[发布检查](发布检查.md)、[交付与治理](Generic-MCP-交付与治理.md) 及相关交互图。本文随 `docs/**/*.md` 自动纳入站点，发布前运行 `npm.cmd --prefix site test`。

## 9. 本轮实施及离线验收记录

| 阶段 | 已执行的检查 | 仍需在实际发布中核对 |
|---|---|---|
| P0 | 按第 2 节保存原环境时间线。隔离复现上游暂缺及数据库延迟 | 原网络拒绝的确切环节未确定，现场需保留端点与事件证据 |
| P1 | ASP.NET 10.0.16 Linux 镜像连接临时 PostgreSQL。模拟只读、审计和身份登录各建立两次无池连接，六次均确认 TLS，未见缺库消息。错误 SAN 和不受信任的 CA 均被拒绝 | 真实镜像的三条业务调用、真实证书及轮换 |
| P2 | 本机缓存的 NGINX 1.30.9 对订单候选五套配置执行 `nginx -t`。模拟 DNS 下 Docs 缺失时 Entry 返回 502，出现后请求成功。再更换 Docs IP，旧地址建连各 3 秒失败，本轮第 12 秒新请求成功，Entry 零重启。公开管理与健康管理路径均为 404 | 与批准边车摘要复测，注入 DNS 中断、上游换 IP 及 mTLS 失败 |
| P3 | 临时数据库延迟 30 秒，等待于第 32 秒成功。错误密码、主机名和 CA 均快速失败。不可达场景在第 60 秒退出，未打印连接串 | 实际 Pod 网络、Secret 权限及部署总时限 |
| P4 | 独立容器测试中，Supabase Auth service v2.199.0 在临时 auth schema 执行迁移，边车就绪和非空 JWKS 通过，主容器零重启。Keycloak 26.8.1 使用临时 kc 库，三个管理健康端点均为 UP | 正式 realm、事件读取、用户角色、令牌及入口路径，受控维护批次 |
| P5 | 订单快照和合成环境参数生成 8 批共 43 个对象。动态业务加入及退出、重复渲染、漂移拒绝、M0～M4 离线模拟和部署脚本自测通过 | 真实审批、存储和命名空间归属、网络策略执行、全新安装及例行更新 |
| P6 | .NET 10 Release 构建零警告，常规测试 535 项通过。额外的 TLS 夹具测试在本地 Linux 容器单独通过。两宿主已本地 publish，使用缓存基础层打包检查文件和 UID 1654，未构建正式候选。目录演练使用基线快照与测试摘要。站点根路径和 /docs 两种构建均通过页面、链接及中英文搜索检查 | 本轮未发布。第 7 节三轮真实冷启动、故障恢复及完整业务回归均待执行 |

复验入口为 `dotnet test GenericMcp.slnx -c Release`、`tests/architecture/Test-Projection.ps1`、`tests/architecture/Test-Architecture.ps1`、`tests/migration/Test-Deployment.ps1` 和站点测试。投影测试需备齐 CI 契约快照、业务包和 kubectl，仅使用本地 Kustomize。NuGet 审计源曾短暂不可用。恢复后启用在线审计，重新执行锁定还原、构建、测试和投影验证，结果均通过。四轮本地目录台账演练也已通过。

专用 TLS 测试见 [AuthOptionsTests](../tests/GenericMcp.Tests/AuthOptionsTests.cs)。仅在隔离网络设置 `MCP_TEST_POSTGRES_TLS=1`，由测试环境注入 PGPASSWORD。数据库别名 db 和 mismatch 指向同一实例，证书只覆盖 db。将受信 CA 和另一测试 CA 分别只读挂载到 /db/ca.crt 和 /db/other.crt。测试登录为 mcp_readonly、mcp_audit_login、lab_identity，均仅用于空库连接验证。不得复用生产账号。

### 9.1 提交后扩展回归

基于 [61eb2ec](https://github.com/sugarst/Supabase-MCP/commit/61eb2ec465c0d1a870f96e8a7ee384107d33c8d7) 的干净副本重新打包 SDK 和模板，采集当次契约快照。扩展回归发现 [DatabaseChecks](../tests/DatabaseChecks/Program.cs) 在建立第一条回环连接时仍触发缺库日志。该入口自行构造 SCRAM 测试连接，未经过宿主的连接工厂。本次补充显式关闭 GSS 加密协商，保留其临时空库、回环和无池约束。表中数据库结果取自修复后的复测。

| 检查对象 | 结果 |
|---|---|
| .NET 与客户端 | 常规测试 535 项、Linux 专用 TLS 测试 1 项、订单 34 项、库存 7 项、双工具样例 4 项和客户端契约 29 项通过。常规执行时跳过的 TLS 用例单独在隔离网络运行，计数一次 |
| 数据库 | 无网络 PostgreSQL 18 容器中的安装和治理 SQL 通过。另用 PostgreSQL 17.12 与 ASP.NET 10.0.16 运行实际 DatabaseChecks，库存、扩展、治理和非空库拒绝全部通过，输出无 GSS 缺库日志。覆盖七个库存 HTTP 工具、RLS、分页、CSV 核对、配对审计、并发撤权和回退 |
| 发布审批 | 用当次快照与测试镜像引用生成独立环境计划。合成审批仅生成事务文本，变更 configRevision 后原审批被拒绝。三种业务组合的锁定与未锁定候选重建一致，四轮台账演练通过。未向任何实际业务库应用审批 |
| 局部冷启动 | 每轮使用新网络、新空库和临时签发密钥。数据库角色准备后分别再延迟 2、5、10 秒开放数据库网络，等待容器记录总耗时 4、8、12 秒，包含数据库准备和重试时间。三轮迁移、边车就绪和 JWKS 公钥读取均通过。数据库、Supabase Auth service 与 API 边车重启次数均为 0 |

局部测试由本地 Docker 运行，未经过 kubelet、Service、EndpointSlice、NetworkPolicy、持久卷或真实入口。三轮局部结果不计入第 7 节的集群轮次。后续仍需按实际批准的镜像摘要和配置复验。

**完成定义。** 只有三轮冷启动、受控故障恢复及完整业务验收均通过，才能宣告完成治理。一次滚动更新后全部 Pod 就绪只说明该时刻可用。
