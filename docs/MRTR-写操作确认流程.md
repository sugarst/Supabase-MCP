# MRTR 写操作确认流程（已落地）

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

> 目标：写操作（`insert_` / `update_` / `delete_`）在真正执行前必须由用户逐次确认，且确认结果
> 与"这一次操作"强绑定（用户 + 工具 + 参数 + 租户），不能被篡改、重放或张冠李戴。
>
> 实现基于 MCP **MRTR（Multi Round-Trip Requests，协议 2026-07-28 起）**；本项目使用**显式路径**
> （工具抛出 `InputRequiredException` + 自签 HMAC 令牌），不依赖 SDK 的进程内挂起状态，适配无状态 HTTP 传输。

## 1. 适用对象

| 类型 | 是否经确认 | 说明 |
| --- | --- | --- |
| 读工具（`list_` / `get_` / `count_` / `export_..._csv`） | 否 | 按表读取由 `Features:Crud:Read` 控制，按表导出另需 `Features:ExportCsv` |
| 写工具（`insert_` / `update_` / `delete_`） | **是（每次）** | 需启用扩展和写入、数据库 RLS、白名单 `allow_write=true`、已生成写工具、编译并启用获批适配器、持久审计、客户端支持 MRTR 且调用方没有只读限制 |

任意一项不满足都会在执行前被拒绝，**不会静默放行**。

## 2. 两次工具调用与一次用户确认

1. 客户端调用写工具。Host 检查工具角色、写开关、协议与表授权，扩展模式将首轮校验记为 `<工具名>.confirm`。返回 `input_required`、`requestState` 和默认未勾选的确认表单。此时没有业务写入。
2. 客户端展示表名、操作和参数，用户明确同意或取消。不得替用户默认选择同意。
3. 客户端再次调用同一工具，保持参数不变，原样传回 `params.requestState`，并在 `params.inputResponses.confirm` 中提交用户的实际决定。确认要求 `action=accept` 且 `content.confirm` 为布尔值 `true`。
4. [WriteToolExecutor](../src/GenericMcp.Tools/WriteToolExecutor.cs) 重新检查权限与白名单，校验令牌绑定并在进程内消费 nonce。随后 [ToolGuard](../src/GenericMcp.Core/ToolGuard.cs) 限流。只有用户已确认且启用持久审计时，才先写入 intent。
5. 确认通过后只调用获批适配器。订单扩展在同一事务中消费 nonce、执行写入、记录回执。有效但取消的请求只调用 `mcp_consume_confirmation` 并终止。意图和结果审计独立提交。失败不会自动转用普通 DML。

## 3. 协议与客户端要求

### 直连 Generic Host

[第一阶段客户端](../tests/phase1/client.mjs) 的写测试直接向 `/mcp` 提交 `tools/call`。不依赖初始化会话，在 `params._meta` 中携带以下字段。

```json
{
  "io.modelcontextprotocol/protocolVersion": "2026-07-28",
  "io.modelcontextprotocol/clientCapabilities": { "elicitation": { "form": {} } },
  "io.modelcontextprotocol/clientInfo": { "name": "my-client", "version": "1.0" }
}
```

- **旧协议或不支持 MRTR 的客户端** 会在写入前被拒绝。
- 确认表单是 **form elicitation**：客户端需展示 `message` 与 `confirm` 布尔项；`action=accept` 且
  `content.confirm=true` 才算确认（`confirm=false` / `decline` / `cancel` 均视为取消）。

### 第二阶段隔离网关（历史验证）

当前聚合入口只读。直接写入只在显式配置的隔离夹具中验证，见 [MRTR 及审计测试](../tests/GenericMcp.Tests/WriteToolExecutorTests.cs)和[聚合写入拒绝测试](../tests/GenericMcp.Delegation.Tests/HttpContractTests.cs)。以下为旧网关测试记录，不能用作当前启用写入的操作步骤。

默认只读。[隔离验收](第二阶段增强-k3s隔离验证与交付.md)中的 `write-suite` 才追加写工具到精确的路由白名单并启用委托写开关。要求入口身份同时满足 `generic.read`、`generic.write`、`pilot=enabled`、`writer=enabled`，还须通过数据面的角色与 RLS。仅有写 scope 不足以获取写权限。

