# 通用 MCP 与定开 MCP 系统化落地方案

| 项 | 内容 |
| --- | --- |
| 文档版本 | v1.9 |
| 发布日期 | 2026-12-23 |
| 状态 | 第一阶段已收敛到单一入口。WorkBuddy 双角色读取通过，写入经临时 MRTR 适配器验收，原生确认仍受客户端协议限制 |
| 适用范围 | 基于 Supabase 数据面的 MCP 平台化建设（第一阶段聚焦通用 MCP） |
| 技术基线 | .NET 10 + **`.slnx` 解决方案** + ModelContextProtocol .NET SDK + Supabase 官方 NuGet 包 8.19.0 + **双模式鉴权（Supabase Auth / Keycloak OIDC，JSON 配置互斥切换）** + **Envoy AI Gateway v1.x** |
| 配套项目 | `Supabase-MCP`（本仓库，从零起步） |

**修订记录**

| 版本 | 日期 | 变更 |
| --- | --- | --- |
| v1.0 | 2026-12-21 | 初稿：整理讨论记录为完整落地方案 |
| v1.1 | 2026-12-21 | ① 解决方案改用 `.slnx`；② 底座全面复用 Supabase 官方 .NET NuGet 包 8.19.0；③ 第一阶段工具生成外包 |
| v1.2 | 2026-12-21 | ④ 鉴权改为 JSON 配置化，支持 **Supabase Auth / Keycloak OIDC 双模式且互斥**（引入 `Keycloak.Admin.Sdk.Platform` 26.8.1.2 及配套包）；⑤ 网关选型定为 **Envoy AI Gateway v1.x**（`MCPRoute` / `MCPRouteSecurityPolicy` 稳定 API） |
| v1.3 | 2026-12-21 | ⑥ 外挂生成器实测不满足 C#/白名单/RLS 三约束（含 crates.io mcpify `-l csharp` 实测），按表工具改为 **自研生成器 `tools/GenericMcp.Generator`**，数据通道 **`Supabase.Postgrest` 强类型**；当前只生成只读工具 |
| v1.4 | 2026-12-22 | ⑦ 落地 **MRTR 写操作确认流**（协议 2026-07-28、`InputRequiredException` + HMAC 一次令牌）与按表写工具 `insert_/update_/delete_`（`allow_write=true` 生成、`Features:Crud:Write` 开启且每次确认）；详见 `docs/MRTR-写操作确认流程.md` |
| v1.5 | 2026-12-22 | ⑧ 收口 Supabase 官方包使用：`auth_list_users` 的 Supabase 模式改用 `Supabase.Gotrue.AdminClient.ListUsersAsync`；移除未使用的 `Supabase.Extensions.DependencyInjection`，改由 ASP.NET Core `IHttpClientFactory` 命名客户端（`mcp-supabase` / `mcp-admin`）注入 SDK `HttpClient` 选项实现连接池化（按用户 JWT 每请求构造客户端，不适用 `AddSupabase` 的 scoped 固定 Key 注册） |
| v1.6 | 2026-12-22 | ⑨ Keycloak 管理侧收口：`auth_list_users` 的 Keycloak 模式改用 `Keycloak.Admin.Sdk`（`ClientCredentialsTokenProvider` + `KeycloakAdminClient.Users.GetUsersAsync`），删除未使用的 `IKeycloakAdminGateway`；新增 `Dockerfile` + `.dockerignore`（sdk:10.0 → aspnet:10.0 多阶段、非 root `app` 用户、端口 8080） |
| v1.7 | 2026-12-22 | 双鉴权与 RLS、结构化查询、私有 Storage、只读函数和用户目录通过隔离验收。写工具使用跨副本确认流水。 |
| v1.8 | 2026-12-22 | MCP SDK 升级至 2.5.0。example k3s 增加独立扩展入口与独立订单库，保留原只读实例和 HS256 签名配置。WorkBuddy 5.13.2 完成 W5 双用户验收，服务端审计核对通过。 |
| v1.9 | 2026-12-23 | 原库统一授权，Host 和数据库同时校验角色。WorkBuddy 分别验证只读和读写用户，临时适配器验证写入确认。扩展实例已下线。 |

> 文中的设计示例用于说明方案。实际开关、授权与环境以[第一阶段配置与验收](第一阶段-配置与验收.md)为准。k3s 仅保留 `/mcp`，由 Supabase Auth 服务端校验 HS256 用户令牌。Host 对目录和调用分别鉴权，原库的限制性 RLS 再核对专用数据库登录身份与工具角色。

---

## 0. 执行摘要（结论先行）

目标形态是 **`1 个通用 MCP + 1 个网关 + N 个定开 MCP`**：

- **通用 MCP** = Supabase **数据面的 MCP 化底座**（Schema 发现 + 按表 CRUD + 只读 SQL + Storage/Auth 只读）。它不带任何业务语义，任何业务场景都能挂载使用。
- **定开 MCP** = **业务动作层**（如 `create_order`、`approve_invoice`、`generate_report`），只写高阶业务动作，CRUD 复用通用 MCP。
- **网关** = **Envoy AI Gateway v1.x**，客户端唯一入口；用 `MCPRoute` 聚合多 MCP、工具过滤、按 backend 前缀路由，用 `MCPRouteSecurityPolicy` 做 CEL 工具级授权，并统一收 OTel。

**第一阶段（4–6 周）只交付通用 MCP + Supabase 官方包集成 + 自研按表读写工具生成 + MRTR 确认流 + 双模式鉴权打通**，产出可被任意业务场景复用的底座；网关（Envoy AI Gateway）与第一个定开 MCP 放到第二阶段。

五项关键工程决策（相对 v1.0）：

1. **解决方案用 `.slnx`** — .NET 10 原生 XML 格式，可读、Git 友好。
2. **Supabase 能力不重造** — Auth/DB/Storage/Realtime/Functions 复用官方 NuGet 包 8.19.0。
3. **按表工具自研生成** — 外挂生成器实测不满足约束后，由 `tools/GenericMcp.Generator` 读白名单 + `information_schema` 生成 `Supabase.Postgrest` 强类型模型与只读工具（4.3）。
4. **鉴权双模式、JSON 配置、互斥** — `Auth:Mode` 单值枚举（`Supabase` | `Keycloak`），启动时强校验，条件 DI 只注册一种实现；上层通用 MCP 只依赖 `IAuthProvider` 抽象。
5. **网关用 Envoy AI Gateway** — v1.0 已 GA，`MCPRoute` / `MCPRouteSecurityPolicy` 为稳定 v1beta1 API，原生覆盖聚合、过滤、工具级授权、可观测性。

一句话定位：**通用 MCP 是"数据面底座"，定开 MCP 是"业务动作层"，Envoy AI Gateway 把二者聚合成单一入口**。

---

## 1. 背景、目标与边界

### 1.1 问题陈述

- 每个业务都从零写一套 MCP，鉴权、CRUD、Schema 发现重复建设，工具命名冲突、权限口径不一。
- 客户端直连 N 个 MCP 时，工具数量与 token 目录膨胀，Agent 的工具选择准确率在 30–50 个工具之后显著下降。
- 缺少统一入口，导致审计、限流、可观测性无法集中治理。
- 不同部署环境的身份源不同：有的用 Supabase Auth，有的用 Keycloak OIDC；鉴权逻辑不能硬编码，必须配置化切换。

### 1.2 目标

