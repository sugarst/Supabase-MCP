# GenericMcp — Supabase 通用 MCP

`GenericMcp.Host` 通过无状态 HTTP 提供 `/mcp`。首发只注册表结构发现和按表生成的读取工具。两种可选身份源为 Supabase Auth 和 Keycloak OIDC。Host 默认通过裸 JWKS 验证签名。Supabase Auth 的旧式 HS256 用户令牌可显式选用 Auth 服务端验证。两条路径都将原始用户令牌透传给 Supabase，按数据库授权与 RLS 读取数据。

## 首发工具

| 工具 | 用途 |
| --- | --- |
| `list_tables`、`describe_table`、`list_views` | 读取已登记的 Schema 元数据 |
| `list_orders`、`get_orders`、`count_orders` | 可见行的分页列表、主键查询和计数 |
| `export_orders_csv` | 以同一用户身份读取订单，并将结果转换为 CSV。上限 1,000 行，输出会中和常见的电子表格公式前缀 |

`Features:Crud:Read` 控制按表读工具，`Features:ExportCsv` 进一步控制按表导出。工具目录和按表调用实时检查白名单和基础表的 RLS 状态。撤下表后，旧客户端即使缓存了工具目录也会被拒绝。发现、目录和按表读取均受限流，每个用户默认每分钟 60 次，每个 Host 默认最多 8 个受限调用并发。

## 统一入口与工具权限

