# example K3s 部署

MCP 部署在 Traefik 已监听的 `supabase` 命名空间，入口是 `https://mcp.example.invalid:30443/mcp`。客户端需将该域名解析到 `192.0.2.10`，并信任现有内网 CA。服务通过 `AuthServer` 模式使用集群现有的 Supabase HS256 用户令牌。

## 部署资源

- [Kustomization](kustomization.yaml) 固定私有 Harbor 的 Linux/amd64 镜像摘要，管理工作负载、Service、HTTPRoute 和 NetworkPolicy。
- [Gateway listener](gateway-listener.json) 是现有 `gateway-system/example-gateway` 的独立 HTTPS listener。逐项添加或核对该 listener，保留 Gateway 的现有监听器。入口证书由 `gateway-system/generic-mcp-tls` 提供。
- `supabase/generic-mcp-ca` ConfigMap 的 `example-ca.crt` 是内网 CA 公钥证书。镜像使用现有 `supabase/registry-pull` 拉取。
- `supabase/generic-mcp-runtime` Secret 仅需要 `Supabase__AnonKey` 和 `Database__ReadOnlyConnectionString`。连接使用 `supabase-db.supabase.svc.cluster.local:5432`、`mcp_readonly` 和 `SSL Mode=VerifyFull`，根证书路径为 `/etc/generic-mcp/ca/example-ca.crt`。

## 数据库

[bootstrap.sql](bootstrap.sql) 准备订单表、MCP 白名单和只读角色。执行时通过受控的 psql 输入提供 `mcp_password`。随后执行 [005_read_only_launch.sql](../../docs/migrations/005_read_only_launch.sql)，应用属主和租户读策略以及旧 SQL RPC 撤权。已存在的业务表需要在执行这两个脚本前核对结构和业务策略。

`mcp_readonly` 只获得读取白名单和已登记订单表所需的授权。业务行查询通过 Supabase PostgREST 以用户身份执行。首发登记 `public.orders`，`exposed=true`、`allow_write=false`。

数据库原生 TLS 证书由 `supabase/generic-mcp-postgres-tls` 保存。证书和私钥位于数据库数据卷的 `generic-mcp-tls/` 中，私钥仅 PostgreSQL 可读。由数据库管理员应用 [postgres-tls.sql](postgres-tls.sql) 后热加载。该脚本为 PostgreSQL 启用 TLS 连接能力，现有客户端仍可使用其原有连接模式。 [PostgreSQL TLS 文档](https://www.postgresql.org/docs/17/ssl-tcp.html)

## 发布与验证

```powershell
dotnet publish src/GenericMcp.Host -c Release -p:UseAppHost=false -o artifacts/k3s/publish
docker build --platform linux/amd64 -f deploy/k3s/Runtime.Dockerfile -t generic-mcp:release artifacts/k3s/publish
```

把镜像发布到私有 Harbor 后，将 `kustomization.yaml` 中的摘要改为 registry 验证过的值，然后使用目标 kubeconfig 部署。

```powershell
kubectl --kubeconfig $kubeconfig apply -k deploy/k3s
kubectl --kubeconfig $kubeconfig -n supabase rollout status deployment/generic-mcp
```

按以下标准验收：`/healthz` 报告 `AuthServer`；匿名请求 `/mcp` 得到 `401`；两个真实用户的查询和 CSV 导出均符合 RLS；数据库 `pg_stat_ssl` 中的 `mcp_readonly` 活跃连接均启用 TLS。验收产生的测试用户和订单数据应在测试结束后清理。
