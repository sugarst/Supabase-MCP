# 历史记录 · 第二阶段六容器灰度验收

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

> **此部署已于 2026-12-24 下线。** 请使用[当前 MCP 登录与接入指南](access.md)。下文保留当时的架构和验收证据，旧绑定重启行为、遥测开关及回退步骤均不适用于现有环境。

2026-12-23（UTC+8），目标单节点 k3s 已完成切换。唯一 MCP 地址为源站的 `/mcp`。原直连 Deployment、Service 和专用网络策略已删除。保留的 `generic-mcp` HTTPRoute 指向第二阶段 `mcp-pilot:8090`。内部资源名沿用灰度期命名。`/pilot/mcp` 返回 404，`/pilot/link` 仅处理绑定和解绑。

正式入口在旧服务下线后通过双用户复测。两名用户均通过 PKCE、工具目录、订单匹配与差异核对、跨用户隔离、写入拒绝和审计关联检查。直接使用 Supabase 令牌被拒绝。临时用户和订单已清理。工作负载为 1 个副本、6 个容器。

## 目标 k3s 架构图

```mermaid
flowchart TB
    C["MCP 客户端"] -->|HTTPS| T["Traefik · Gateway API"]
    T -->|/mcp · 唯一工具入口| S["Service · mcp-pilot:8090"]
    T -->|/pilot/link · 账号绑定| S
    T -->|/realms/mcp-pilot · 登录资源| S
    S --> N
    subgraph POD["supabase / mcp-pilot · 单副本，6 个容器"]
        N["Nginx :8090 · 内部 mTLS :4443"]
        N -->|回环| A["委托适配器 :8081 · 绑定最长 300 秒"]
        A -->|经 Nginx mTLS| G["Agent Router + Envoy :1975<br/>本地 MCPRoute · JWKS · CEL"]
        G -->|generic.read · 7 个通用工具| R["同一适配器 :8080 · 一次性兑换"]
        G -->|order.check 与 pilot=enabled| O["Order MCP :8181<br/>order__check_order"]
        O ==>|mTLS · 委托最长 60 秒 · 限定订单 ID| R
        R ==>|用户凭据 · 订单仅调用一次 get_orders| M["Generic MCP :8180<br/>白名单 · 只读 · 限流"]
        M --> P["回环 PostgREST :3000"]
        O -.->|mTLS| I["Generic 内部审计 :8082"]
    end
    N -->|登录与授权码 PKCE| K["共享 Keycloak · mcp-pilot realm"]
    A -->|内省与换票| K
    A -->|登录与身份复核| AU["Supabase Auth · HS256"]
    M -->|AuthServer| AU
    P -->|TLS · 用户上下文| DB["共享 PostgreSQL · public.orders · RLS"]
    M -->|TLS · 元数据| DB
    M -.-> LOG["同库 mcp_private.audit_events · 仅追加"]
    I -.-> LOG
    M -.-> OT["OpenTelemetry（OTel）· 可选，默认关闭<br/>已有平台时导出追踪与指标"]
    O -.-> OT
    style OT stroke-dasharray: 5 4
```

粗线标出订单内部委托，虚线表示审计与遥测。只有虚线框内的 OTel 采集器是可选集成。关闭遥测不影响数据库审计。适配器的两个端口属于同一进程。图中省略返回路径和内部代理的重复跳转。

## 客户端接入

1. 在共享 Keycloak 的独立 `mcp-pilot` realm 创建或授权试点用户。只有管理员能维护 `pilot` 属性。验收结束后临时账号已删除，未给现有业务账号授权。
2. 使用原 MCP 的 HTTPS 源站，签发者路径为 `/realms/mcp-pilot`。客户端 `desktop` 使用授权码和 PKCE S256，已注册回调为 `http://127.0.0.1:18763/callback`。默认包含 `generic.read`。订单核对需同时请求 `order.check` 且账号具备 `pilot=enabled`。
3. 在可信客户端通过 HTTPS 向 `/pilot/link` 发送 POST。使用 Keycloak Bearer 令牌和 JSON 格式的 Supabase 登录字段 `email`、`password`。成功返回 204。避免将凭据写入命令行或日志。使用同一令牌连接 `/mcp`，令牌受众应包含该完整 URL。绑定最多持续 300 秒，换令牌或 Pod 重启后需要重新绑定。DELETE 同一路径可解绑。
4. 使用 `generic__` 前缀的 7 个读工具和按权限可见的 `order__check_order`。原客户端需重新登录、绑定并刷新工具目录。原直连写入和扩展工具未开放。

## 部署范围

正式服务使用独立 Deployment 和 ClusterIP，单副本包含 Generic、回环 PostgREST、Order、委托适配器、Agent Router 1.3.0 与 Envoy 1.40.2 组成的网关容器以及 Nginx。网关以独立模式加载本地 MCPRoute 配置。未安装集群级控制器、修改共享 Gateway API CRD 或给 Order 创建外部路由。

