# Generic MCP 委托服务与网关联动

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

本文对应[通用化技术方案](Generic-MCP-业务解耦与统一工具登记授权技术方案.md)的第 3 步。首个候选包沿用 `phase2-readonly-v1` 的七个 Generic 读取工具和一个独立订单核对工具。**本地已验证候选配置及授权逻辑。现有 k3s 基础模板继续使用原规则，切换需要隔离环境的比对记录与独立审批。**

## 一、三个运行状态

| 模式 | 实际执行的决定 | 能力查询失败时 | 模板 |
| --- | --- | --- | --- |
| 兼容模式 | 原委托名单、既有业务规则和 Generic 运行时授权 | 不发起查询 | [基础模板](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/phase2/kustomization.yaml) |
| `shadow` | 原规则。委托额外计算候选结果，记录放宽、收紧和不可用 | 记录不可用，保留原规则的判定 | [影子比对](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/releases/phase2-readonly-v1/kustomization.yaml) |
| `enforce` | 只使用已批准的候选规则，按当前身份和 Generic 能力取交集 | 停止转发，返回不可用 | [强制执行](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/deploy/k3s/phase2-enforce/kustomization.yaml) |

未配置候选参数时保持兼容模式。部分配置、非法模式、清单摘要不符、强制模式缺少审批或开启写入都会阻止候选服务启动。影子模式下，Generic 为候选查询建立独立的工具登记和限流器。候选规则即使收紧，也不会改变原目录、票据和数据请求。比对仍会产生额外的身份校验和内省请求。

## 二、如何生成候选包

[发布编译器](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/tools/GenericMcp.Catalog/release.mjs)以[冻结登记](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/phase2-readonly.json)为输入。先按[契约核对指南](Generic-MCP-只读工具契约与差异检查.md)采集两套 Generic 配置、委托和 Order 的最新证据。确认 SDK、授权操作、资源、映射及网关基线一致后，再生成候选包。

| 文件 | 用途 |
| --- | --- |
| [delegation.json](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/releases/phase2-readonly-v1/delegation.json) | 直接读取索引，业务源工具、目标读取、字段映射、受众、scope 及工作负载凭据引用 |
| [generic.json](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/releases/phase2-readonly-v1/generic.json) | 基于已审查的订单结构生成六列投影及四项行读取操作 |
| [route.yaml](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/releases/phase2-readonly-v1/route.yaml) | 路由器独立配置，默认拒绝，按后端生成工具、专属请求头、授权目标与声明条件 |
| [gateway.conf](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/releases/phase2-readonly-v1/gateway.conf) 与 [policies.yaml](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/releases/phase2-readonly-v1/policies.yaml) | 生成回环代理、mTLS 上游和工作负载网络边界 |
| [identity-plan.json](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/releases/phase2-readonly-v1/identity-plan.json) | Keycloak 客户端、默认和可选 scope、换票受众及声明条件的核对计划，不自动修改身份系统 |
| [workbuddy.json](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/releases/phase2-readonly-v1/workbuddy.json) | 登录 scope、可转发工具和会话丢失后允许重试的子集 |
| [manifest.json](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/releases/phase2-readonly-v1/manifest.json) | 发布版本、冻结登记摘要和每份生成文件的 SHA-256 |

在仓库根目录使用 .NET 10、PowerShell 7、Node.js 24 和带 Kustomize 的 kubectl。已按契约指南准备依赖后，可执行以下离线检查。

```powershell
npm --prefix tools/GenericMcp.Catalog run verify
node tools/GenericMcp.Catalog/check-overlays.mjs
```

需要显式重建时，将 `MCP_CATALOG_OUTPUT` 设为上次采集证据的目录绝对路径，再执行以下命令。重建只写候选文件，审核仍须检查 Git 差异。禁止通过自动更新冻结摘要消除差异。

```powershell
npm --prefix tools/GenericMcp.Catalog run compile
node tools/GenericMcp.Catalog/check.mjs
node tools/GenericMcp.Catalog/check-overlays.mjs
```

普通核对会拒绝缺失、多余及内容漂移的文件。模板检查只运行 `kubectl kustomize`，验证挂载后的清单摘要、代理内容、JWKS 字符串替换、8445 端口、客户端证书要求和独立审批引用。它不会连接或修改集群。

## 三、一次请求如何授权

