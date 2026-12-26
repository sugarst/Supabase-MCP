# 目标环境 K3s 部署

> **第一阶段历史模板。** 目标集群现已使用[第二阶段统一入口](../../docs/access.md)。在该环境重新应用本目录会恢复旧工作负载，并可能覆盖正式 `/mcp` 路由。

**示例模板，替换占位值后才能部署。** 域名、网关名称、证书与 Secret 名称、镜像地址及摘要、HostAliases、出口 CIDR 和端口须与目标环境一致。使用已验证的真实镜像摘要替换两个全零摘要。若使用现有 Secret，请核对连接串中的 CA 文件名与挂载一致。不要把渲染结果提交到 Git。

示例中 MCP 部署在 Traefik 已监听的 `supabase` 命名空间，入口是 `https://mcp.example.invalid:30443/mcp`。客户端需将该域名解析到 `192.0.2.10`，并信任现有内网 CA。服务通过 `AuthServer` 模式使用集群现有的 Supabase HS256 用户令牌。

> **部署范围**　此目录维护第一阶段单一 Generic Host。示例中的全零摘要不对应任何发布镜像。此清单不安装第二阶段的 GatewayClass、MCPRoute、Order、委托适配器或采集器，不创建审计登录，也不执行 010、011。第二阶段请按[隔离验收手册](../../docs/第二阶段-P1工程治理与隔离验收.md)复现。

## 部署资源

- [Kustomization](kustomization.yaml) 使用示例镜像与占位摘要，管理工作负载、Service、HTTPRoute 和 NetworkPolicy。
- [Gateway listener](gateway-listener.json) 是现有 `gateway-system/example-gateway` 的独立 HTTPS listener。逐项添加或核对该 listener，保留 Gateway 的现有监听器。入口证书由 `gateway-system/generic-mcp-tls` 提供。
- `supabase/generic-mcp-ca` ConfigMap 的 `root-ca.crt` 是内网 CA 公钥证书。镜像使用现有 `supabase/registry-pull` 拉取。
- `supabase/generic-mcp-runtime` Secret 仅需要 `Supabase__AnonKey` 和 `Database__ReadOnlyConnectionString`。连接使用 `supabase-db.supabase.svc.cluster.local:5432`、`mcp_readonly` 和 `SSL Mode=VerifyFull`，根证书路径为 `/etc/generic-mcp/ca/root-ca.crt`。
- `generic-mcp-data` 是专用运行时 Secret。Host 只取 `confirmation`，Pod 内的 PostgREST 只取 `postgrest` 连接串和 `sb-rest` 中已有的 HS256 验签密钥。Host 不持有签名密钥或服务角色密钥。
- [工作负载清单](workload.yaml) 打开 Extended、RunSql，关闭 Crud.Write，配置私有桶和只读函数，关闭 AdminTools。是否能调用还取决于角色、白名单和数据库策略。同一个 Pod 只有一个 MCP 进程。PostgREST 的数据端口为 `127.0.0.1:3000`，探针端口 3001 不由 Service 发布。Service 只发布 8080。HTTPRoute 仅匹配 MCP 域名，未知路径交给 Host 返回 404，避免旧客户端请求落到共享网关的通配站点。

## 数据库

[bootstrap.sql](bootstrap.sql) 准备订单表、MCP 白名单和只读角色。执行时通过受控的 psql 输入提供 `mcp_password`。随后执行 [005_read_only_launch.sql](../../docs/migrations/005_read_only_launch.sql)，应用属主和租户读策略以及旧 SQL RPC 撤权。已存在的业务表需要在执行这两个脚本前核对结构和业务策略。

首次部署时，先在原库完成以上步骤。已经运行只读版的项目跳过初始化，避免重置只读密码或白名单。需要 Python 3、kubectl 及可管理指定 Secret、访问数据库 Pod 的运维权限。`$kubeconfig` 为本机已有配置文件路径。

```powershell
kubectl --kubeconfig $kubeconfig config current-context
python deploy/k3s/provision.py --kubeconfig $kubeconfig secret
python deploy/k3s/provision.py --kubeconfig $kubeconfig database
```

[provision.py](provision.py) 通过标准输入创建 Secret 并执行 [unified.sql](unified.sql)。它将 006、007、[009](../../docs/migrations/009_tool_rbac.sql) 展开到同一个事务内，先校验原只读库，再创建独立登录 `mcp_gateway`、安装查询与确认函数、角色表和限制性 RLS，保留 `public.orders` 的只读白名单。**只能运行一次**，已有 Secret 时跳过 `secret`。数据库操作失败会回滚，校验前置条件后可复用原 Secret 重试。不要直接运行模板或在 009 后重跑 006、007。历史扩展库不参与迁移。

