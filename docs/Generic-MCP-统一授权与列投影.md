# Generic MCP 统一授权与列投影

> 本文记录当时的设计或验收结果。已退役的源码链接固定到清理前的提交。新安装和验证请使用[当前架构方案](Generic-MCP-全新架构与历史兼容清理技术方案.md)和[部署指南](../deploy/k3s/README.md)。

这是[业务解耦方案](Generic-MCP-业务解耦与统一工具登记授权技术方案.md)的第 2 步。**目录展示、直接调用、表权限和内部能力查询都使用 Generic Host 的同一套判定。** 用户重新调用缓存的工具名时，服务会重新验证权限。实际数据仍由持有用户令牌的 PostgREST 和数据库 RLS 决定。

## 1. 两种配置的边界

| 运行配置 | 表与工具范围 | 使用场景 |
| --- | --- | --- |
| 沿用现有配置，不设 `Catalog:File` | 发现工具按实时白名单返回对象。已生成表的列受编译时投影限制，行工具按生成方法、功能开关和白名单登记。扩展工具继续检查角色 | 保持现有订单版本的兼容性 |
| 设置 `Catalog:File` | 只允许清单中的资源、列和读取操作。所有所需 scope 都要满足。只读清单关闭 SQL、写入、回执及其他扩展入口 | 新增表的受控读取环境，可选内部能力查询 |

