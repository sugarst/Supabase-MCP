# GenericMcp — Supabase 通用 MCP

[English](README.en.md) · [Apache-2.0](LICENSE) · [参与贡献](CONTRIBUTING.md) · [安全报告](SECURITY.md) · [第三方许可](THIRD_PARTY_NOTICES.md) · [发布检查](docs/发布检查.md)

**[连接现有 MCP 服务 · 登录、WorkBuddy 自动续期与模拟订单验收](docs/access.md)**

统一入口支持[两种认证模式](docs/MCP-统一认证-双模式接入.md)。默认使用 Supabase Auth service，企业环境显式选择 Keycloak。[K3s 常规发布](deploy/k3s/overlays/README.md) 通过 `runtime.foundations` 复用独立 Supabase 底座。企业模式显式设置 `runtime.authMode=Keycloak` 并绑定独立 Keycloak。只有自建全套隔离验收环境使用 `runtime.layout=IsolatedLab`。

试点环境另见 [PAT 自助管理](docs/MCP-统一认证-M3-开发者门户.md)与 [OAuth 自动发现及客户端接入](docs/MCP-统一认证-M4-OAuth自动发现与客户端接入.md)。两项功能默认关闭。

**一个基础设施型通用 MCP + N 个业务领域 MCP，每个业务领域 MCP 可以提供多个业务工具。**

通用 MCP 统一提供受控的数据访问能力。各领域团队独立维护业务规则，通过网关逐步开放工具，AI 客户端始终连接同一个 `/mcp` 入口。N 表示业务领域 MCP 的数量，工具数量由各领域按需决定。

- **Supabase** 必须提前独立部署并验收，提供数据库、RLS、Supabase Auth service 和受控 REST 服务。Keycloak 可选，启用时也须提前就绪。
- **Generic MCP** 负责可复用的通用数据能力。
- **业务 MCP** 负责独立演进的业务规则。
- **Entry、Delegation 和 MCP 网关** 分别负责公开入口、身份与授权校验、按已批准的目录聚合工具。
- **OpenTelemetry** 作为可选的观测能力，按需启用。

业务团队用[现有 SDK 和模板](templates/README.md)在独立仓开发，可以使用任意 AI 编程工具。按[独立发布流程](deploy/k3s/overlays/README.md)更新已登记业务规则时，只替换目标 Deployment 中的业务镜像。新增工具、改变权限或数据投影须先通过目录审批。首次升级网关后，新业务按批准目录动态加入，网关和 Generic 分开部署，新增后端无需修改共享 Pod 模板。客户端始终使用原来的 `/mcp`。

例如，订单 MCP 调用 Generic MCP 查询订单，再核对金额和状态。日后若要检查发货条件，可以在同一个订单 MCP 中新增工具，为它单独登记权限和数据依赖。订单和库存均为独立示例，空平台没有业务工具。Generic MCP 基于 .NET 10，默认只读，通过表白名单和用户身份限制访问。共享运行时首次升级后，在现有类型与操作范围内增加表、开放字段或撤销权限，按[目录发布流程](deploy/k3s/overlays/README.md)审批和切换配置即可，无需重建 Generic 镜像。数据库新增列不会自动对外开放。