1. 建设**一次建设、多处复用**的通用 MCP 底座（数据面）。
2. 定义**通用 MCP ↔ 定开 MCP ↔ 网关**三者之间的稳定契约，避免第二阶段的重复造轮子。
3. 以配置化方式支持 **Supabase Auth / Keycloak OIDC 两种身份源**，互斥切换，RLS 为数据权限兜底。
4. 第一阶段产出可独立部署、可被真实客户端（WorkBuddy / Claude Desktop / Cursor / 自研 Agent）跑通的通用 MCP。
5. **最大化复用现成生态**：Supabase 官方 .NET 包负责数据访问（含强类型 Postgrest 模型），Envoy AI Gateway 负责网关，自研代码集中在 MCP 治理层与轻量代码生成器。

### 1.3 非目标（明确不做）

| 不做 | 原因 |
| --- | --- |
| 通用 MCP 中写业务规则（如"下单前检查库存"） | 业务语义属于定开 MCP，掺入会架空定开层 |
| 单个体量巨大的 MCP 塞入所有工具 | 目录膨胀、选择准确率下降 |
| 客户端直连 N 个 MCP | 无法统一鉴权/审计/限流 |
| 向通用 MCP 发放 `service_role` 密钥 | 绕过 RLS，多租户必然失守 |
| 依赖 `Mcp-Session-Id` 或连接级状态 | 与无状态部署约束冲突 |
| 自研 Supabase 客户端封装 | 官方 8.19.0 包已覆盖 Auth/DB/Storage/Realtime/Functions |
| 第一阶段自研重型生成器 | 仅做轻量的 schema → Postgrest 模型/工具生成；不造 ORM、不造 OpenAPI 解析器 |
| 鉴权模式硬编码 / 双模式同时启用 | 必须 JSON 配置化且互斥，避免配置歧义与权限串味 |
| 自研 MCP 网关 | Envoy AI Gateway 已有稳定 MCPRoute API，无需重复建设 |

### 1.4 设计原则

- **只做数据面，不做业务面**：通用层提供"通用数据能力"，业务规则留给定开层。
- **默认只读**：`Features:Crud:Write` 默认关闭；写工具按表 `allow_write=true` 才生成，开启后每次写操作仍须经 MRTR 用户确认（2026-07-28 协议）。
- **注释即文档**：工具描述来自数据库 `COMMENT ON TABLE/COLUMN`，这是"通用也能好用"的关键。
- **无状态优先**：不依赖会话/连接状态，草稿类数据用显式句柄（如 `draft_id`）回传。
- **契约先行**：第一阶段即锁定命名空间、共享库、鉴权与可观测性约定。
- **配置驱动**：身份源、功能组、白名单均通过 JSON 配置，切换不改代码。
- **复用优先**：官方 NuGet 包 + Envoy AI Gateway 优先于自研，自研代码集中在 MCP 治理层与轻量生成器。

---

## 2. 总体架构

### 2.1 架构图

```mermaid
graph TB
    subgraph Client["MCP 客户端"]
        A1["Claude Desktop / Cursor / 自研 Agent"]
    end

    subgraph Gateway["Envoy AI Gateway v1.x（单一入口 · 第二阶段）"]
        G1["MCPRoute：聚合 + 前缀路由 + 工具过滤"]
        G2["MCPRouteSecurityPolicy：OAuth + CEL 工具级授权"]
        G3["OTel tracing + Prometheus metrics"]
    end

    subgraph MCPLayer["MCP 治理层（第一阶段交付）"]
        M1["通用 MCP<br/>聚合 + 鉴权 + 工具筛选<br/>按表工具由自研生成器产出"]
        M2["定开 MCP-A<br/>订单 / CRM"]
        M3["定开 MCP-B<br/>报表 / BI / 审批"]
    end

    subgraph Auth["鉴权（JSON 配置 · 二选一互斥）"]
        AU1["Supabase Auth 模式<br/>Supabase.Gotrue + JWKS"]
        AU2["Keycloak OIDC 模式<br/>Protocols/JwtBearer + KC JWKS"]
        AU3["IAuthProvider 统一抽象"]
    end

    subgraph SDK["Supabase 官方 .NET SDK 8.19.0"]
        S1["Supabase.Postgrest"]
        S2["Supabase.Gotrue"]
        S3["Supabase.Storage"]
        S4["Supabase.Realtime"]
        S5["Supabase.Functions"]
        S6["Supabase.Core<br/>（共享 HTTP / Retry / OTel）"]
    end

    subgraph Data["数据与基础设施"]
        D1["Supabase<br/>PostgREST · Auth · Storage · Realtime · Edge Functions"]
        D2["业务服务 / 业务数据库"]
        D3["Keycloak（OIDC 身份源）"]
    end

    subgraph Gen["按表工具生成（第一阶段）"]
        T1["tools/GenericMcp.Generator<br/>白名单 + information_schema"]
    end

    A1 -->|"单一 URL /mcp"| Gateway
    G1 --> M1
    G1 --> M2
    G1 --> M3
    T1 -->|"生成工具注册"| M1
    M1 --> AU3
    AU3 --> AU1
    AU3 --> AU2
    AU2 --> D3
    M1 --> SDK
    M2 --> SDK
    M3 --> SDK
    SDK --> D1
    M2 --> D2
    M3 --> D2
```

### 2.2 三层职责

| 层 | 职责 | 阶段 |
| --- | --- | --- |
| Envoy AI Gateway | 单一入口、`MCPRoute` 聚合与前缀路由、工具过滤、`MCPRouteSecurityPolicy` 工具级 CEL 授权、OTel/Prometheus 可观测性 | 第二阶段 |
| 通用 MCP | **聚合**（自研生成器按表工具 + 官方包能力）、**鉴权**（双模式 `IAuthProvider` + JWT 透传）、**工具筛选**（功能组/白名单）；Schema 发现、只读 SQL、Storage/Auth/Functions 只读工具；不含业务语义 | **第一阶段** |
| 定开 MCP | 某业务域高阶动作；复用通用 MCP 的 CRUD 与 Core 库 | 第二阶段起 |

### 2.3 为什么必须有网关

- 单个 Agent 连 5 个 MCP ≈ 150+ 工具、约 5.5 万 token 的目录开销。
- 工具选择准确率在 30–50 个之后明显下降。
- Envoy AI Gateway 用 `MCPRoute` 做多后端聚合与工具过滤（`includeRegex` / `excludeRegex`），用 `MCPRouteSecurityPolicy` 做 CEL 工具级授权——**`tools/list` 与 `tools/call` 应用同一套规则，调用方只能看到自己有权调用的工具**；工具名自动加 backend 前缀（如 `generic__list_users`），与我们的命名空间契约天然对齐。
- 可观测性复用 Envoy 已有的 OTel tracing + Prometheus metrics，与 LLM 流量同一套栈。

> 第一阶段可以先直连通用 MCP 验证能力；网关在第二阶段引入，客户端始终只感知一个 URL。

---

## 3. 通用 MCP 能力设计（第一阶段核心）

### 3.1 能力分组（功能组开关控制启停）