1. **入口校验。** 委托验证 Keycloak 令牌的活跃状态、签发方、受众、客户端、会话及 `generic.read`。核对绑定的 Supabase 账号、租户和会话代次。外部请求不得提供内部 `X-*` 头。
2. **能力交集。** 委托经 mTLS 调用 `POST /internal/capabilities`，携带已核验的 Supabase 用户令牌、对应 Supabase 主体、发布版本及候选范围。只接受请求中已有的工具和资源。超出候选范围、返回重复项或版本不符均视为查询失败。
3. **业务依赖。** `order__check_order` 要求 `generic.read`、`order.check`、`pilot=enabled` 同时成立，且用户可调用 `generic__get_orders`。网关检查业务 scope 和 pilot，委托检查全部条件。只向对应后端传递专属票据。
4. **目录处理。** 强制模式逐页过滤网关的 `tools/list` 结果。支持 JSON 和 SSE，保留请求 ID、分页游标、事件 ID 及协议通知。拒绝无法确认身份的响应、重复工具和非法消息。目录有大小与时间限制，普通 `tools/call` 响应继续流式转发。
5. **签发与兑换。** 密封票据记录策略摘要、直接调用或嵌套调用或发现类型、工具和资源上限。直接调用绑定原始参数指纹。订单核对仅允许把非空 UUID `orderId` 映射到目标的 `id`，不得附加参数。兑换时复核主体、工作负载、会话代次、实时权限和一次性消费。新权限不能扩大旧票的授权范围。
6. **数据面。** 强制模式将只读限制、主体、版本、获准范围和请求正文摘要放入 `X-Mcp-Context`，通过已固定委托证书指纹的内部 HTTPS 监听器发送。Generic 校验正文和授权上下文，仍按[统一授权规则](Generic-MCP-统一授权与列投影.md)检查工具、列和实时白名单。普通监听器不能绕过该检查。请求摘要只用于绑定正文，信任来自证书和经过认证的连接。

**两个身份来源分别处理。** 现有订单配置的 `role:authenticated` 检查 Supabase 主体唯一的已认证角色。Keycloak scope 由委托和网关校验，不从客户端自填头补充。额外的库存 scope 仍需独立审批与真实身份验证。业务 MCP 不取得用户的 Supabase 令牌。

## 四、隔离验证、审批和回退

1. 使用单独的候选环境。按现有部署流程替换示例域名、镜像、公开 JWKS 和证书，核对 Keycloak 配置、数据库与身份存储、外部访问所需的网络策略。路由文件由网关容器加载，不能将文件内的对象直接应用到集群。
2. 在候选命名空间提供 `catalog-verification` ConfigMap，键 `delegationCertificateSha256` 是委托客户端叶证书的 SHA-256 十六进制指纹。候选必须使用受信 CA。Generic 的 8445 端口只允许委托服务访问。
3. 先运行影子比对。查看 `mcp.delegation.policy.comparisons` 的 `stage` 和 `outcome`，区分 `issue`、`redeem` 与 `same`、`narrower`、`broader`、`unavailable`。追查每一条不一致和不可用记录，日志仅包含版本、阶段、结果和已登记工具标识。未开启指标导出时仍需收集差异警告日志。
4. 逐项验证基础用户、获批订单用户、撤销 pilot、收回表授权、缓存旧工具、换租户、签发后撤权、能力服务不可用和证书轮换。分别检查目录和调用，使用真实 Supabase 用户确认 RLS。记录覆盖的身份和请求数。没有样本不能据此认定差异为零。
5. 只有差异归零或逐项批准后，才能由独立审批流程提供 `catalog-approval` ConfigMap 中的 `delegationSha256`，其值必须与审查后的 `delegation.json` 摘要一致。编译器不创建审批记录。强制模式的 `GENERIC` 指向 `https://generic:8445/mcp`，原 8443 路径不能访问受控 MCP。
6. 单独验证强制模式的候选副本，排空旧请求后再切入口。出现目录异常、持续 503、错误放行或证书问题时停止切换。保留撤权、审计、业务数据和会话状态，确认上一版本仍符合当前限制后回退整组配置及镜像。跨策略的旧票据应拒绝并重新握手。

## 五、验收边界

本地测试使用真实 .NET 请求处理器、本机 TLS 证书与模拟外部依赖，覆盖直接与嵌套读取、权限收紧、比对故障、错误主体、重复兑换、正文替换及目录分页。另行执行两套 Kustomize 离线渲染和契约差异检查。

当前编译器只针对获批的 v1 只读登记。新增独立业务服务、全面移除订单特例、数据库级发布激活及撤权代次管理仍按后续步骤推进。现网流量比对、真实网关与身份系统联调、k3s 发布和回退演练尚未执行。
