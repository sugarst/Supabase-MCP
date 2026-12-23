# MRTR 写操作确认流程（已落地）

> 目标：写操作（`insert_` / `update_` / `delete_`）在真正执行前必须由用户逐次确认，且确认结果
> 与"这一次操作"强绑定（用户 + 工具 + 参数 + 租户），不能被篡改、重放或张冠李戴。
>
> 实现基于 MCP **MRTR（Multi Round-Trip Requests，协议 2026-07-28 起）**；本项目使用**显式路径**
> （工具抛出 `InputRequiredException` + 自签 HMAC 令牌），不依赖 SDK 的进程内挂起状态，适配无状态 HTTP 传输。

## 1. 适用对象

| 类型 | 是否经确认 | 说明 |
| --- | --- | --- |
| 读工具（`list_` / `get_` / `count_` / `export_..._csv`） | 否 | 只读，走 `Features:Crud:Read` |
| 写工具（`insert_` / `update_` / `delete_`） | **是（每次）** | 需启用扩展和写入、数据库 RLS、白名单 `allow_write=true`、已生成写工具、客户端支持 MRTR 且调用方没有只读限制 |

任意一项不满足都会在执行前被拒绝，**不会静默放行**。

## 2. 三轮交互

```text
[第一轮] Agent → MCP：tools/call delete_orders { id }
  工具校验 Features:Crud:Write、allow_write、参数 → 不执行任何写操作
  抛 InputRequiredException：
    requestState = <HMAC 令牌：uid + tool + 参数哈希 + tenant + exp + nonce>
    inputRequests = { "confirm": elicitation/create 表单（message + boolean confirm，默认不勾选） }

[第二轮] 客户端 → 用户：弹出确认表单 → 用户确认 / 取消

[第三轮] 客户端 → MCP：重发同一个 tools/call delete_orders { id }
  params.requestState = 第一轮令牌
  params.inputResponses = { "confirm": { "action": "accept", "content": { "confirm": true } } }
  服务端：
    1) 读取 confirm 对应的确认结果，仅接受 accept 和显式布尔值 true
    2) 校验令牌：签名、过期、uid/tool/租户/参数哈希全部一致
    3) 消费已验证的 nonce，包括用户取消的请求。未确认则终止
    4) 经 ToolGuard 执行写操作：限流 + 审计（含 ConfirmationId）+ 用户 JWT 透传（RLS 生效）
```

## 3. 协议与客户端要求

- **协议版本**：MRTR 自 MCP `2026-07-28` 起提供。该版本是**无状态协议**：不需要 `initialize`，
  通过 `server/discover` 或在每个请求的 `params._meta` 中携带：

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

## 4. 令牌设计

- 格式：`base64url(payload).base64url(HMAC-SHA256(secret, base64url(payload)))`
- payload：`{ Uid, Tool, Ph, Tid, Exp, Nonce }`
  - `Uid` 用户 ID、`Tool` 工具名、`Ph` 参数 JSON 的 SHA-256（十六进制）、`Tid` 租户 ID（可空）、
    `Exp` 过期时间（Unix 秒）、`Nonce` 16 字节随机数
- 校验顺序：格式 → 签名（`CryptographicOperations.FixedTimeEquals`）→ 解析 → 过期 → 用户 → 工具 →
  租户 → 参数哈希 → nonce 一次性消费
- 参数摘要绑定原始签发方、主体和按生成顺序排列的参数。Core 0.3.0 的守卫不采集参数。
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

- `Secret` 缺失/短于 32 字符、`TtlSeconds` 越界 → 启动 fail-fast
- 按[统一部署说明](../deploy/k3s/README.md)安装 006、007 和 009。writer 可新增和更新，删除须 admin。两轮请求均检查当前授权，撤权后旧确认不能继续写入。
- `mcp_exposed_tables.allow_write` 默认 `false`；为 `false` 时运行期写工具也会拒绝（可即时收紧）

## 6. 审计

- Core 0.3.0 将确认流水转为 SHA-256 摘要。日志仅记录工具、成功标记、阶段、调用 ID、trace、耗时及是否带确认。错误用类别表示，排除异常原文。
- 可选持久化审计下，确认通过后先写 intent，再消费 nonce 并发起业务操作。无法记录意图时拒绝执行。用户取消和确认校验未通过时不产生写意图。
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
- 手工契约（与测试同构）：

```bash
META='"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{"elicitation":{"form":{}}},"io.modelcontextprotocol/clientInfo":{"name":"curl","version":"1"}}'

# 首轮 → result.resultType = input_required，取 result.requestState
curl -s -X POST http://localhost:5180/mcp -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' -H "Authorization: Bearer $TOKEN" \
  -d "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"delete_orders\",\"arguments\":{\"id\":\"11111111-1111-1111-1111-111111111111\"},$META}}"

# 重试：带 requestState（占位符 S）与用户确认 → 执行并返回结果
curl -s -X POST http://localhost:5180/mcp -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' -H "Authorization: Bearer $TOKEN" \
  -d "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"delete_orders\",\"arguments\":{\"id\":\"11111111-1111-1111-1111-111111111111\"},\"requestState\":\"S\",\"inputResponses\":{\"confirm\":{\"action\":\"accept\",\"content\":{\"confirm\":true}}},$META}}"
```

## 9. 已知边界

- MRTR 属 2026-07-28 新协议，Claude Desktop / Cursor 等客户端支持情况需联调确认；不支持时写工具会明确拒绝，读工具不受影响
- MRTR 由 Host 执行。009 为订单增加限制性策略，要求专用 PostgREST 登录身份和对应角色。用同一用户令牌直连共享 REST 写订单会被拒绝。专用 PostgREST 仅在 Pod 内提供数据端口，客户端须可信并真实展示确认表单。
- WorkBuddy 5.13.2 原生请求未完成 MRTR，已验证请求被拒绝。验收使用的临时适配器不随生产服务部署。见[桌面端验收](第一阶段-配置与验收.md#桌面端验收)。
- 确认按"一次调用"生效；客户端超时重试同一请求会被视为重放而拒绝（at-most-once 语义），需重新发起确认