| 组 | 工具示例 | 说明 | 底层包 | 默认 |
| --- | --- | --- | --- | --- |
| Schema 发现 | `list_tables`、`describe_table`、`list_views` | 读 `information_schema` + `pg_description`，让 Agent 先"看懂库" | Npgsql 只读 / RPC | 开 |
| 按表读工具 | `list_{table}`、`get_{table}`、`count_{table}`、`export_{table}_csv` | **自研生成器 `tools/GenericMcp.Generator` 产出**；只遍历 `mcp_exposed_tables` 白名单，不暴露白名单表自身 | `Supabase.Postgrest` 强类型 `BaseModel` | 开 |
| 按表写工具 | `insert_{table}`、`update_{table}`、`delete_{table}`（需 `allow_write=true`，仅单列主键表生成 update/delete） | 自研生成器产出 + **`WriteToolExecutor` 走 MRTR 每次用户确认**；令牌绑定用户/工具/参数/租户并一次性消费 | `Supabase.Postgrest` 强类型 + 确认令牌（HMAC-SHA256） | **关**（`Features:Crud:Write` + 逐次确认） |
| 只读查询 | `run_sql`（SELECT-only + `statement_timeout`）、`search_{table}`、`count_{table}`、`export_{table}_csv` | 给 Agent 一个"逃生口"，限流 + 审计 | `Supabase.Postgrest` / Npgsql 只读 | 开（限流） |
| Supabase 专属 | `list_buckets`、`list_files`、`auth_list_users`、`invoke_function` | 走官方包 API，不直连 PG；`auth_list_users` 在 Keycloak 模式下改走 Admin SDK | `Supabase.Storage` / `Supabase.Gotrue` / `Supabase.Functions` / `Keycloak.Admin.Sdk` | 只读开 |
| Realtime（可选） | `subscribe_table`、`list_channels` | websocket 订阅变更/广播/在线状态 | `Supabase.Realtime` | 关 |
| 运维（可选） | `list_migrations`、`get_logs`、`get_advisors` | 仅内网/运维态，禁止面向终端用户 | Npgsql 只读 | 关 |

### 3.2 关键设计约束

1. **只做数据面，不做业务面**：通用层不写"下单前检查库存"这类逻辑。
2. **默认只读**：`Features:Crud:Write` 默认关闭；开启后所有写操作（`insert`/`update`/`delete`）仍须经 MRTR 用户逐次确认。
3. **工具描述来自 DB 注释**：`COMMENT ON TABLE/COLUMN` 即工具 docstring。
4. **表数量阈值策略**：
   - 表 ≤ 20 张：自研生成器产出按表工具（当前每表最多 4 个只读工具），Agent 体验最好。
   - 表 > 20 张：切换为 3 个通用工具 `query_database` / `get_record` / `search_records`，把表名、字段当参数，避免上下文爆炸（mcp-maker 的 `--consolidate-threshold` 即此思路）。
5. **数据访问只走官方包**：用户态一律 `Supabase.Postgrest`，不自行拼 HTTP；运维态才用 Npgsql 只读角色。
6. **鉴权只走 `IAuthProvider`**：工具代码不感知当前是 Supabase 还是 Keycloak。

### 3.3 工具调用链路（双模式鉴权与数据权限）

```mermaid
sequenceDiagram
    participant C as 客户端
    participant M as 通用 MCP
    participant A as IAuthProvider
    participant I as 身份源（Supabase / Keycloak）
    participant P as Supabase.Postgrest
    participant R as PostgreSQL RLS

    C->>M: tools/call + Authorization: Bearer <jwt>
    M->>A: ValidateAsync(jwt)
    A->>I: JWKS 验签（按 Auth:Mode 选择）
    I-->>A: 验签通过 + claims（user_id / tenant_id / role）
    A-->>M: AuthenticatedPrincipal
    M->>P: 以用户 JWT 构造 RLS-scoped 请求（池化 HttpClient）
    P->>R: 以 auth.uid() 等上下文执行查询
    R-->>P: 仅返回该用户/租户可见数据
    P-->>M: 结果
    M-->>C: 结构化结果 + _meta(trace)
```

---

## 4. 技术架构与实现骨架

### 4.1 技术栈

| 关注点 | 选型 | 说明 |
| --- | --- | --- |
| 运行时 | .NET 10 | 与团队既有技术栈一致 |
| **解决方案** | **`.slnx`（XML 格式）** | .NET 10 原生新格式，可读、Git 友好，替代 `.sln` |
| MCP SDK | ModelContextProtocol .NET SDK | 无状态 HTTP 传输（Stateless） |
| **Supabase 客户端底座** | **Supabase 官方 NuGet 包 8.19.0**（见 4.1.1） | 不重复造轮子，Auth/DB/Storage/Realtime/Functions 全覆盖 |
| DI 与 HttpClient 池化 | ASP.NET Core `IHttpClientFactory` 命名客户端（`mcp-supabase` / `mcp-admin`）注入 SDK `HttpClient` 选项 | 按用户 JWT 每请求构造客户端，连接池由工厂统一管理；不引用 `Supabase.Extensions.DependencyInjection`（见 4.1.1） |
| 数据库访问（用户态） | `Supabase.Postgrest` 8.19.0 | typed models + filters + RPC，JWT 透传，RLS 兜底 |
| 数据库访问（内省/运维） | Npgsql（只读角色） | 事务池 6543，关闭 prepared statement |
| **鉴权** | **JSON 配置双模式**：Supabase Auth（`Supabase.Gotrue`）/ Keycloak OIDC（`Keycloak.Admin.Sdk.Protocols` + JwtBearer + JWKS） | 通过 `Auth:Mode` 互斥切换，统一 `IAuthProvider` 抽象 |
| **Keycloak SDK** | `Keycloak.Admin.Sdk.Platform` **26.8.1.2** + 配套包（见 4.1.2） | 宿主开关面 + Admin API + OIDC 协议 |
| 工具生成（第一阶段） | **自研生成器 `tools/GenericMcp.Generator`**：读只读连接 + `mcp_exposed_tables` + `information_schema`，产出 `Supabase.Postgrest` 强类型模型与按表读/写工具（写工具仅 `allow_write=true`）；外挂生成器实测不满足 C#/白名单/RLS 三约束（见 `docs/外挂生成器评估.md`） | 产物落 `src/GenericMcp.Tools/Generated/`，纳入代码评审 |
| **网关** | **Envoy AI Gateway v1.x**（`MCPRoute` / `MCPRouteSecurityPolicy` 稳定 v1beta1） | 聚合、工具过滤、CEL 工具级授权、OTel |
| 可观测性 | OpenTelemetry（`_meta` 传 traceparent/tracestate/baggage） | 网关统一收集 |

#### 4.1.1 Supabase 官方 .NET 包职责映射（均为 8.19.0，兼容 netstandard2.1+，.NET 10 可用）

| NuGet 包 | 在本方案中的职责 | 对应能力组 |
| --- | --- | --- |
| `supabase` | 组合包，一行注入 Auth + Database + Storage + Realtime + Functions | 底座总入口 |
| `Supabase.Core` | 共享 HTTP / retry / telemetry，其余包的间接依赖 | 横切能力 |
| `Supabase.Postgrest` | 用户态 CRUD / 查询 / RPC，typed models + filters | 通用 CRUD / 只读查询 |
| `Supabase.Gotrue` | Auth：email / phone / OAuth / JWT / MFA / PKCE / SSO | 鉴权（Supabase 模式）/ `auth_list_users` |
| `Supabase.Storage` | buckets / uploads / downloads / signed URLs / 图片变换 | Supabase 专属（Storage） |
| `Supabase.Realtime` | websocket：Postgres changes / broadcast / presence | Realtime（可选组） |
| `Supabase.Functions` | invoke Edge Functions，typed + streamed responses | `invoke_function` |
| `Supabase.Extensions.DependencyInjection` | 官方 DI 注册（`AddSupabase`，scoped 固定 Key 客户端） | **未引用**：数据面客户端需按用户 JWT 每请求构造，不适用 scoped 共享客户端；连接池化改用 `IHttpClientFactory` 命名客户端注入 `SupabaseOptions.HttpClient` / `ClientOptions.HttpClient` |