**隔离验收入口**。在仓库根目录执行 `dotnet run --file deploy/k3s/Provision.cs -- --kubeconfig $kubeconfig secret`，另两步分别将末尾参数换成 `database`、`storage`。先确认配置指向获批的一次性环境。每次初始化只能选一套工具执行。遇到超时或部分写入，先核对 Secret、数据库事务和桶策略状态，禁止直接改用另一套入口重试。无集群回归用 `./tests/migration/Test-Deployment.ps1`。

新环境需另行创建私有桶 `mcp-extended`、检查只读函数 `hello`。首次为该桶安装 [Storage 策略](storage.sql) 时执行 `python deploy/k3s/provision.py --kubeconfig $kubeconfig storage`。本集群复用已有桶及策略，不能重复执行。008 是隔离示例。

## 角色授权与撤销

在 `postgres` 中以 DBA 身份执行。使用可信签发方和目标用户真实 UUID 替换 psql 变量。未分配角色即只读，无需添加 reader。不要把 Supabase JWT 里的数据库 `role` 改成业务角色。

在 psql 中设置 `issuer` 与 `subject` 后，执行以下授权语句即可允许新增和修改订单。

```sql
insert into mcp_private.tool_roles(issuer, subject, role_name)
values (:'issuer', :'subject'::uuid, 'writer') on conflict do nothing;
```

需要撤销 writer 时，单独执行以下语句。若用户同时具有 admin，仍然保留管理员权限。

```sql
delete from mcp_private.tool_roles
where issuer=:'issuer' and subject=:'subject'::uuid and role_name='writer';
```

示例 issuer 为 `https://supabase.example.invalid:30443`，不带尾斜杠。角色与工具映射见[项目说明](../../README.md#统一入口与工具权限)。每名用户可分配多行。移除授权后用相同令牌重新列出工具，验证直接调用也被拒绝。删除或迁移业务用户时同步清理其已分配角色。

`mcp_readonly` 承担白名单、授权映射和元数据读取。为内省授予的业务表 SELECT 仍受 RLS 约束，不能用于代查用户数据。专用 PostgREST 以 `mcp_gateway` 登录，在每次请求中切换为 `authenticated`，沿用原用户令牌。009 对订单 DML、结构化查询与确认 RPC 额外限制会话登录身份和角色。公共 REST 登录不满足条件。仅暴露 `public`，禁止把 `mcp_private` 加入 PostgREST 数据架构。

数据库原生 TLS 证书由 `supabase/generic-mcp-postgres-tls` 保存。证书和私钥位于数据库数据卷的 `generic-mcp-tls/` 中，私钥仅 PostgreSQL 可读。由数据库管理员应用 [postgres-tls.sql](postgres-tls.sql) 后热加载。该脚本为 PostgreSQL 启用 TLS 连接能力，现有客户端仍可使用其原有连接模式。 [PostgreSQL TLS 文档](https://www.postgresql.org/docs/17/ssl-tcp.html)

## 发布与验证

```powershell
dotnet restore src/GenericMcp.Host --locked-mode
dotnet publish src/GenericMcp.Host -c Release --no-restore -p:UseAppHost=false -o artifacts/k3s/publish
docker build --platform linux/amd64 -f deploy/k3s/Runtime.Dockerfile -t generic-mcp:release artifacts/k3s/publish
```

把镜像发布到私有 Harbor 后，将 `kustomization.yaml` 中的摘要改为 registry 验证过的值，然后使用目标 kubeconfig 部署。

```powershell
kubectl --kubeconfig $kubeconfig apply -k deploy/k3s
kubectl --kubeconfig $kubeconfig -n supabase rollout status deployment/generic-mcp
```

验收时检查 `/healthz` 的 `supabaseTokenValidation` 为 `AuthServer`（仅表示进程与开关状态），再确认匿名 `/mcp` 返回 401、旧 `/extended/mcp` 与 `/extended/healthz` 均为 404。核对两个真实用户的目录、查询和 CSV。仅在完成[独立写入审批与适配器配置](../../docs/Generic-MCP-数据库基线与写入扩展.md)后，才用 MRTR 客户端验证确认、取消、重放与撤权。检查 `pg_stat_ssl` 中 `mcp_readonly` 与 `mcp_gateway` 两类连接。详见[验收记录](../../docs/第一阶段-配置与验收.md)。

## 停写与回退

1. 紧急停写时在 `postgres` 执行 `update public.mcp_exposed_tables set allow_write=false where schema_name='public' and table_name='orders';`，然后关闭 `Features__Crud__Write` 并重新应用清单。旧工具调用也应被拒绝。
2. 如需全部回到只读，设置 `Features__Extended=false` 后发布。保留数据库限制性策略，核对普通用户及原管理员均仅见基础读工具。若需回滚镜像，配合停写使用已验证的只读版本，保留统一域名的路由保护。
3. 原扩展实例和专属 Secret 已移除。原扩展库已停用，写白名单已关闭，`authenticator` 和 `mcp_readonly` 的旧库连接授权已撤销。不要将回退操作指向旧库。
