# 部署当前只读平台

当前分支用于离线验收。真实集群发布须完成外部依赖清点、全新数据库安装验证、签发配置和网关演练。禁止在已有业务库重放安装。

## 独立环境

按[独立部署说明](overlays/README.md)向现有目录编译器的 `plan` 请求传入 `runtime`，生成按先后顺序交付的八批资源。清单中的 Supabase Auth service 在同一 Pod 内先完成数据库 TLS 检查，Entry 先提供内部身份代理，公开 HTTPRoute 最后放行。使用[冷启动验收标准](../../docs/Generic-MCP-数据库连接与K3s冷启动治理技术方案.md)记录启动与故障恢复结果。不要直接应用模板、复用共享库准备命令或手改已审批清单。

## 共享底座的受控准备

1. 使用 .NET 10 和受信的 kubectl。确认独立测试集群、命名空间、数据库所有者与 TLS。新库需提供 auth.uid()、auth.jwt()、anon 和 authenticated。受控准备程序只处理 supabase 命名空间中的 PostgREST 登录和数据库模块。
2. 在已批准的新环境依次执行 `dotnet run --file deploy/k3s/Provision.cs -- --kubeconfig <文件> secret` 和 `dotnet run --file deploy/k3s/Provision.cs -- --kubeconfig <文件> database`。第二步从 [空库入口](../../docs/migrations/platform/install.sql) 展开单一事务，非空或权限不符时终止。程序不轮换已有 Secret。
3. 使用 [目录编译器](../../tools/GenericMcp.Catalog/Program.cs) 的 compile 命令生成候选。按独立审批记录复核服务、授权、投影、镜像摘要和逐工具审计密钥。底层模板不可单独部署。只允许一个发布方管理 /mcp。
4. 委托侧从受控 Secret 注入 `GATEWAY_SIGNING_PEM`、`GATEWAY_SIGNING_KID` 和事件读取凭据。网关只装载对应公钥，`GATEWAY_TOKEN_ISSUER` 与 `GATEWAY_TOKEN_AUDIENCE` 必须和渲染后的路由一致并与外部签发方及公开资源隔离，开启身份事件检查和会话续期。委托使用 PUBLISHABLE_KEY，Generic 使用 Supabase__PublishableKey、Auth__Supabase__Issuer 和 Auth__Supabase__JwksUrl。批准目录、环境、正 revision、活动 epoch 与证书绑定必须一致。不要把本地合成值交付给真实服务。
5. 审计连接、只读内省登录、数据库 TLS 和登记权限单独配置。业务 Pod 只持本服务的委托凭据和独立的逐工具审计凭据。业务写入不在本轮发布范围。

完整验收顺序见[清理方案](../../docs/Generic-MCP-全新架构与历史兼容清理技术方案.md)。