> 依赖策略：Host 项目引用 `supabase` 组合包（不再引用未使用的 `Supabase.Extensions.DependencyInjection`）；Core 项目按需引用细分包，避免把 Realtime 等重量依赖带进轻量定开 MCP。`auth_list_users` 的 Supabase 模式走 `Supabase.Gotrue.AdminClient.ListUsersAsync`，无手写 Admin HTTP。

#### 4.1.2 Keycloak .NET 包职责映射（26.8.1.2）

| NuGet 包 | 职责 | 本方案用途 |
| --- | --- | --- |
| `Keycloak.Admin.Sdk.Platform` | Managed 宿主统一开关面：Admin API 与应用协议共享 `serverinfo` 引导、能力目录与 gate；含 FeatureManagement 与可选遥测 | **用户指定引入**；作为 Keycloak 模式宿主统一入口与能力开关 |
| `Keycloak.Admin.Sdk` | Admin REST API 客户端（realm / 用户 / 客户端 / 角色管理等 520 项操作）、服务账号认证 | Keycloak 模式下 `auth_list_users`：`ClientCredentialsTokenProvider`（client credentials 取令牌/缓存刷新）+ `KeycloakAdminClient.Users.GetUsersAsync` |
| `Keycloak.Admin.Sdk.Protocols` | 应用 OIDC/OAuth、账户、授权、身份代理；支持 Managed 与 Native AOT | **OIDC 验签主通道**（配合 ASP.NET Core JwtBearer + KC JWKS） |
| `Keycloak.Admin.Sdk.Hosting` | ASP.NET Core 登录、资源令牌、注销、MCP 元数据、SAML | 可选：需要登录态/资源令牌时引入 |

> 说明：`Keycloak.Admin.Sdk.Platform` 是宿主开关面而非独立的 OIDC 验签库，实际验签由 `Protocols` 包或标准 JwtBearer + Keycloak JWKS 完成，Admin 类操作由主包 `Keycloak.Admin.Sdk` 完成。安装命令：
> `dotnet add package Keycloak.Admin.Sdk.Platform --version 26.8.1.2`
> 配套包同版本引入，避免能力目录与协议实现代次不一致。

### 4.2 项目结构（`.slnx`）

```
GenericMcp.slnx               # .NET 10 新解决方案格式（XML，替代 .sln），位于仓库根
src/
  GenericMcp.Host/            # ASP.NET Core, MapMcp("/mcp") 无状态
    Program.cs                # 注册命名 HttpClient + 条件注册 IAuthProvider + AddMcpServer
    appsettings.json          # Auth:Mode / Supabase / Keycloak / 功能组 / 白名单
    appsettings.Keycloak.json # Keycloak 模式覆盖配置（可选）
    appsettings.Supabase.json # Supabase 模式覆盖配置（可选）
  GenericMcp.Core/            # 不依赖 MCP 的纯能力层（可给定开 MCP 复用）
    Auth/
      IAuthProvider.cs        # 统一鉴权抽象（双模式）
      AuthMode.cs             # 枚举 Supabase | Keycloak
      AuthenticatedPrincipal.cs
      SupabaseAuthProvider.cs # Supabase.Gotrue + JWKS
      KeycloakAuthProvider.cs # Keycloak Protocols/JwtBearer + JWKS
      AuthOptions.cs          # 配置绑定 + 启动互斥校验
    ISchemaIntrospector.cs    # information_schema + pg_description
    IQueryExecutor.cs         # 封装 Supabase.Postgrest
    ISupabaseClientFactory.cs # 按用户 JWT 构造 RLS-scoped SupabaseClient
  GenericMcp.Tools/           # [McpServerToolType] 工具集，按功能组分 Assembly
    DiscoveryTools.cs
    SqlTools.cs
    SupabaseTools.cs
    PostgrestTableGateway.cs  # 强类型数据通道抽象（Supabase.Postgrest，per-user JWT → RLS，含 insert/update/delete）
    WriteToolExecutor.cs      # MRTR 写操作确认执行器（input_required → 校验确认+令牌 → 执行 + 审计）
    Generated/
      Models/OrdersRow.cs     # 自研生成器产出：BaseModel + [Table]/[Column]/[JsonPropertyName]（属性统一可空）
      OrdersTools.cs          # 自研生成器产出：list_/get_/count_/export_..._csv + insert_/update_/delete_（确认）
tools/
  GenericMcp.Generator/       # 自研代码生成器（.slnx 项目）：schema 白名单 → Postgrest 模型 + 按表工具
gateway/                      # Envoy AI Gateway 配置（第二阶段）
  mcp-route.yaml              # MCPRoute + MCPRouteSecurityPolicy
tests/
  GenericMcp.Tests/
docs/
  migrations/                 # Supabase 迁移 SQL（白名单/RLS/只读角色）
  SOP-新增暴露表.md
```

**`GenericMcp.slnx` 示例**

```xml
<Solution>
  <Folder Name="/src/">
    <Project Path="src/GenericMcp.Host/GenericMcp.Host.csproj" />
    <Project Path="src/GenericMcp.Core/GenericMcp.Core.csproj" />
    <Project Path="src/GenericMcp.Tools/GenericMcp.Tools.csproj" />
  </Folder>
  <Folder Name="/tests/">
    <Project Path="tests/GenericMcp.Tests/GenericMcp.Tests.csproj" />
  </Folder>
</Solution>
```

> 说明：`.slnx` 为 .NET 10 引入的 XML 解决方案格式，更简洁、便于 diff 与脚本处理；本方案所有解决方案引用统一使用该格式，不再出现 `.sln`。

### 4.3 第一阶段：自研按表工具生成器（外挂评估后退回自研）

**决策**：外挂生成器（mcpify / mcp-maker / MCP Toolbox for Databases）实测均无法同时满足三条硬约束——
产物是 C#、只暴露白名单表、数据权限走用户 JWT / RLS（详见 `docs/外挂生成器评估.md`）。
因此第一阶段由 **`tools/GenericMcp.Generator` 自研生成器** 产出按表工具，数据通道选 **`Supabase.Postgrest` 强类型**。

| 项 | 实现 |
| --- | --- |
| 生成器位置 | `tools/GenericMcp.Generator/`（.slnx 项目，`dotnet run --project tools/GenericMcp.Generator -- ...`） |
| 输入 | 只读连接 + `mcp_exposed_tables` 白名单 + `information_schema` / `pg_description`（表注释即工具描述） |
| 输出 | `src/GenericMcp.Tools/Generated/Models/{Table}Row.cs` 与 `{Table}Tools.cs` |
| 每表工具 | 读：`list_{table}` / `get_{table}`（仅单列主键）/ `count_{table}` / `export_{table}_csv`；写（仅 `allow_write=true`）：`insert_{table}` / `update_{table}` / `delete_{table}`（update/delete 仅单列主键表） |
| 数据通道 | `IPostgrestTableGateway`（Tools）→ `SupabaseTableGateway`（Host）→ `client.From<T>()`，用户 JWT 透传，RLS 原生生效 |
| 治理 | 全部经 `ToolGuard`（限流 + 审计）；`Features:Crud:Read` / `Features:ExportCsv` / `Features:Crud:Write` 开关；分页/导出 limit 上限校验；写工具经 `WriteToolExecutor`（MRTR 每次确认，令牌绑定 + 一次性消费，审计带 `ConfirmationId`） |