**2026-12-23，example k3s 已收敛为一个通用 MCP 服务。** 使用 [统一入口 /mcp](https://mcp.example.invalid:30443/mcp) 和 [健康检查 /healthz](https://mcp.example.invalid:30443/healthz)。内网客户端需将 `mcp.example.invalid` 解析到 `192.0.2.10` 并信任内网 CA。原 Supabase HS256 和 `AuthServer` 配置不变。旧扩展入口已下线，返回 404。

同一 Deployment 运行 MCP Host 和只监听回环地址的 PostgREST，Pod 为 2/2。两条 PostgreSQL 连接均验证 TLS，订单和角色统一在原 `postgres` 数据库。项目公共 REST 不能直接增删改这些订单。见 [k3s 部署、授权与回退](deploy/k3s/README.md)。

默认配置 `Features:Extended=false` 只提供上面的首发工具。集群开启扩展功能后，每次列目录和调用都会按已验证的 `iss`、`sub` 检查数据库授权。未分配额外角色的用户保留只读权限。角色可叠加，`read_only=true` 只保留基础工具。

| 角色 | 额外工具 | 当前单独授权后的总数 |
| --- | --- | ---: |
| 默认只读 | 无 | 7 |
| `writer` | `insert_orders`、`update_orders`，逐次确认 | 9 |
| `analyst` | 受限单表 `run_sql`、`export_table_csv` | 9 |
| `integrations` | 私有桶和文件列表、白名单只读函数 | 10 |
| `admin` | 以上全部和 `delete_orders`，仍受 RLS 与写入确认约束 | 15 |

当前未启用用户目录。若另行启用，还需管理员角色和主体白名单。表授权、功能开关与工具角色同时生效，工具数量会随生成的表和配置变化。

## 第一阶段验收

- MCP SDK 2.5.0，Release 全量测试 **219 项通过**。隔离环境验证 Supabase ES256、Keycloak RS256、跨副本确认与角色边界。
- WorkBuddy 5.13.2 在同一入口识别出只读用户的 7 个工具与读写用户的 9 个工具。原生旧协议写入被拒绝。由 WorkBuddy 发起、独立 MRTR 测试客户端确认的一笔合成订单成功写入。两端复查及导出分别为 1 行和 2 行。
- 测试用户、授权、订单及确认记录已清理。实际使用写工具仍需支持 MRTR 的客户端。详见[权限与验收记录](docs/第一阶段-配置与验收.md)。

## 第二阶段 P1 隔离验收

Gateway API Standard 已收敛为 **v1.6.3**。本轮在临时 k3s 验证 Secret 加密与换票密钥轮换、边界 mTLS、NetworkPolicy、OTLP 和审计归档。只读网关仍是默认配置。显式启用 `-Mrtr` 后，带会话的网关新增、修改、删除、拒绝与重放测试通过。无会话写入仍受 Agent Router 1.3.0 限制。

- 通用 223 项、订单 28 项、断网边界 3 组全部通过。两名合成用户使用真实登录凭据完成 SDK 验收。按本轮范围跳过 WorkBuddy。
- 468 次短时计时调用全部通过。网关列表 P95 最大增量 229 ms，订单核对 P95 最高 465 ms。停用适配器后切换预置只读客户端路径耗时 4.743 秒。
- example、原 `/mcp` 与 HS256 配置保持不变。详见 [P1 证据、限制与复现步骤](docs/第二阶段-P1工程治理与隔离验收.md)、[审计迁移 011](docs/migrations/011_audit_lifecycle.sql) 和 [隔离集群脚本](tests/p0/Run-Lab.ps1)。

## 第二阶段 P0 隔离验收（历史基线）

2026-12-23 已在独立 k3s v1.36.7+k3s1 节点验证 Traefik 3.7.19、Envoy Gateway 1.10.0、Agent Router 1.3.0 与 Envoy 1.40.2。Standard 1.5.1 → 1.6.1 → 1.6.3 的模拟路由升级通过，后两个版本均跑通真实 Keycloak 授权码、PKCE、标准换票和 Supabase HS256 双用户读取。

- [验收证据与复现命令](docs/第二阶段-P0控制面与身份委托验收.md) · [临时集群脚本](tests/p0/Run-Lab.ps1) · [身份委托适配器](src/GenericMcp.Delegation/server.mjs)
- .NET 主项目 222 项、订单项目 28 项、Node 断网边界测试 2 组均通过。非 Development 的 Order 服务需要交换客户端和独立工作负载凭据。原 Standalone 脚本保留用于回归。
- 现有 example k3s、HS256 和原 /mcp 均未变更。测试集群使用独立网络与模拟旁路，网关仍限只读。

## 第二阶段首批隔离原型（历史基线）

2026-12-23 本地验证通过。主解决方案 222 项、订单解决方案 23 项测试均通过。两个临时 Supabase 用户通过 Agent Router 验证了 7 项通用读取工具及 1 项订单核对工具。未授予试点权限时仅能使用 7 项。现有 k3s 服务、HS256 和原始工具名保持不变。

- [架构与分步计划](docs/第二阶段-架构设计与分步实施方案.md) · [复现步骤、验收证据与剩余风险](docs/第二阶段-隔离原型与验收.md)
- [订单服务](samples/OrderMcp) 使用本地打包的 Core 0.3.0 和独立锁文件。主解决方案不包含订单项目，两套测试都要运行。
- [审计迁移 010](docs/migrations/010_audit_events.sql) 在 009 后独立执行，仅用于本次隔离验收。默认仍使用脱敏日志。网关只开放读取，写操作及故障注入在临时 Generic 直连通道测试。

## 数据库基础配置

example 完整部署使用[统一迁移入口](deploy/k3s/README.md#数据库)。以下为通用只读环境的基础步骤。

- **新部署**依次执行 `001_exposed_tables.sql`、`002_readonly_role.sql`、`003_rls_policies.sql` 和 `005_read_only_launch.sql`。先创建实际业务表，按实际数据模型调整示例 `orders` 迁移。生产环境跳过本地种子 `000` 和旧自由 SQL 函数 `004`。
- **已有部署**如果安装了 `004`，执行 `005` 撤销 `PUBLIC`、`anon` 和 `authenticated` 的旧 RPC 执行权。迁移检查调用者是否仍通过继承取得执行权。
- 示例 `orders` 的读权限同时匹配用户 ID 和租户。对于带租户的行，JWT 必须带可信的 `tenant_id` 且值相符。无租户的行要求调用者没有租户，并匹配行属主。每张新增业务表都需要配置自己的授权与 RLS。其 Schema 元数据需要对 `mcp_readonly` 可见。 [迁移目录](docs/migrations) · [新增暴露表 SOP](docs/SOP-新增暴露表.md)

## 构建与依赖管理

五个项目从 [Directory.Build.props](Directory.Build.props) 继承 .NET 10、可空检查、隐式 using 和依赖锁文件配置。Host 通过 Tools 引用 Core，Generator 直接引用 Core。Tests 只引用 Host 与 Generator。调整这些路径时需同时检查受传递引用影响的项目。

- [Directory.Packages.props](Directory.Packages.props) 统一维护直接包版本。各项目仅声明所需包名。Core 保留独立的打包版本，不全局提升传递依赖。
- [NuGet.Config](NuGet.Config) 在主解决方案仅启用 nuget.org。订单原型另用[专属配置](samples/OrderMcp/NuGet.Config)将 GenericMcp.Core 映射到本地候选包源。凭据留在开发机或 CI。
- 日常验证和发布使用 `dotnet restore GenericMcp.slnx --locked-mode`。有意变更依赖时，更新中央版本或项目引用后执行 `dotnet restore GenericMcp.slnx --force-evaluate`，评审并提交受影响的 `packages.lock.json`，再做锁定还原和回归。
- 定开 MCP 可通过发布的 Core 包复用公共能力。见[独立消费与隔离联调](docs/第一阶段-配置与验收.md#独立验证-core-包)。

## 配置与启动

构建目标为 .NET 10。缺失配置和仓库占位值会导致启动失败，实际值通过环境变量或部署的配置系统注入。

| 配置 | 用途 |
| --- | --- |
| `Auth__Mode` | `Supabase` 或 `Keycloak`，每个实例选择一种 |
| `Auth__Supabase__Issuer`、`Auth__Supabase__Audience` | Supabase 用户 JWT 的实际签发方和受众。受众默认是 `authenticated` |
| `Auth__Supabase__TokenValidation` | 默认 `Jwks`，使用 `Auth__Supabase__JwksUrl` 指定裸 JWKS HTTPS 地址。旧式 HS256 用户令牌配置为 `AuthServer` |
| `Auth__Keycloak__Authority`、`Auth__Keycloak__JwksUrl`、`Auth__Keycloak__Audience` | Keycloak realm 签发方、证书地址和预期受众 |
| `Supabase__Url`、`Supabase__AnonKey` | Supabase HTTPS 项目地址、publishable key 或 `role=anon` 的旧式 JWT |
| `Database__ReadOnlyConnectionString` | Schema 元数据连接。生产使用 `mcp_readonly` 和 TLS，推荐验证服务器证书 |
| `Mcp__PathBase` | 可选单段路径前缀。统一部署留空，保留 `/mcp` 和 `/healthz` |
| `Supabase__UsePostgrestSidecar` | 默认关闭。仅在 Pod 内已部署独立 PostgREST 时开启，数据请求使用 `127.0.0.1:3000` |

`/mcp` 的调用者必须持有有效的用户 JWT，且数据库角色为 `authenticated`。Keycloak 模式须在目标 Supabase 环境验证同一枚令牌能够被 PostgREST 接受，且示例策略使用的 `sub` 能映射到 UUID 用户 ID。独立的 `/healthz` 端点报告进程状态和当前启用功能。

### 自托管 Supabase 的 HS256 用户令牌

为旧式 HS256 实例设置 `Auth__Mode=Supabase` 和 `Auth__Supabase__TokenValidation=AuthServer`。签发方按实际用户令牌的 `iss` 配置；自托管实例的签发方可能就是项目根地址。此模式不要求 `JwksUrl`。Host 将项目公开 API key 和用户 access token 发给配置项目的 `GET /auth/v1/user`，确认返回的用户 ID 与签发令牌的 `sub` 一致。

每次 MCP HTTP 请求会验证一次。Auth 拒绝令牌时 Host 返回 `401`，验证端点超时或不可用时返回 `503`。此模式需要 Host 能通过受信任的 HTTPS 连接到 Supabase Auth。MCP 进程无需配置 `JWT_SECRET` 或 `service_role`。

```bash
dotnet restore GenericMcp.slnx --locked-mode
dotnet test GenericMcp.slnx -c Release --no-restore
dotnet run --project src/GenericMcp.Host --no-restore --no-launch-profile --urls http://localhost:5180
```

包括 `initialize` 和 `tools/list` 在内的 MCP HTTP 请求都要携带 `Authorization: Bearer <用户 JWT>`。容器镜像使用 .NET 10 多阶段构建，非 root 用户运行，监听 8080。 [Dockerfile](Dockerfile)

## 生成与验证

```bash
dotnet run --project tools/GenericMcp.Generator -- --output src/GenericMcp.Tools/Generated
```

生成器读取 `MCP_SCHEMA_CONNECTION_STRING` 或 `--connection`。全量生成会清除输出目录内带本生成器标识的旧工具和模型文件。`--table a,b` 只更新指定表。重新构建并部署后，新工具才加入目录。 [生成器产物说明](src/GenericMcp.Tools/Generated/README.md)

在独立 PostgreSQL 测试库执行 `000` 至 `005` 后，运行下面的 SQL 回归。它覆盖旧 RPC 撤权、匿名读权限、两个用户的订单隔离和租户 claim 缺失的情况。

```bash
psql -v ON_ERROR_STOP=1 -f tests/GenericMcp.Tests/read_only_migration_regression.sql
```

部署到预发后，分别用真实 JWT 验证两名用户的查询和导出，核对工具列表和实际数据库权限，再开放公网入口。

[总体架构和分期方案](docs/通用MCP与定开MCP系统化落地方案.md)