[阅读项目文章《给 AI 加一个业务工具，为什么不用再接一次数据库？》](https://supabase-mcp-story.neoncompass6.chatgpt.site/) · [查看交互式架构图](https://supabase-mcp-unified.neoncompass6.chatgpt.site/)

## 快速开始

使用支持 .NET 10 的 SDK 和 Git。在仓库根目录运行下面的命令即可验证主解决方案，无需连接业务数据库。

```bash
dotnet restore GenericMcp.slnx --locked-mode
dotnet test GenericMcp.slnx -c Release --no-restore
```

## 默认只读工具

空目录只有 `list_tables`、`list_views` 和 `describe_table`。可见范围由目录和运行身份共同限制。登记表、列和操作并发布对应的投影后，才会出现行读取和导出工具。独立示例见[订单](samples/OrderMcp)和[库存](samples/InventoryMcp)。

## 统一入口与工具权限

客户端使用公开的 `/mcp`。委托服务校验登录和活动目录，原生模式实时复核 Supabase 会话，企业模式核对绑定与 Keycloak 身份事件，并为内部网关单独签发短期令牌。业务服务只接收本服务的凭据，逐工具验证审计身份。部署边界、验证进度和历史说明见[全新架构清理方案](docs/Generic-MCP-全新架构与历史兼容清理技术方案.md)。此前环境的验收报告不能用于本轮发布。

## 数据库基础配置

只允许在符合前置条件的空库使用[安装清单](docs/migrations/platform/install.sql)。准备步骤见[部署指南](deploy/k3s/README.md)。订单结构、测试数据和写回执位于[测试夹具](tests/fixtures/orders)，不进入平台安装。

## 构建与依赖管理

主解决方案从 [Directory.Build.props](Directory.Build.props) 继承 .NET 10、可空检查、隐式 using 和依赖锁文件配置。订单与库存各有独立的 Domain、Host、Tests 和 `.slnx`，消费当前 SDK 和 Core 0.6.0。`dotnet test GenericMcp.slnx` 不含两个示例或 Node 回归。

- [Directory.Packages.props](Directory.Packages.props) 统一维护直接包版本。各项目仅声明所需包名。Core 保留独立的打包版本，不全局提升传递依赖。
- [NuGet.Config](NuGet.Config) 在主解决方案仅启用 nuget.org。订单原型另用[专属配置](samples/OrderMcp/NuGet.Config)将 GenericMcp.Core 映射到本地候选包源。凭据留在开发机或 CI。
- 日常验证和发布使用 `dotnet restore GenericMcp.slnx --locked-mode`。有意变更依赖时，更新中央版本或项目引用后执行 `dotnet restore GenericMcp.slnx --force-evaluate`，评审并提交受影响的 `packages.lock.json`，再做锁定还原和回归。
- MCP 三个 NuGet 包精确锁定为 `[2.5.0]`。详见[架构检查](tests/architecture/Test-Architecture.ps1)。

## 配置与启动

Host 需要 `Catalog__DelegatedOnly=true`、`Catalog__File=/catalog/generic.json`、`Catalog__Environment`、能力端口与证书指纹。使用受审的部署清单配置数据库 TLS、限流、审计及各工具凭据。Supabase 使用 `Supabase__Url`、`Supabase__PublishableKey`、`Auth__Supabase__Issuer` 及 `Auth__Supabase__JwksUrl`，内省使用只读连接 `Database__ReadOnlyConnectionString`。不要将密钥写入目录或仓库。

### 可选的 OpenTelemetry

Generic、Delegation、内部 MCP 网关与使用 Business.Hosting 的业务 MCP 共用[可选遥测配置](src/GenericMcp.Host/OptionalTelemetry.cs)。默认 `Telemetry__Enabled=false`，无需采集器。要接入已有观测平台，仅为目标服务设置 `Telemetry__Enabled=true` 和 `OTEL_EXPORTER_OTLP_ENDPOINT`（例如 `http://collector:4317`，HTTP(S) 绝对地址，不带凭据、查询或片段）。开关在启动时读取，切换需要更新该工作负载。按服务标识区分，命名空间为 `mcp`，只订阅指定的应用跟踪和指标源。认证、限流、数据库审计和应用日志独立运行。

## 生成与验证

1. 取得当前 SDK 快照，按[技术方案](docs/Generic-MCP-全新架构与历史兼容清理技术方案.md)准备登记文件和独立审批摘要。执行 `dotnet run --project tools/GenericMcp.Catalog -c Release -- compile REGISTRY SHA256 EVIDENCE NEW_DIR`。
2. 按[动态目录方案](docs/通用MCP能力沉淀与业务SDK、工程模板及独立发布架构收敛技术方案.md)登记列类型、过滤列、导出列和各业务来源的返回列。新表可省略资源的 `snapshot`，业务契约仍需 SDK 证据。使用同一个 Host 运行 `dotnet GenericMcp.Host.dll --verify-projection <候选目录>/generic.json <批准的文件SHA256>`，同时校验同目录下的委托映射。独立核验完整清单和数据库结构。
3. 使用同一份登记文件、快照及镜像锁运行 `plan`。出现 `inPlace` 计划时按[原地更新步骤](deploy/k3s/overlays/README.md)预置 `catalog-live`。新增业务时还要单独交付目标服务、网络和身份配置，并更新按角色隔离的证明验证值。核验各副本确认后推进数据库活动版本。逐版本核对前序清单摘要、工作负载、工具和桌面权限。撤出业务时，保留仍获批的通用读取，排空后再清理对应审计登记。参见[登记与撤出回归](tests/architecture/Test-Projection.ps1)。
4. 运行 [CI](.github/workflows/ci.yml) 的离线回归。数据库、集群和桌面端的真实验收须另行记录。

## 本地文档站

使用 Node.js 22.23.4 或更高版本，在仓库根目录运行以下命令。文档站独立于 .NET 服务，无需启动数据库或配置凭据。

```bash
npm --prefix site ci
npm --prefix site start
```

打开终端显示的本地地址（默认 `http://localhost:4321/`），按 `Ctrl+K` 或 `⌘K` 搜索。左侧目录自动收录 `docs/**/*.md` 和项目、k3s、Core、生成工具的 README。新文档放在 `docs/` 下，以 `# 标题` 开头，用二、三级标题生成页内目录。源码和迁移文件链接指向 GitHub 的 `main` 分支。

- 写作时运行 `npm --prefix site run dev` 实时预览。全文搜索依赖构建生成的 Pagefind 索引，修改后重新运行 `npm --prefix site start` 验证。
- 运行 `npm --prefix site run build` 生成 `site/dist/`，可通过静态 HTTP 服务在站点根路径提供访问。发布前同时复核正文、静态资源和搜索索引。

## 在自己的网关发布文档

站点位于 `/docs/`，与 MCP 共用域名。页面和搜索索引可能向所有可达用户开放。只发布已脱敏的内容。提交或推送 Git 不触发部署。

1. 使用 Node 24、Docker 和 .NET 10。运行 `npm --prefix site ci`。设置 `MCP_DOCS_ORIGIN` 为 HTTPS 源地址（仅域名及可选端口），`MCP_REGISTRY` 为 Harbor 主机及可选端口。准备可发布版本前还须设置 `MCP_EXPECTED_API`，未设置时只可本地构建。按需在 [清单](deploy/docs/resources.yaml) 调整命名空间、Gateway、镜像拉取 Secret，Harbor 项目为 `infra`。
2. 运行 `dotnet run --file deploy/docs/Release.cs -- prepare`。它检查本地工作区、站点、索引和 Nginx 镜像，输出候选版本。使用 `npm --prefix site run preview -- --base /docs --outDir dist-gateway` 预览。使用 `inspect` 复核本地候选。
3. 仅在部署机上设置 `MCP_KUBECONFIG`、`MCP_EXPECTED_API`（完整 Kubernetes HTTPS API 地址）、`MCP_HARBOR_USER`、`MCP_HARBOR_PASSWORD_FILE`、`MCP_HARBOR_CA` 和 `MCP_GATEWAY_CA`。文件放在仓库外，使用最小权限。确保域名能解析。每次明确批准目标和版本后才运行 `dotnet run --file deploy/docs/Release.cs -- publish <版本号>`。脚本检查目标、预检清单、按摘要部署并验证 HTTPS。改变目标需重新准备。
4. 回退前核对上下文和历史版本。经批准后执行 `kubectl --kubeconfig <配置路径> -n supabase rollout undo deployment/generic-mcp-docs`，只回退文档工作负载。
