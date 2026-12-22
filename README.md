# GenericMcp — Supabase 通用 MCP

`GenericMcp.Host` 通过无状态 HTTP 提供 `/mcp`。首发只注册表结构发现和按表生成的读取工具。两种可选身份源为 Supabase Auth 和 Keycloak OIDC。Host 默认通过裸 JWKS 验证签名。Supabase Auth 的旧式 HS256 用户令牌可显式选用 Auth 服务端验证。两条路径都将原始用户令牌透传给 Supabase，按数据库授权与 RLS 读取数据。

## 首发工具

| 工具 | 用途 |
| --- | --- |
| `list_tables`、`describe_table`、`list_views` | 读取已登记的 Schema 元数据 |
| `list_orders`、`get_orders`、`count_orders` | 可见行的分页列表、主键查询和计数 |
| `export_orders_csv` | 以同一用户身份读取订单，并将结果转换为 CSV。上限 1,000 行，输出会中和常见的电子表格公式前缀 |

`Features:Crud:Read` 控制按表读工具，`Features:ExportCsv` 进一步控制按表导出。工具目录和按表调用实时检查白名单和基础表的 RLS 状态。撤下表后，旧客户端即使缓存了工具目录也会被拒绝。发现、目录和按表读取均受限流，每个用户默认每分钟 60 次，每个 Host 默认最多 8 个受限调用并发。

默认 `Features:Extended=false`，单独切换旧开关无法增加首发权限。独立扩展实例可按需开放受限的单表 SELECT、通用 CSV、需 MRTR 确认的写入、私有 Storage、用户目录和指定只读 Edge Functions。原始 SQL 不会提交到数据库。详见[第一阶段配置、验收与回退](docs/第一阶段-配置与验收.md)。

## 第一阶段验收

**2026-12-22 已通过 WorkBuddy 桌面端验收。** WorkBuddy 5.13.2 在 k3s 扩展实例上分别以两名真实 Supabase 用户执行 `list_tables`、`list_orders`、`export_orders_csv`。服务端审计确认两名用户各成功调用 3 次。每人仅看到自己的 1 笔测试订单，导出的 CSV 与订单列表一致。详见[验收记录与复测方法](docs/第一阶段-配置与验收.md#桌面端验收)。

Host 和测试项目的 `ModelContextProtocol.AspNetCore`、Tools 的 `ModelContextProtocol.Core` 已升级到 **2.5.0**。Release 测试通过 213 项。隔离 Docker 环境中，Supabase Auth ES256 与 Keycloak RS256 各用两名真实测试用户验证 JWT 透传、RLS、查询和导出。MCP Inspector CLI 跑通了两套“发现表 → 查询订单 → 导出 CSV”流程。写入确认由协议测试客户端完成。

## example k3s 部署与验收

2026-12-22 在 `supabase` 命名空间核验了两个独立实例。客户端需将 `mcp.example.invalid` 解析到 `192.0.2.10` 并信任内网 CA。两个实例均使用 Harbor 固定镜像摘要，通过 `AuthServer` 验证用户令牌。Supabase 继续签发 HS256 令牌。

| MCP 入口 | Pod 就绪 | 订单数据库 | 工具与部署说明 |
| --- | --- | --- | --- |
| [原只读入口](https://mcp.example.invalid:30443/mcp) | 1/1 | `postgres` | [7 个只读工具](deploy/k3s/README.md) |
| [独立扩展入口](https://mcp.example.invalid:30443/extended/mcp) | 2/2 | `mcp_extended` | [15 个工具，含确认写入](deploy/k3s-extended/README.md) |

两个 HTTPS 路由均已接纳，匿名请求均返回 `401`。原 Deployment、Pod 和镜像保持不变，原库订单白名单仍为 `allow_write=false`。扩展实例使用单独的订单表和 Pod 内的 PostgREST，共用原 Supabase 的 Auth、Storage 和 Functions。用户目录关闭。

两名真实 Supabase 用户验证了订单行隔离、单表 SELECT、两种 CSV 导出、私有桶对象隔离与 `hello` 函数白名单。新增、修改和删除均验证取消、确认及重放拒绝。通过 `pg_stat_ssl` 核对了扩展库元数据与 PostgREST 连接的 TLS 状态。详见[验收记录](docs/第一阶段-配置与验收.md)。

## 部署只读数据库

- **新部署**依次执行 `001_exposed_tables.sql`、`002_readonly_role.sql`、`003_rls_policies.sql` 和 `005_read_only_launch.sql`。先创建实际业务表，按实际数据模型调整示例 `orders` 迁移。生产环境跳过本地种子 `000` 和旧自由 SQL 函数 `004`。
- **已有部署**如果安装了 `004`，执行 `005` 撤销 `PUBLIC`、`anon` 和 `authenticated` 的旧 RPC 执行权。迁移检查调用者是否仍通过继承取得执行权。
- 示例 `orders` 的读权限同时匹配用户 ID 和租户。对于带租户的行，JWT 必须带可信的 `tenant_id` 且值相符。无租户的行要求调用者没有租户，并匹配行属主。每张新增业务表都需要配置自己的授权与 RLS。其 Schema 元数据需要对 `mcp_readonly` 可见。 [迁移目录](docs/migrations) · [新增暴露表 SOP](docs/SOP-新增暴露表.md)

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
| `Mcp__PathBase` | 默认留空。设置为 `/extended` 时，仅映射 `/extended/mcp` 和 `/extended/healthz` |
| `Supabase__UsePostgrestSidecar` | 默认关闭。仅在 Pod 内已部署独立 PostgREST 时开启，数据请求使用 `127.0.0.1:3000` |

`/mcp` 的调用者必须持有有效的用户 JWT，且数据库角色为 `authenticated`。Keycloak 模式须在目标 Supabase 环境验证同一枚令牌能够被 PostgREST 接受，且示例策略使用的 `sub` 能映射到 UUID 用户 ID。独立的 `/healthz` 端点报告进程状态和当前启用功能。

### 自托管 Supabase 的 HS256 用户令牌

为旧式 HS256 实例设置 `Auth__Mode=Supabase` 和 `Auth__Supabase__TokenValidation=AuthServer`。签发方按实际用户令牌的 `iss` 配置；自托管实例的签发方可能就是项目根地址。此模式不要求 `JwksUrl`。Host 将项目公开 API key 和用户 access token 发给配置项目的 `GET /auth/v1/user`，确认返回的用户 ID 与签发令牌的 `sub` 一致。

每次 MCP HTTP 请求会验证一次。Auth 拒绝令牌时 Host 返回 `401`，验证端点超时或不可用时返回 `503`。此模式需要 Host 能通过受信任的 HTTPS 连接到 Supabase Auth。MCP 进程无需配置 `JWT_SECRET` 或 `service_role`。

```bash
dotnet restore GenericMcp.slnx
dotnet test GenericMcp.slnx
dotnet run --project src/GenericMcp.Host --no-launch-profile --urls http://localhost:5180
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