适配器启用 `LOOPBACK_ONLY=true`，两个监听器均绑定 127.0.0.1。Order 经 mTLS、短期换票、一次性委托调用同一 Pod 内的 Generic。Generic 使用已绑定用户的 Supabase 凭据读取订单。写工具在路由、适配器及 Generic 上关闭。审计使用 [010](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/010_audit_events.sql) 和 [011](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/011_audit_lifecycle.sql)，未启动归档或删除任务。

## 可选的 OpenTelemetry

应用默认关闭遥测导出。本次部署已有可用的 OTLP 采集器，两个服务都显式开启了导出。无采集器时可关闭，不影响 PostgreSQL 审计、权限检查和业务日志。共享采集器由平台独立管理。

在仓库根目录使用 PowerShell 7.4+，将 `$kubeconfig` 指向目标集群。以下命令均为服务端预检，不保存配置。

```powershell
# 关闭两个服务的导出，并移除显式的 OTLP 地址
./deploy/k3s/Set-McpTelemetry.ps1 -Kubeconfig $kubeconfig -Disable

# 开启并指定已有的 OTLP/gRPC 采集器
./deploy/k3s/Set-McpTelemetry.ps1 -Kubeconfig $kubeconfig -Endpoint https://collector.example.invalid:4317
```

确认输出后，给所选命令追加 `-Apply`。脚本只修改同一 Deployment 内 `generic`、`order` 的两个环境变量。配置变化会触发滚动更新，内存绑定随 Pod 更换失效，客户端需重新绑定。无需重建镜像。使用其他环境时可指定 `-Namespace` 和 `-Deployment`。

## 镜像与版本

```mermaid
flowchart TB
    H["Harbor · generic-mcp"]
    B["共享镜像 · sb-postgrest"]
    subgraph POD["Deployment · mcp-pilot · 1 个副本"]
        E["Nginx · edge"]
        A["委托适配器 · adapter"]
        R["Agent Router + Envoy · router"]
        G["Generic MCP · generic"]
        O["Order MCP · order"]
        P["PostgREST"]
    end
    H -->|phase2-edge-YYYYMMDD-N| E
    H -->|phase2-adapter-YYYYMMDD-N| A
    H -->|phase2-router-YYYYMMDD-N| R
    H -->|phase2-generic-YYYYMMDD-N| G
    H -->|phase2-order-YYYYMMDD-N| O
    B --> P
    CFG["ConfigMap · mcp-unified-config"] -.-> E
    CFG -.-> R
```

Harbor 仓库统一为 `<项目>/generic-mcp`。标签格式为 `phase2-<组件>-YYYYMMDD-N`，组件分别为 `generic`、`order`、`adapter`、`router`、`edge`。发布前逐一核对摘要，工作负载固定到对应 SHA-256。共享 PostgREST 继续使用 `<项目>/sb-postgrest`。

## 切换前的灰度验收记录

| 项目 | 现场结果 |
|---|---|
| 原服务 | 原 Pod 2/2，重启 0 次。两名用户的原工具目录和订单读取正常。健康检查 200，匿名访问 401，文档站 200 |
| 灰度服务 | 恢复后 6/6。匿名访问 401。未绑定时拒绝。具备权限时 8 个工具，移除订单 scope 后 7 个 |
| 订单与委托 | 两轮各两名临时用户。金额匹配、不匹配、他人订单不可见均通过。共 12 次核对与 12 次内部读取。每轮对两名用户的匹配请求按 trace ID 核实审计事件对 |
| 权限 | 拒绝跨用户复用会话、写入请求和解绑后的访问。外部访问订单与内部审计路径均返回 404 |
| 隔离演练 | 灰度缩至 0 时返回 503，原入口、健康检查和文档站探测正常。恢复至 1 后再次完成双用户验收 |
| 共享环境 | 原 8 条和新增 3 条 HTTPRoute 均为 Accepted、ResolvedRefs。两个 Gateway 均为 Programmed。数据库三类连接均启用 TLS |
| 清理 | 清理合成订单及临时身份。复查灰度 realm 和本次 Supabase 测试账号均为 0。保留脱敏审计 |

## 回退与维护

切换后将 `deployment/mcp-pilot` 缩至 0 会中断正式服务。回退前核对镜像、ConfigMap、客户端受众和 HTTPRoute 的版本一致性。如需恢复第一阶段，先用切换前清单恢复专用网络策略、Service 和 Deployment，通过内部验证后再改回入口后端。保留共享 Secret、数据库和审计表，不要重跑迁移。

工作负载证书需在到期前成组更新，具体日期以所在环境为准。Keycloak 签名轮换时同步更新网关本地 JWKS，升级主题时检查版本化静态资源路径。共享 Keycloak 的集群内连接仍使用受网络策略限制的 HTTP。此次未验证多副本、持续压力、告警送达、桌面客户端原生登录或写入。完整控制器拓扑的证据见 [P1 隔离验收](第二阶段-P1工程治理与隔离验收.md)。