[网关协议测试](https://github.com/sugarst/Supabase-MCP/blob/2b3030bfea751f849765dcb482fede4c44d34b9c/tests/p1/write.mjs) 先用 SDK 建立网关会话，再向 `/pilot/mcp` 发送两轮请求。保留前述元数据和当前用户的 Bearer，另带以下请求头。工具名前缀和请求体必须一致。

```http
Mcp-Session-Id: <当前网关会话>
Mcp-Protocol-Version: 2026-07-28
Mcp-Method: tools/call
Mcp-Name: generic__insert_orders
```

Agent Router 1.3.0 在本项目的无会话写测试中返回 `400 missing session ID`。确认时可重建授权会话，但必须保持原主体、工具名、参数和有效确认状态。适配器还会对每次入口与兑换请求的参数、确认状态和响应进行比对。验收证据见 [P1](第二阶段-P1工程治理与隔离验收.md#写操作验证)。

## 4. 令牌设计

- 格式：`base64url(payload).base64url(HMAC-SHA256(secret, base64url(payload)))`
- payload：`{ Uid, Tool, Ph, Tid, Exp, Nonce }`
  - `Uid` 用户 ID、`Tool` 工具名、`Ph` 参数 JSON 的 SHA-256（十六进制）、`Tid` 租户 ID（可空）、
    `Exp` 过期时间（Unix 秒）、`Nonce` 16 字节随机数
- 校验顺序：格式 → 签名（`CryptographicOperations.FixedTimeEquals`）→ 解析 → 过期 → 用户 → 工具 →
  租户 → 参数哈希 → nonce 一次性消费
- 参数摘要绑定签发方、主体、表、适配器、策略版本、按生成顺序排列的参数和可选行版本。Core 守卫不采集参数。
- **一次性消费** 由进程内缓存和数据库联合执行。扩展 Host 在写入前以当前用户调用 `mcp_consume_confirmation`，主键冲突时拒绝执行。清理窗口为 30 分钟，长于最长 15 分钟的确认有效期。所有副本使用同一个确认密钥和数据库。

## 5. 配置（`Confirmation` 配置节）

```jsonc
{
  "Features": { "Extended": true, "Crud": { "Write": true } },
  "Confirmation": {
    "Secret": "<至少 32 字符的随机密钥；生产用环境变量 Confirmation__Secret 覆盖>",
    "TtlSeconds": 180            // 30–900，默认 180
  }
}
```

- 仅在 `Features:Extended` 和 `Features:Crud:Write` 同时启用时执行启动校验。`Secret` 缺失/短于 32 字符、`TtlSeconds` 越界 → 启动 fail-fast
- 按[统一部署说明](../deploy/k3s/README.md)安装 006、007 和 009。writer 可新增和更新，删除须 admin。两轮请求均检查当前授权，撤权后旧确认不能继续写入。
- `mcp_exposed_tables.allow_write` 默认 `false`；为 `false` 时运行期写工具也会拒绝（可即时收紧）

## 6. 审计

- Core 0.3.0 将确认流水转为 SHA-256 摘要。日志仅记录工具、成功标记、阶段、调用 ID、trace、耗时及是否带确认。错误用类别表示，排除异常原文。
- 可选持久化审计下，确认通过且进程内校验完成后先写 intent，再消费数据库共享 nonce 并发起业务操作。无法记录意图时拒绝执行。用户取消和确认校验未通过时不产生写意图。
- 已确认路径内抛错按 outcome_unknown 保守处理，可能包括重放被拒绝。成功后写结果失败时保持业务成功，按未闭合意图对账。见[隔离验收](第二阶段-隔离原型与验收.md)。

## 7. 数据面写操作

- `IPostgrestTableGateway` 提供 `InsertAsync` / `UpdateAsync` / `DeleteAsync`，Host 实现走
  `Supabase.Postgrest`（`client.From<T>()`，用户 JWT 透传，RLS 生效）
- 模型的 `Column` 标记使用 `JsonIgnoreCondition.WhenWritingNull`，省略未提供的字段并保留显式的零值。更新时忽略主键列。目前不支持把字段显式设置成 SQL NULL。
- `update_{table}` / `delete_{table}` 只对**单列主键**表生成；`update` 至少提供一个非主键字段
- 写工具也受 `ToolGuard` 限流（`rateLimited: true`）与 RLS 约束；表未开启写策略时会被数据库拒绝

## 8. 验证方式

- 单测：`ConfirmationServiceTests`（签名/绑定/过期/重放/畸形令牌）、`WriteToolExecutorTests`
  （首轮 input_required、不支持 MRTR 拒绝、取消、参数篡改、换用户/工具、过期、功能与表开关）
- 集成：`MrtrHttpIntegrationTests` 启动真实 Kestrel + 无状态 HTTP，按 2026-07-28 协议走通
  `delete_orders` 的"确认 → 执行 → 重放拒绝"完整闭环
- 手工直连示例（仅在一次性测试库使用已授权 admin 和本人合成订单）。前后两次均替换示例 ID，第二次只能在用户明确同意后用首轮返回的值替换 S：

```bash
META='"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{"elicitation":{"form":{}}},"io.modelcontextprotocol/clientInfo":{"name":"curl","version":"1"}}'

# 首轮 → result.resultType = input_required，取 result.requestState
curl -s -X POST http://localhost:5180/mcp -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' -H "Authorization: Bearer $TOKEN" \
  -d "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"delete_orders\",\"arguments\":{\"id\":\"11111111-1111-1111-1111-111111111111\"},$META}}"

# 第二轮调用携带 requestState（占位符 S）与用户确认，执行后返回结果
curl -s -X POST http://localhost:5180/mcp -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' -H "Authorization: Bearer $TOKEN" \
  -d "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"delete_orders\",\"arguments\":{\"id\":\"11111111-1111-1111-1111-111111111111\"},\"requestState\":\"S\",\"inputResponses\":{\"confirm\":{\"action\":\"accept\",\"content\":{\"confirm\":true}}},$META}}"
```

## 9. 可选的原子写入和操作回执

默认只读。已有 009、010 和订单写入基础迁移的环境，在单独审批后先应用 [016](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/optional/016_atomic_order_writes.sql)，再应用 [019](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/docs/migrations/optional/019_order_receipt.sql)。第二阶段还需完成[身份和审计迁移](第二阶段增强-k3s隔离验证与交付.md)。需要持久审计、确认密钥、表级允许写、工具 RBAC、`Features__Crud__Write`、`Features__WriteAdapter=orders-v1` 和递增的 `Features__WritePolicyVersion`。新装及旧开关迁移见[写入扩展指南](Generic-MCP-数据库基线与写入扩展.md)。通过网关访问时还需 `ENABLE_MRTR`、工具目录与授权规则、试点写入身份和 `generic.write`。普通读者不能查询回执。

1. 在第一轮确认文本中取得 64 位大写十六进制操作号并保留到对账结束。它由本次确认的 nonce 派生，不能替代签名状态或用户确认。
2. 确认消费、数据变更和回执写入在同一事务内。更新和删除还会核对第一轮看到的行版本。取消、参数变更、版本冲突或重放可能导致本次请求失败。
3. 提交后丢失响应时，用原账号调用 `generic__get_order_operation`，传入 `operationId`。独立 Host 工具名不带 `generic__`。回执仅匹配原签发者、主体和租户，需当前写权限。`committed` 表示已提交，返回工具、订单 ID、提交时间和操作号。`unknown` 或无权限时不能推断未提交，保留操作号，由受权人员关联 `order_operations.operation_id` 与 `audit_events.confirmation_ref`，再用 `call_id` 查结果。
4. 禁止自动重发。新确认有新的操作号，跨确认的业务幂等由业务方定义。回退时收紧网关、委托、Host 和表权限，移除确认密钥，保留回执与审计。

[隔离验收](第二阶段增强-功能闭环验收.md)覆盖操作号查询、两轮间撤权及丢弃响应体后的对账。

## 10. 已知边界

- MRTR 属 2026-07-28 新协议，Claude Desktop / Cursor 等客户端支持情况需联调确认；不支持时写工具会明确拒绝，读工具不受影响
- MRTR 由 Host 执行。009 为订单增加限制性策略，要求专用 PostgREST 登录身份和对应角色。用同一用户令牌直连共享 REST 写订单会被拒绝。专用 PostgREST 仅在 Pod 内提供数据端口，客户端须可信并真实展示确认表单。
- WorkBuddy 5.13.2 原生请求未完成 MRTR，已验证请求被拒绝。验收使用的临时适配器不随生产服务部署。见[桌面端验收](第一阶段-配置与验收.md#桌面端验收)。
- 一次性确认防止同一 nonce 重放，不能保证客户端超时即未写入。结果未知时先核对订单、确认流水与审计记录。不要自动重试或直接申请新确认。