[8 个工具的冻结登记](https://github.com/sugarst/Supabase-MCP/blob/09ec4fa79c352092597bdab890809e96d0561cb3/catalog/phase2-readonly.json)用于跨组件差异检查。[库存只读资源清单](../catalog/stock-items.example.json)供生成器和 Generic Host 使用。两个文件用途不同。库存示例仅含库存表，不能直接拿它替换现有订单环境的配置。当前 k3s 模板、委托名单和 WorkBuddy 目录均未切换。

## 2. 新表接入

1. 按[新增暴露表 SOP](SOP-新增暴露表.md)在隔离数据库中创建 `public.stock_items`，开启 RLS，配置表白名单、列级 SELECT、角色、属主和租户策略。内省账号须能看到获批列。额外准备 `private_note` 作为不可公开字段。审核表和列注释，避免其中包含敏感值。
2. 审批列顺序、元数据权限、各操作权限及唯一的 `releaseId`。表名和列名使用简单标识符，最长 63 个 ASCII 字符。清单不接受 SQL 表达式、重复字段、空 scope 列表或写操作。主键列要完整，`row.get` 要求单列主键。
3. 在仓库根目录运行生成器。先将 `MCP_SCHEMA_CONNECTION_STRING` 注入当前进程，使用只读内省连接。示例输出到独立目录，避免全量生成清理其他表的旧文件。

```powershell
dotnet run --project tools/GenericMcp.Generator -- --catalog catalog/stock-items.example.json --table stock_items --output artifacts/stock-preview
```

4. 审核生成的模型和方法，确认过滤参数、CSV 表头及 PostgREST 的 `select` 都只含批准列。正式构建时将输出目录改为 `src/GenericMcp.Tools/Generated`，审查差异后构建 Host。多表环境要用同一发布清单重新生成所有受控表。增量模式保留其他文件，全量模式会移除带生成器标记的过期产物。
5. 将同一份清单只读挂载到 Host，通过 `Catalog__File` 指定文件绝对路径。清单在启动时加载。生成物记录了所需发布版本，漏挂、版本错误、列顺序不同、操作无法对应到编译方法都会阻止启动。修改授权需重新发布并重启，不能重复使用已审批的版本号。
6. 验证实际身份来源能提供所需 scope。当前版本读取 Host 已验证主体的 `scope` 或 `scp`，用户参数、附加 HTTP 头和 `user_metadata` 不能增加权限。当前委托转发的 Supabase 令牌未必包含原 Keycloak scope。第 3 步候选包仅覆盖已冻结的订单读取，库存权限需另行配置及验证。

| 已验证的权限 | 库存示例行为 |
| --- | --- |
| 缺少 `generic.read` 或 `inventory.read` | 仍可调用三个发现工具，库存表不会出现在结果中，结构查询返回 `null`，库存行工具不可用 |
| 同时有以上两项 | 可看结构，调用 `get_stock_items`、`list_stock_items`、`count_stock_items` |
| 另有 `inventory.export`，且开启 CSV | 额外允许 `export_stock_items_csv`，导出仅包含 `id,sku,available` |

`metadataScopes` 控制可发现性，`operations` 分别控制读取动作，`views` 把视图名映射到所需 scope 数组。可单独允许看结构。没有登记的操作不会注册。关闭 `Features:Crud:Read` 或 `Features:ExportCsv` 会进一步缩小集合。

本地组合测试另将订单表与库存表同时登记，订单读取仅要求 `generic.read`。有订单权限但缺少库存读取权限的身份看到 7 个 Generic 工具，即使另有库存导出权限也不能读库存。增加库存读取后看到 10 个，再获批导出后看到 11 个。测试逐项比较目录、调用判定、表权限和内部能力响应。统计仅包含 Generic 工具，外部 Order 核对工具单独计算。

## 3. 运行时如何判定

[生成器](../tools/GenericMcp.Generator/TableToolsEmitter.cs)为表写入资源、投影、单列主键和发布版本，为方法标记操作。[ToolCatalog](../src/GenericMcp.Host/ToolCatalog.cs)在创建 SDK 工具时同步登记这些信息。[CatalogAuthorization](../src/GenericMcp.Host/CatalogAuthorization.cs)按 HTTP 请求解析授权，不跨请求缓存肯定结果。

| 检查点 | 行为 |
| --- | --- |
| `tools/list` | 仅展示已注册且当前允许的工具。实时表白名单、RLS 开关和可见结构发生变化时重新计算 |
| `tools/call` | 两种 Extended 设置都检查登记和授权。未登记工具、未声明参数和已撤权的旧名称均拒绝。生成方法在访问数据前再次检查表是否暴露 |
| `list_tables`、`describe_table`、`list_views` | 限制对象、列及列数。编译后新增列不会自动公开，撤销投影中的列或更换已登记的单列主键将使对应表不可用 |
| `Permissions` | `TableAllowWrite` 反映表配置。四项 `Can*` 来自实际获准操作。`CanRead` 表示至少一项读取获准，不能据此推断可导出或能读取任意行 |
| 兼容模式的扩展角色 | Reader 仅有基础权限。实时验证签发方和主体后查询额外角色。Writer 可在可写表上新增、修改，删除要求 Admin，仍需写入开关、确认和数据库策略 |

## 4. 委托服务的内部能力查询

该接口默认关闭。启用时需要加载只读清单，给 Kestrel 配置独立的 HTTPS 监听器、受信客户端 CA 和服务端证书。只允许委托服务直连该端口，禁止映射到外部路由。若为 Kestrel 显式配置端点，必须同时保留原有 MCP 及审计监听器。示例仅展示新增项，证书和指纹由部署环境提供。

```text
Catalog__File=/etc/mcp/stock-items.json
Catalog__CapabilitiesPort=8445
Catalog__DelegationCertificateSha256=<委托客户端叶证书的64位十六进制SHA256指纹>
Kestrel__Endpoints__Capabilities__Url=https://0.0.0.0:8445
Kestrel__Endpoints__Capabilities__ClientCertificateMode=RequireCertificate
Kestrel__Endpoints__Capabilities__Certificate__Path=/run/tls/tls.crt
Kestrel__Endpoints__Capabilities__Certificate__KeyPath=/run/tls/tls.key
```

在专用端口调用 `POST /internal/capabilities`。请求需提供委托客户端证书、当前用户的 `Authorization: Bearer`、`Content-Type: application/json` 和 1 至 32768 字节的 `Content-Length`。委托只能缩小范围，不能授予用户额外的权限。示例中的主体要替换为已验证用户的 `sub`。

```json
{
  "releaseId": "stock-example-v1",
  "subject": "<用户 sub>",
  "kind": "direct",
  "readOnly": true,
  "tools": ["generic__list_stock_items", "generic__export_stock_items_csv"],
  "resources": ["public.stock_items"]
}
```

用户有基础读取和库存读取权限，缺少导出权限时，响应为

```json
{
  "releaseId": "stock-example-v1",
  "tools": ["generic__list_stock_items"],
  "resources": ["public.stock_items"]
}
```

- `kind=direct` 允许查询直接读取的候选集合。`kind=nested` 只接受一个 `row.get` 工具和其对应的唯一资源。两种方式都要求 `readOnly=true`。查询结果仅描述当前权限，不能作为后续调用凭据。
- 公共 MCP 端口不提供此接口。证书握手失败、指纹不匹配、身份不符、过期版本、重复或未知标识均无法获得能力集合。非法 JSON 返回 400，缺失用户令牌返回 401，权限不符返回 403，查询依赖不可用返回 503。响应禁止缓存，审计不记录令牌或业务行。
- 证书更新时同步替换受信证书和指纹并重启。第 3 步的[委托联动候选版本](Generic-MCP-委托服务与网关联动.md)已接入能力查询和受限调用。只有强制模式才会通过专用端口同时接收绑定请求正文的 `/mcp` 调用。

## 5. 验证和回退

```powershell
dotnet test tests/GenericMcp.Tests -c Release --filter FullyQualifiedName~ReadOnlyHttpIntegrationTests
```

[库存和 mTLS 测试](../tests/GenericMcp.Tests/CatalogAuthorizationTests.cs)使用合成表结构、测试身份、本机 Kestrel 和临时测试证书。测试逐字比较生成器与编译样例，通过真实 Supabase SDK 检查发出的四类请求，PostgREST 由内存处理器模拟。另按[冻结契约验收指南](Generic-MCP-只读工具契约与差异检查.md)核对两个模式下的实际操作、资源和原有八个契约。

上线前还要在隔离数据库验证不同用户、租户、RLS、列授权和真实令牌，并在 k3s 核验端口隔离及证书链。撤权时先收紧数据库白名单和列授权，确认缓存调用被拒绝。回退时恢复上一组匹配的镜像和清单，保留当前撤权与审计记录，禁止仅移除清单来恢复服务。
