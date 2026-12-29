# 部署当前只读平台

当前分支用于离线验收。真实集群发布须完成外部依赖清点、全新数据库安装验证、签发配置和网关演练。禁止在已有业务库重放安装。

## 按部署边界选择发布计划

使用现有目录编译器的 `plan` 命令。按[部署输入及放行条件](overlays/README.md)提供 `runtime`，只应用经审批的分批清单，公开 HTTPRoute 最后放行。

- 常规部署通过 `foundations` 引用已就绪的独立 Supabase 和可选 Keycloak，六个固定批次和每个业务各自的部署批次全部属于 MCP 命名空间。底座由各自的维护方部署和升级。发布前须验证跨命名空间网络、TLS、身份配置以及专用 PostgREST 和数据库权限。计划列出前置检查，常规目录激活校验各项证据摘要。发布作业负责真实核验。已登记业务只改规则时使用现有 Release 账本生成单容器镜像补丁，禁止重放整套清单。
- 全套隔离验收显式选择 `layout=IsolatedLab`，按八批自建数据库、Supabase Auth service、可选 Keycloak 和含 PostgREST 的应用。Generic 在本 Pod 内先以受限登录完成 TLS 查询，再检查本机 PostgREST 就绪状态。复用验收环境前按[部署输入](overlays/README.md)核对 `rest-env` 的分离登录字段。参照[冷启动验收标准](../../docs/Generic-MCP-数据库连接与K3s冷启动治理技术方案.md)记录启动与故障恢复结果。
- 两种布局的 Docs 都独立滚动更新。启动 3 秒后开始访问真实首页，连续就绪 5 秒后才替换旧副本。更新期间需有一个额外 Docs Pod 的调度容量。只发布业务 MCP 时，不更新 Docs 或共享组件。

两种布局均默认 Supabase Auth service。企业模式必须显式设置 `authMode=Keycloak`。不要直接应用模板或手改已审批清单。

## 底座所有者的受控准备与平台对接

以下 `Provision.cs` 仅用于满足其专用前提的全新环境，日常平台和业务发布无需执行。

1. 使用 .NET 10 和受信的 kubectl。确认独立测试集群、命名空间、数据库所有者与 TLS。新库需提供 auth.uid()、auth.jwt()、anon 和 authenticated。受控准备程序只处理 supabase 命名空间中的 PostgREST 登录和数据库模块。
2. 在已批准的新环境依次执行 `dotnet run --file deploy/k3s/Provision.cs -- --kubeconfig <文件> secret` 和 `dotnet run --file deploy/k3s/Provision.cs -- --kubeconfig <文件> database`。第二步从 [空库入口](../../docs/migrations/platform/install.sql) 展开单一事务，非空或权限不符时终止。程序不轮换已有 Secret。
3. 使用 [目录编译器](../../tools/GenericMcp.Catalog/Program.cs) 的 compile 命令生成候选。按独立审批记录复核服务、授权、投影、镜像摘要和逐工具审计密钥。底层模板不可单独部署。只允许一个发布方管理 /mcp。
4. 委托侧从受控 Secret 注入 `GATEWAY_SIGNING_PEM`、`GATEWAY_SIGNING_KID` 。仅 Keycloak 模式需要事件读取凭据。网关只装载对应公钥，`GATEWAY_TOKEN_ISSUER` 与 `GATEWAY_TOKEN_AUDIENCE` 必须和渲染后的路由一致并与外部签发方及公开资源隔离，开启对应身份源的状态检查和会话续期。委托使用 PUBLISHABLE_KEY，Generic 使用 Supabase__PublishableKey、Auth__Supabase__Issuer 和 Auth__Supabase__JwksUrl。批准目录、环境、正 revision、活动 epoch 与证书绑定必须一致。不要把本地合成值交付给真实服务。
5. 审计连接、只读内省登录、数据库 TLS 和登记权限单独配置。业务 Pod 只持本服务的委托凭据和独立的逐工具审计凭据。业务写入不在本轮发布范围。

完整验收顺序见[清理方案](../../docs/Generic-MCP-全新架构与历史兼容清理技术方案.md)。