**外挂生成器实测记录（2026-12-21，详见 `docs/外挂生成器评估.md`）**

| 工具 | 实测结论 |
| --- | --- |
| PyPI `mcpify 0.1.4` | 只分析 Python 项目源码，**没有 `-l csharp`** |
| crates.io `mcpify 0.12.x` | Rust CLI，**实测支持 `-l csharp`** 并产出可编译/测过的 C# 工程；但输入是 OpenAPI 规范（非 DB schema），产出 3 个通用工具 `search`/`get`/`call`，不是按表命名工具 |
| `mcp-maker 0.2.7` | 可直连 PG、产出 Python FastMCP 服务；会把 `mcp_exposed_tables` 白名单表一并暴露，单连接直连不透传 JWT（RLS 失效或恒为 0 行） |
| MCP Toolbox for Databases | 配置式工具定义，Go 服务；不产出可落到 `GenericMcp.Tools` 的 C# 代码 |

**接入流程**

1. 用选定工具读 Supabase schema（`information_schema` + OpenAPI），按白名单过滤表/列。
2. 生成 CRUD 工具代码，落到 `src/GenericMcp.Tools/Generated/`。
3. 在 Host 启动时通过 `WithToolsFromAssembly()` 统一注册，功能组开关控制启停。
4. **工具描述取自 DB 注释**（`COMMENT ON TABLE/COLUMN`），生成后抽检。
5. 表 > 20 张时按阈值策略切换为 3 个通用工具，避免上下文爆炸。

**已落地**：`tools/GenericMcp.Generator` 按上述思路实现——`SchemaIntrospector` 内省 `information_schema` + `pg_description`（主键查 `pg_index`，只读角色可见）→ 读 `mcp_exposed_tables` 白名单（含 `allow_write`）→ 生成 `Models/{Table}Row.cs` + `{Table}Tools.cs`（读 4 个 + 写 `insert_`/`update_`/`delete_`）。

**MRTR 写操作确认流**　详见 [MRTR 写操作确认流程](MRTR-写操作确认流程.md)。MCP `2026-07-28` 起支持 MRTR（Multi Round-Trip Requests）。项目使用 MCP C# SDK 2.5.0 的 `InputRequiredException` / `InputRequiredResult`，通过显式状态在多个请求间传递确认信息，无需在进程内挂起调用。

1. 首轮写工具调用（`insert_`/`update_`/`delete_`）先校验 `Features:Crud:Write`、表 `allow_write`，不执行写操作，抛出 `InputRequiredException`：
   `requestState` = HMAC-SHA256 签名令牌（`uid + tool + 参数哈希 + tenant + exp + nonce`），`inputRequests` = elicitation form（展示 `toolName` + 参数 + 确认开关）；
2. 客户端展示确认表单；用户确认（`action=accept` 且 `confirm=true`）后重试同一调用，回传 `requestState` + `inputResponses`；
3. 服务端校验确认结果与令牌（签名、过期、`uid`/`tool`/租户/参数哈希一致、nonce 一次性消费）后，经 `ToolGuard` 执行并写审计（`ConfirmationId`）；取消/篡改/重放/过期均写失败审计并拒绝；
4. 客户端或协议不支持 MRTR（非 2026-07-28）→ 明确拒绝执行，绝不静默放行。

配置：`Confirmation:Secret`（≥ 32 字符，生产用 `Confirmation__Secret` 覆盖，启动 fail-fast）、`Confirmation:TtlSeconds`（30–900，默认 180）。写网关 `IPostgrestTableGateway.InsertAsync/UpdateAsync/DeleteAsync` 以用户 JWT 走 PostgREST（生成列使用 `WhenWritingNull` 省略未提供的字段），RLS 原生生效。

### 4.4 核心代码骨架（示意）

**appsettings.json（鉴权配置化核心）**

```json
{
  "Auth": {
    "Mode": "Supabase"
  },
  "Supabase": {
    "Url": "https://<ref>.supabase.co",
    "AnonKey": "...",
    "JwksUrl": "https://<ref>.supabase.co/auth/v1/.well-known/jwks.json",
    "Issuer": "https://<ref>.supabase.co/auth/v1"
  },
  "Keycloak": {
    "Authority": "https://<kc-host>/realms/<realm>",
    "Audience": "mcp-gateway",
    "JwksUrl": "https://<kc-host>/realms/<realm>/protocol/openid-connect/certs",
    "Admin": {
      "ServerUrl": "https://<kc-host>/",
      "Realm": "<realm>",
      "ClientId": "mcp-admin",
      "ClientSecret": "..."
    },
    "ClaimMapping": {
      "UserId": "sub",
      "TenantId": "tenant_id"
    }
  },
  "Features": {
    "Crud": { "Read": true, "Write": false },
    "RunSql": true,
    "Realtime": false,
    "AdminTools": false
  }
}
```

> `Auth:Mode` 只接受 `Supabase` 或 `Keycloak`，**单值即互斥**；启动时校验对应配置节必须存在，缺失则 fail-fast。

**统一鉴权抽象**

```csharp
public enum AuthMode { Supabase, Keycloak }

public interface IAuthProvider
{
    AuthMode Mode { get; }
    Task<AuthenticatedPrincipal> ValidateAsync(string bearerToken, CancellationToken ct);
}

public sealed record AuthenticatedPrincipal(
    string UserId,
    string? TenantId,
    IReadOnlySet<string> Scopes,
    ClaimsPrincipal Claims);
```

**Program.cs（条件注册，只激活一种模式）**

```csharp
var builder = WebApplication.CreateBuilder(args);

var mode = builder.Configuration.GetValue<AuthMode>("Auth:Mode"); // 启动校验：值合法且对应节存在

// 连接池：命名 HttpClient 由 IHttpClientFactory 管理，按请求注入 SDK 客户端
// （数据面按用户 JWT 构造 RLS-scoped 客户端，因此不使用 scoped 固定 Key 的 AddSupabase 注册）
builder.Services.AddHttpClient("mcp-supabase");
builder.Services.AddHttpClient("mcp-admin");

switch (mode)
{
    case AuthMode.Supabase:
        builder.Services.AddSingleton<IAuthProvider, SupabaseAuthProvider>();
        break;
    case AuthMode.Keycloak:
        builder.Services.AddSingleton<IAuthProvider, KeycloakAuthProvider>();
        builder.Services.AddKeycloakAdminSdk(); // Platform + Admin + Protocols 配套注册
        break;
    default:
        throw new InvalidOperationException("Auth:Mode 必须为 Supabase 或 Keycloak");
}

builder.Services
    .AddMcpServer()
    .WithHttpTransport(o => o.Stateless = true)   // 无状态，以实际 SDK API 为准
    .WithToolsFromAssembly();

builder.Services.AddSingleton<ISchemaIntrospector, SchemaIntrospector>();
builder.Services.AddSingleton<IQueryExecutor, PostgrestQueryExecutor>();   // Supabase.Postgrest
builder.Services.AddScoped<ISupabaseClientFactory, SupabaseClientFactory>();

var app = builder.Build();
app.MapMcp("/mcp");
app.Run();
```

**DiscoveryTools.cs（示意）**

