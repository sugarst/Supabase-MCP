# example k3s 扩展实例

部署目标是 `supabase/generic-mcp-extended`。它与[原只读实例](../k3s/README.md)共用 HTTPS 监听器、Supabase Auth、Storage 和 Functions。两个 Deployment、Service、HTTPRoute、运行时 Secret 和订单数据库各自独立。

| 项目 | 只读实例 | 扩展实例 |
| --- | --- | --- |
| MCP 路径 | `/mcp` | `/extended/mcp` |
| 探活路径 | `/healthz` | `/extended/healthz` |
| 订单所在数据库 | `postgres` | `mcp_extended` |
| 用户工具数 | 7 | 15 |
| 订单写入 | 禁止 | 仅允许本人的订单，需 MRTR 确认 |
| 用户目录 | 关闭 | 关闭 |

两个入口均要求真实用户的 HS256 access token，由 Host 通过 `AuthServer` 校验。内网域名 `mcp.example.invalid` 与 `supabase.example.invalid` 解析到 `192.0.2.10`，端口为 `30443`，客户端需信任内网 CA。扩展实例使用精确匹配路径，未修改 Gateway 监听器、原路由或 Supabase 签名配置。

## 数据和凭据边界

- 保留原 PostgreSQL 集群和现有登录角色。两个库里的 `public.orders` 和白名单互相独立，扩展库不复制原库数据。元数据连接使用 `mcp_readonly`，用户请求交给同 Pod 的 PostgREST，以原始 JWT 执行 RLS。两条数据库连接都校验 CA 和主机名。
- `Supabase__UsePostgrestSidecar=true` 只改变 PostgREST 的地址。数据端口绑定 `127.0.0.1:3000`，Service 只发布 Host 的 8080。PostgREST 从 `sb-rest` 读取现有 HS256 验签密钥。Host 容器不注入签名密钥或服务角色密钥。具有 Pod 管理权限的运维人员仍需按敏感工作负载管理该 Pod。
- 扩展库运行 [database.sql](database.sql)，引入 001、005、006、007 并开放订单写白名单。**不要在原库运行这些扩展初始化操作。** 同一 PostgreSQL 实例上的账号和密码仍然共享，轮换时要同步更新对应的运行时 Secret。
- 原项目数据库仅增加新私有桶 `mcp-extended` 的读取策略。对象按 `owner_id` 隔离。只读函数白名单仅含 `hello`，若函数实现改变，重新审查其副作用。管理员工具保持关闭。
- 工具面向此 Supabase 项目中通过校验的用户，订单数据按属主和租户隔离。独立路径本身不限制用户范围。如果仅允许指定团队访问，还需在网关或 Host 中落实相应授权。

## 首次部署

在仓库根目录运行。需要 .NET 10 SDK、Python 3、Docker、kubectl 和已授权的 kubeconfig。依赖原环境的 `generic-mcp-ca`、`registry-pull`、`generic-mcp-runtime`、`sb-credentials`、`sb-rest`、`supabase-db-0`，以及 `gateway-system/example-gateway` 的 `generic-mcp` 监听器。迁移用 `supabase_admin` 执行，脚本需要读指定 Secret、创建新 Secret 和进入数据库 Pod 的权限。

1. 如需构建新镜像，先执行以下命令。推送到受信任的私有 Harbor 后，把返回的镜像摘要写入 [kustomization.yaml](kustomization.yaml)。复用已发布的摘要时跳过构建。

```powershell
dotnet restore GenericMcp.slnx
dotnet test GenericMcp.slnx -c Release --no-restore -warnAsError:xUnit1051
dotnet publish src/GenericMcp.Host -c Release --no-restore -p:UseAppHost=false -o artifacts/k3s/extended-publish
docker build --platform linux/amd64 -f deploy/k3s/Runtime.Dockerfile -t generic-mcp:extended artifacts/k3s/extended-publish
```

2. 将 `$k` 指向本机 kubeconfig，确认上下文及目标资源。在 Supabase Storage 管理界面或 API 新建私有桶 `mcp-extended`，文件上限 1 MiB。检查已有 Storage 策略和只读 `hello` 函数。首次初始化执行下列三个操作，每步成功后再继续。脚本不覆盖已有 Secret 或数据库。若中途失败，应核对已经完成的步骤，保留已存在的数据。

```powershell
kubectl --kubeconfig $k config current-context
python deploy/k3s-extended/provision.py --kubeconfig $k secret
python deploy/k3s-extended/provision.py --kubeconfig $k database
python deploy/k3s-extended/provision.py --kubeconfig $k storage
```

3. 常规发布只需应用扩展目录。核对路由的 `Accepted` 和 `ResolvedRefs`，两个条件均应为 `True`。扩展 Pod 应显示 `2/2`，只读 Pod 应保持原有名称和镜像。

```powershell
kubectl --kubeconfig $k apply -k deploy/k3s-extended --dry-run=server
kubectl --kubeconfig $k apply -k deploy/k3s-extended
kubectl --kubeconfig $k -n supabase rollout status deployment/generic-mcp-extended --timeout=180s
kubectl --kubeconfig $k -n supabase get httproute generic-mcp-extended -o jsonpath='{.status.parents[*].conditions}'
kubectl --kubeconfig $k -n supabase get pods -l 'app.kubernetes.io/name in (generic-mcp,generic-mcp-extended)'
```

4. 检查两个探活端点和匿名请求。匿名 MCP POST 应返回 401。使用两名临时用户按[第一阶段验收记录](../../docs/第一阶段-配置与验收.md)分别核对工具集、查询、CSV 和行隔离。具备 MRTR 能力的测试客户端还应检查取消、确认和重放拒绝。测试结束后清理专用订单、确认记录、对象和测试用户，撤销临时上传策略。

## 回退

紧急停写可先在 **`mcp_extended`** 中执行以下语句。然后将 [workload.yaml](workload.yaml) 的 `Features__Crud__Write` 设为 `false` 并重新应用扩展目录，核对写工具从目录消失且直接调用被拒绝。

```sql
update public.mcp_exposed_tables set allow_write=false
where schema_name='public' and table_name='orders';
```

完全下线扩展服务可执行 `kubectl --kubeconfig $k delete -k deploy/k3s-extended`。此命令只移除该目录声明的 Kubernetes 资源。它会保留扩展库、私有桶、Storage 策略和独立 Secret。若要永久退役，先审查数据保留要求，再单独回收这些资源。复核原入口的 7 个只读工具与原库 `allow_write=false`。
