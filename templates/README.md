# GenericMcp.Business.Templates

面向 .NET 10 的独立只读业务 MCP 项目模板。业务仓只引用受信 NuGet 包。

## 业务团队的交付边界

可用任意 AI 编程工具或人工实现业务规则。先读取生成仓的 `AGENTS.md`、`SPEC.md`、`capabilities.lock.json` 和平台提供的任务单。只交付任务允许的规则改动和验证结果。工具无法运行验证时标记 `PATCH_ONLY`，需要新数据、权限或能力时标记 `BLOCKED`。由受信作业核验锁、测试和镜像摘要。AI 无需集群、底座凭据或发布权限。

以 Deployment 为独立更新单位。每个可单独发布的领域用一个 `mcpbiz` 仓。两个工具共享版本时可以用 `mcpbiz-dual`，它们随同一宿主发布。需要同一领域内分开更新时，按已批准的两个槽位分别使用 `mcpbiz-isolated`。隔离槽位采用 Recreate，更新期间该槽位可能短暂不可用。

首次接入由平台审核工具、数据范围、权限和容量，登记后由内部 MCP 网关聚合。客户端只配置公开的 `/mcp`。后续纯规则修复按[业务镜像独立发布流程](../deploy/k3s/overlays/README.md)操作，业务仓不维护平台路由、认证或数据库。

## 从包创建业务仓

使用 .NET 10 SDK 和 PowerShell 7。先核对平台交付的包版本及摘要。在空工作目录准备 `feed/`，包含模板和对应的 GenericMcp 依赖。其他依赖默认从 NuGet.org 还原。预览包建议使用独立缓存，避免同版本历史构建混入。

```powershell
$env:MCP_BUSINESS_FEED = (Resolve-Path ./feed).Path
$env:NUGET_PACKAGES = Join-Path $PWD 'consumer-cache'
dotnet new install "$env:MCP_BUSINESS_FEED/GenericMcp.Business.Templates.1.0.0-preview.3.nupkg"
dotnet new mcpbiz -n Approval --service orderaudit --tool check_order --target get_orders --key orderId
Set-Location Approval
dotnet restore Approval.slnx
dotnet build Approval.slnx -c Release --no-restore -warnaserror
dotnet test Approval.slnx -c Release --no-build
dotnet run --project development/Approval.LocalHost --launch-profile LocalMock
```

将本地客户端连接到控制台打印的回环地址。调用本地工具 `check_order`，参数为 `{"orderId":"11111111-1111-4111-8111-111111111111"}`。示例使用合成 `score` 字段，预期返回 `eligible`。首次接入时请按获批数据投影替换规则、处理器、测试和契约，不能把合成字段当作真实订单字段。生产入口仅发布 `Approval.Host`，需由平台配置委托、审计和凭据。

| 命令 | 适用场景 |
|---|---|
| `dotnet new mcpbiz -n Demo --service demo` | 最简单工具仓，默认 `recordId → get_demo_records(id)` 仅供本地演练 |
| `dotnet new mcpbiz-dual -n Pair --service pair --tool1 check_order --key1 orderId --target1 get_orders --tool2 rate_item --key2 itemId --target2 get_stock_items` | 一个共享宿主、两个独立领域程序集，规则任务采用 1.2 |
| `dotnet new mcpbiz-isolated -n Route --logical-service depot --slot 1 --tool order_route --key orderId --target get_orders` | 一个独立工具仓。另一仓使用槽位 2，各自唯一的 .slnx 和包锁 |

新模板支持 `--local-dev false`、`--docker false` 和 `--ci github`。首次还原后审核提交每个项目的 packages.lock.json，此后使用 `--locked-mode`。变更已有业务时保留原仓和批准基线，不能用模板强制覆盖。外部任务验证工具 `mcpbiz verify` 由独立的 GenericMcp.Business.Cli 包提供。

## 版本与构建

所有 GenericMcp.Business 包使用 1.0.0-preview.3，Core 使用 0.5.0。三种模板使用任务规范 1.2。ModelContextProtocol、ModelContextProtocol.AspNetCore 和 ModelContextProtocol.Core 均精确锁定 `[2.5.0]`。受审版本和 SHA-512 见 [发行清单](tests/Release.json)。生成仓发布后运行 `Import-Module ./eng/McpPackages.psm1` 和 `Assert-McpConsumer Approval`（把 Approval 换成项目名）。

在独立的 templates 目录内即可打包。打包项目只读取本目录。测试另需提供主机包锁与仅含当前一套自有包的已核验包源。

```powershell
dotnet restore GenericMcp.Business.Templates.slnx --locked-mode
dotnet pack GenericMcp.Business.Templates.csproj -c Release --no-restore -o ../feed
./tests/Test-Templates.ps1 -Feed ../feed -HostLock ../src/GenericMcp.Host/packages.lock.json
```

源代码中的 common、read 为共享文件层，打包后展开到每个模板根。安装测试必须使用生成的 nupkg，直接安装源码子目录会缺文件。