```csharp
[McpServerToolType]
public sealed class DiscoveryTools(ISchemaIntrospector introspector)
{
    [McpServerTool, Description("列出当前允许暴露的数据库表及其中文注释")]
    public async Task<string> ListTables()
        => JsonSerializer.Serialize(await introspector.ListTablesAsync());

    [McpServerTool, Description("查看指定表的字段、类型、注释与主键")]
    public async Task<string> DescribeTable(string tableName)
        => JsonSerializer.Serialize(await introspector.DescribeTableAsync(tableName));
}
```

**OrdersTools.cs（自研生成器实际产出，节选）**

```csharp
[McpServerToolType]
public sealed class OrdersTools(
    IPostgrestTableGateway tables,
    ICurrentPrincipalAccessor principalAccessor,
    ToolGuard guard,
    IOptions<FeatureOptions> features)
{
    [McpServerTool(Name = "list_orders"), Description("订单表：按条件列出订单（RLS 自动生效）")]
    public async Task<string> ListOrders(int limit = 20, int offset = 0, /* 每列可空过滤参数 */ ..., CancellationToken ct = default)
        => await guard.RunAsync("list_orders", await principalAccessor.TryGetAsync(ct),
            $"limit={limit};offset={offset}", rateLimited: false,
            async token =>
            {
                EnsureReadEnabled();
                ValidatePaging(limit, offset);
                var jwt = (await principalAccessor.GetRequiredAsync(token)).AccessToken;
                var rows = await tables.GetAsync<OrdersRow>(t => t.Limit(limit, "").Offset(offset, ""), jwt, token);
                return JsonSerializer.Serialize(rows);
            }, ct);

    // get_orders（仅单列主键）/ count_orders / export_orders_csv
    // insert / update / delete 不生成（默认只读）
}
```

> 具体 API 签名以锁定的 SDK / NuGet 版本为准；上述骨架用于锁定分层与职责边界。

---

## 5. 鉴权体系：双模式配置化（第一阶段核心）

### 5.1 模式选择与互斥约束

| 项 | 约定 |
| --- | --- |
| 配置项 | `Auth:Mode`，枚举值 `Supabase` / `Keycloak` |
| 互斥性 | **单值枚举天然互斥**；同一部署只激活一种身份源，不会两种并存 |
| 启动校验 | ① `Mode` 必须是合法枚举值；② 对应配置节（`Supabase` 或 `Keycloak`）必须存在且关键项非空；③ 不满足则 fail-fast，不降级 |
| DI 注册 | `switch(mode)` 只注册一个 `IAuthProvider` 实现；另一种模式的程序集不加载其配置 |
| 上层感知 | 工具代码只依赖 `IAuthProvider`，不感知当前身份源 |
| 环境切换 | 通过 `appsettings.{Environment}.json` 或环境变量 `Auth__Mode` 覆盖，不改代码、不重新编译 |

### 5.2 模式 A：Supabase Auth

- 项目切 **ES256/RS256 非对称签名**（旧 HS256 不能用）。
- `SupabaseAuthProvider` 用 `Supabase.Gotrue` + JWKS 验证 `Authorization: Bearer <user_jwt>`，解析 `user_id` / `tenant_id`。
- 同一 JWT 透传 PostgREST，**RLS 原生生效**，通用层无需写任何 per-tool 授权代码。
- 管理类工具 `auth_list_users` 走 Gotrue Admin API，纳入"管理员功能组"。

### 5.3 模式 B：Keycloak OIDC

- `KeycloakAuthProvider` 用 `Keycloak.Admin.Sdk.Protocols` / ASP.NET Core JwtBearer + Keycloak JWKS 验证 Bearer token；`Authority` = `{BaseUrl}/realms/{RealmCode}`（注意 `/realms/` 段不可缺）。
- `ClaimMapping` 把 Keycloak claims 映射为统一 `AuthenticatedPrincipal`（`sub` → `UserId`，custom claim → `TenantId`）。
- 管理类工具 `auth_list_users` 改走 `Keycloak.Admin.Sdk` 的 Admin REST API（`Keycloak.Admin.Sdk.Platform` 提供宿主开关面与能力目录）。
- **RLS 生效前置条件（关键）**：Supabase 侧须把 Keycloak 配置为受信任的外部 JWT 签发方（导入 KC JWKS），并由 Keycloak protocol mapper 注入 Supabase 期望的 claims（`role=authenticated`、`sub` 作为 `auth.uid()`、`tenant_id` 供 RLS 判断）。如此 PostgREST 才能验证 KC JWT 并让 RLS 生效。
- **严禁**用 `service_role` 代替上述配置绕过 RLS——一旦绕过，多租户隔离必然失守。

### 5.4 连接分层（两种模式通用）

| 场景 | 通道 | 要点 |
| --- | --- | --- |
| 面向用户 | `Supabase.Postgrest`，`IHttpClientFactory` 命名客户端 `mcp-supabase` 经 `SupabaseOptions.HttpClient` 注入（事务池 6543） | JWT 透传，RLS 兜底；两种模式都走此通道 |
| 面向运维/后台 | Npgsql 直连（5432）+ 只读角色 `mcp_readonly` | `sslmode=require`，关闭 prepared statement |
| 禁止 | 向通用 MCP 发放 `service_role` | 管理类工具单独走"管理员功能组" |

### 5.5 多租户与最小权限

- 每张业务表带 `user_id` / `tenant_id`，RLS 策略写死 `auth.uid() = user_id`（或 `tenant_id` 匹配）。
- OAuth Client 通过 `client_id` 区分，用 custom claims 打标（`ai_agent=true`、`read_only=true`），RLS 内按 claim 收窄。
- 网关层再叠加"工具白名单 by principal"（Envoy AI Gateway `MCPRouteSecurityPolicy` 的 CEL 规则），形成双保险。

---

## 6. 定开 MCP 与通用 MCP 的契约（第一阶段即锁定）

| 契约项 | 约定 | 目的 |
| --- | --- | --- |
| 命名空间 | 工具名统一 `generic__xxx` / `order__xxx` / `report__xxx`；Envoy 按 backend 名自动加前缀 | 网关按前缀路由，解决同名冲突 |
| 不重复造 CRUD | 定开 MCP 需要查订单时调 `generic__list_orders`（走 RLS），只写高阶业务动作 | 避免重复建设 |
| 共享 Core 库 | `GenericMcp.Core`（封装 Supabase 官方包 + `IAuthProvider` 抽象）打成 NuGet 包给定开 MCP 引用 | 避免每个定开服务重写鉴权 |
| 共享鉴权 | 所有 MCP 验同一配置化身份源，透传 `client_id` / `user_id`；定开 MCP 引用同一 `IAuthProvider` | RLS 一处生效，模式切换对定开透明 |
| 共享可观测性 | `_meta` 传 `traceparent` / `tracestate` / `baggage`，Envoy 统一收 OTel | 全链路追踪 |
| 解决方案格式 | 所有 MCP 项目统一 `.slnx` | 工程一致性 |

---

## 7. 网关与路由设计：Envoy AI Gateway（第二阶段）

### 7.1 选型依据

Envoy AI Gateway v1.0（2026-06 GA）的核心控制面 API 已稳定（`v1beta1`，1.x 内不破坏性变更），`MCPRoute` 与 `MCPRouteSecurityPolicy` 原生提供本方案所需的全部网关能力，无需自研：

| 能力 | Envoy 机制 | 对应本方案需求 |
| --- | --- | --- |
| 多 MCP 聚合为单一入口 | `MCPRoute` + `backendRefs` | 客户端只配一个 URL |
| 工具过滤 | `toolSelector.includeRegex` / `excludeRegex` | 功能组/白名单，收窄暴露面 |
| 工具级授权 | `MCPRouteSecurityPolicy` + CEL 表达式 | 按 claims/scope 限制可调用工具 |
| 命名空间路由 | 工具名自动加 backend 前缀（`generic__xxx`） | 与契约对齐，解决同名冲突 |
| 鉴权 | OAuth 2.0 + JWT claims + CEL | 与双模式身份源配合 |
| 可观测性 | OTel tracing + Prometheus metrics | 与 LLM 流量同一栈 |
| 传输 | Streamable HTTP（2025-06 MCP 规范） | 与无状态部署匹配 |

> 关键收益：Envoy 对 `tools/list` 与 `tools/call` 应用**同一套过滤/授权规则**，调用方只能发现并调用其有权使用的工具——比单纯"先搜后调"更彻底地解决了工具目录膨胀与越权发现的问题。

### 7.2 配置示例（示意，字段以实际 CRD 为准）

```yaml
apiVersion: aigateway.envoyproxy.io/v1beta1
kind: MCPRoute
metadata:
  name: generic-mcp-route
  namespace: default
spec:
  parentRefs:
    - name: aigw-run
      kind: Gateway
      group: gateway.networking.k8s.io
  path: "/mcp"
  backendRefs:
    - name: generic-mcp
      kind: Backend
      group: gateway.envoyproxy.io
      toolSelector:
        includeRegex:
          - "generic__.*"
    - name: order-mcp
      kind: Backend
      group: gateway.envoyproxy.io
      toolSelector:
        includeRegex:
          - "order__.*"
---
apiVersion: aigateway.envoyproxy.io/v1beta1
kind: MCPRouteSecurityPolicy
metadata:
  name: mcp-tool-authz
  namespace: default
spec:
  # 基于 JWT claims / scope 的 CEL 工具级授权，示例：只读客户端不得调用写工具
  # rules:
  #   - when: 'request.auth.claims["read_only"] == "true"'
  #     denyTools: [".*__(insert|update|delete).*"]
```

### 7.3 落地要点

- 第二阶段引入，第一阶段客户端直连通用 MCP 验证能力。
- 网关不承担业务语义，只做路由/过滤/鉴权/观测，业务动作仍由定开 MCP 提供。
- 网关层工具白名单 by principal 与 Supabase RLS 是**两层独立防线**，不可互相替代。

---

## 8. 分期落地路线图

### 第一阶段：通用 MCP 底座（4–6 周）

| 目标 | 范围 | 交付物 | 验收标准 |
| --- | --- | --- | --- |
| 通用 MCP 可独立部署并被真实客户端跑通 | Supabase 就绪 + 官方包集成 + 自研生成器 + 双模式鉴权 | 见下方 WBS | 客户端完成"问库 → 出数 → 导出 CSV"闭环；两种鉴权模式各自跑通 |

**第一阶段 WBS（按周拆解）**

| 周次 | 任务 | 产出 |
| --- | --- | --- |
| W1 | Supabase 项目就绪：切 ES256/RS256、建只读角色 `mcp_readonly`、建暴露白名单表、配 RLS 策略、建示例 Storage bucket；锁定 Supabase 8.19.0、Keycloak 26.8.1.2 与 MCP SDK 版本 | 迁移 SQL + Supabase 配置 |
| W1–W2 | 搭建 `GenericMcp.slnx` 骨架，注册 `IHttpClientFactory` 命名客户端，`MapMcp("/mcp")` 无状态传输跑通 `tools/list` | 可启动的 Host |
| W2 | 实现 `IAuthProvider` 抽象 + `Auth:Mode` 配置绑定与启动互斥校验；实现 `SupabaseAuthProvider` | 鉴权抽象 + Supabase 模式 |
| W2–W3 | 实现 `KeycloakAuthProvider` + Keycloak 配套包注册 + claim 映射；配置 Supabase 信任 KC JWKS（RLS 前置） | Keycloak 模式 + RLS 验证 |
| W3 | 实现治理层：聚合 + 工具筛选；Schema 发现组 + 只读查询组（`Supabase.Postgrest`，`run_sql` SELECT-only + `statement_timeout` + 限流） | DiscoveryTools / SqlTools |
| W3–W4 | **按表工具生成（已修正）**：外挂生成器实测不满足 C#/白名单/RLS（见 `docs/外挂生成器评估.md`），改为自研 `tools/GenericMcp.Generator` 生成 Postgrest 强类型模型 + 只读工具，产物落 `Generated/` | 通用工具 + 生成器 + `orders` 4 个按表工具 |
| W4 | 实现 Supabase 专属只读工具（Storage / Auth / Functions；Keycloak 模式管理类工具走 Admin SDK） | SupabaseTools |
| W4–W5 | JWT 透传 + RLS 生效验证（两种模式分别验证）；功能组开关验证 | 鉴权链路 + 测试 |
| W5 | 接真实客户端 WorkBuddy 跑通“问库 → 出数 → 导出 CSV” | 脱敏演示记录和工具调用审计 |
| W5–W6 | 产出 SOP 与打包：`GenericMcp.Core` NuGet 包 + 生成器 CLI + "如何新增一张表进白名单" SOP | 发布物 + 文档 |

### 第二阶段：Envoy AI Gateway + 第一个定开 MCP

- 部署 Envoy AI Gateway v1.x，配置 `MCPRoute` 聚合 + `toolSelector` 过滤 + `MCPRouteSecurityPolicy` CEL 授权。
- 选 1 个业务域做定开 MCP（如订单/CRM），复用 `GenericMcp.Core` 与 `IAuthProvider`。
- 补 OTel、审计落库（`IAuditSink` 替换为持久化实现）。
- ~~写工具生成与 MRTR 确认流~~（已在第一阶段完成，见 4.3 与 `docs/MRTR-写操作确认流程.md`）。

### 第三阶段：多租户产品化

- OAuth 2.1 + 动态客户端注册 + Consent Screen（Supabase Gotrue / Keycloak 均支持）。
- 按 `client_id` 做工具集分级（免费客户只读、付费客户读写），在 Envoy CEL 规则中落地。
- 通用 MCP 锁版本，定开 MCP 独立发版，Envoy 做灰度路由。

---

## 9. 风险与规避措施

| 风险 | 后果 | 规避措施 |
| --- | --- | --- |
| 把通用 MCP 做成纯 SQL 代理 | 对 Agent 不友好，可用性差 | Schema 发现 + 按表 CRUD 是核心，必须做 |
| 用 `service_role` 偷懒 | 绕过 RLS，多租户失守 | 严守只读角色 + JWT 透传；Keycloak 模式先配好外部 JWT 信任 |
| 一次性生成上千工具 | 上下文爆炸、选择准确率骤降 | 表 > 20 切 3 通用工具模式；Envoy `toolSelector` 再收窄 |
| 忽略无状态约束 | 与部署形态冲突，会话丢失 | 不依赖 Session/连接态，草稿用显式句柄 |
| 通用层掺入业务规则 | 定开 MCP 失去存在意义 | 业务规则一律下沉定开层，契约评审把关 |
| 生成器产物质量/可控性不足 | 白名单、注释、权限控制不到位 | 自研生成器只读遍历白名单表；产物落 `Generated/` 纳入代码评审；有单测覆盖 |
| **双鉴权模式配置冲突** | 权限串味、启动行为不确定 | `Auth:Mode` 单值枚举 + 启动强校验 + 条件 DI 只注册一种实现；禁止双节同时激活 |
| **Keycloak JWT 与 Supabase RLS 不兼容** | Keycloak 模式数据越权 | 前置配好 Supabase 外部 JWT 信任（KC JWKS）+ protocol mapper 注入 claims；W2 即验证 |
| SDK / NuGet / Envoy CRD 与示意不符 | 实现返工 | W1 锁定 SDK / Supabase / Keycloak 版本与 Envoy v1.x CRD，以实际 API 为准 |

---

## 10. 前置条件与依赖

- Supabase 项目可创建，且支持 ES256/RS256 签名配置。
- .NET 10 SDK 就绪（本地已安装，实测可用），`dotnet new sln` 已支持 `.slnx`。
- Supabase 官方 NuGet 包 8.19.0 可用（含组合包与 DI 扩展包）。
- Keycloak 26.8.1.2 配套 .NET 包可用：`Keycloak.Admin.Sdk.Platform` / `Keycloak.Admin.Sdk` / `Keycloak.Admin.Sdk.Protocols`（+ 可选 `Hosting`）。
- Keycloak 服务可达，`Authority` 含 `/realms/` 段；Supabase 可导入外部 JWKS 以信任 KC JWT。
- Envoy AI Gateway v1.x（含 Envoy Gateway）可部署，用于第二阶段。
- 至少一个可用于端到端验证的业务表与示例数据。
- 真实 MCP 客户端可用于联调。本轮使用 WorkBuddy。
- ~~外挂生成工具（mcpify / mcp-maker / MCP Toolbox for Databases）择一可用。~~
  → 实测均不满足约束（见 `docs/外挂生成器评估.md`），改由自研 `tools/GenericMcp.Generator` 生成。

---

## 11. 验收标准（Definition of Done）

- [x] 解决方案文件为 `GenericMcp.slnx`，无遗留 `.sln`。
- [x] `Auth:Mode` 配置化生效：Supabase 与 Keycloak 两种模式分别可跑通，且**互斥**——切换配置即切换实现，不改代码。
- [x] 启动校验生效：非法 `Mode` 或缺失对应配置节时 fail-fast。
- [x] 两种模式下 `tools/list` 均能列出按功能组与白名单过滤后的工具，描述取自 DB 注释。
- [x] `tools/call` 完成"问库 → 出数 → 导出 CSV"闭环，MCP Inspector CLI 已验证两种模式。
- [x] `run_sql` 仅允许 SELECT，带 `statement_timeout`，并有审计与限流。
- [x] 两种模式下，不同用户 JWT 经 RLS 只能看到各自数据，越权访问被拦截。
- [x] 用户态数据访问全部经 Supabase 官方包，无自研 HTTP 拼装。
- [x] 写操作默认关闭；开启时每次写操作都经 MRTR 确认（令牌绑定 + 一次性消费 + 审计 `ConfirmationId`）。
- [x] 无状态部署验证通过，无 Session 依赖。
- [x] 产出 `GenericMcp.Core` NuGet 包、`tools/GenericMcp.Generator` 生成器、新增表 SOP 三件套。
- [x] k3s 统一部署和订单库，保留 HS256。默认只读 7 项，writer 9 项，admin 15 项。普通用户通过共享 REST 直接写订单被拒绝。
- [x] W5 的 [WorkBuddy 双用户桌面验收](第一阶段-配置与验收.md#桌面端验收)通过。两名用户各自完成查表、订单查询与 CSV 导出。另测 writer 新增，原生旧协议被拒绝，临时适配器完成逐笔确认后写入成功。
- [ ] （第二阶段）Envoy AI Gateway `MCPRoute` 聚合与 `MCPRouteSecurityPolicy` 工具级授权生效。

---

## 附录 A：Supabase 迁移 SQL 示例

> 以下为落地骨架，实施时按实际表结构补全。

```sql
-- A1. 暴露白名单表
create table if not exists mcp_exposed_tables (
  schema_name   text not null,
  table_name    text not null,
  exposed       boolean not null default true,
  allow_write   boolean not null default false,
  primary key (schema_name, table_name)
);

-- A2. 只读角色
create role mcp_readonly login;
grant connect on database postgres to mcp_readonly;
grant usage on schema public to mcp_readonly;
grant select on all tables in schema public to mcp_readonly;
alter default privileges in schema public grant select on tables to mcp_readonly;

-- A3. RLS 策略示例（业务表）
alter table orders enable row level security;
create policy orders_owner on orders
  for select using (auth.uid() = user_id);

-- A4. 工具描述来自注释
comment on table orders is '订单表：记录客户下单信息';
comment on column orders.id is '订单主键';
```

> 签名算法切换（HS256 → ES256/RS256）、custom claims（`ai_agent`、`read_only`）、以及模式 B 的外部 JWT 信任（导入 KC JWKS）在 Supabase Auth 控制台/配置中完成，属前置条件。

## 附录 B：第一阶段交付物清单

| 交付物 | 形态 | 说明 |
| --- | --- | --- |
| 解决方案 | `GenericMcp.slnx` | .NET 10 XML 格式，替代 `.sln` |
| 通用 MCP Host | `Dockerfile` + `.dockerignore` | 无状态 HTTP，`/mcp`；多阶段构建（sdk:10.0 → aspnet:10.0）、非 root `app`、端口 8080；环境变量覆盖配置 |
| 鉴权配置 | `appsettings.json` + `Auth:Mode` | Supabase / Keycloak 双模式互斥切换 |
| `GenericMcp.Core` | NuGet 包 | 封装 Supabase 官方包 + `IAuthProvider` 抽象，供定开 MCP 复用 |
| 按表读写工具 | `tools/GenericMcp.Generator` + `src/GenericMcp.Tools/Generated/` | 自研生成器产出 Postgrest 强类型模型、`list_/get_/count_/export_..._csv` 与 `insert_/update_/delete_`（MRTR 确认，`allow_write=true`）；评估记录见 `docs/外挂生成器评估.md`、确认流见 `docs/MRTR-写操作确认流程.md` |
| 迁移 SQL | `docs/migrations/*.sql` | 白名单 / 只读角色 / RLS |
| 新增表 SOP | `docs/SOP-新增暴露表.md` | 如何把一张表纳入暴露范围 |
| 端到端演示 | 录制 / 截图 | "问库→出数→导出 CSV"，两种鉴权模式各一份 |

## 附录 C：Envoy AI Gateway 落地清单（第二阶段）

- [ ] 部署 Envoy Gateway + Envoy AI Gateway v1.x，确认 `MCPRoute` / `MCPRouteSecurityPolicy` CRD 可用。
- [ ] 为通用 MCP 与各定开 MCP 定义 `Backend`，路径 `/mcp`。
- [ ] 配置 `MCPRoute`：聚合后端，`toolSelector` 按 `generic__` / `order__` 等前缀过滤。
- [ ] 配置 `MCPRouteSecurityPolicy`：基于 JWT claims / scope 的 CEL 工具级授权，只读客户端禁止写工具。
- [ ] 打通 OTel tracing 与 Prometheus metrics，与 LLM 流量同一栈。
- [ ] 验证 `tools/list` 仅返回有权调用的工具，且 `tools/call` 越权被拒。

---

## 12. 下一步

1. 第二阶段按规划验证 Envoy AI Gateway 的 MCP 路由聚合和工具级授权。桌面端写入只有在客户端支持 MRTR 且通过确认交互验证后才开放。
2. 保持默认只读。接入实际业务表或新增函数前，复核工具角色、数据库授权、租户策略和函数白名单。
