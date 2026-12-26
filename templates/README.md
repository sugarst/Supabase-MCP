# GenericMcp.Business.Templates

面向 .NET 10 的独立只读业务 MCP 项目模板。业务仓只引用受信 NuGet 包。

## 从包创建业务仓

使用 .NET 10 SDK 和 PowerShell 7。先核对平台交付的包版本及摘要。在空工作目录准备 `feed/`，包含模板和对应的 GenericMcp 依赖。其他依赖默认从 NuGet.org 还原。预览包建议使用独立缓存，避免同版本历史构建混入。

```powershell
$env:MCP_BUSINESS_FEED = (Resolve-Path ./feed).Path
$env:NUGET_PACKAGES = Join-Path $PWD 'consumer-cache'
dotnet new install "$env:MCP_BUSINESS_FEED/GenericMcp.Business.Templates.1.0.0-preview.2.nupkg"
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
| `dotnet new mcpbiz-dual -n Pair --service pair --tool1 check_order --key1 orderId --target1 get_orders --tool2 rate_item --key2 itemId --target2 get_stock_items` | 一个共享宿主、两个独立领域程序集，规则任务采用 1.1 |
| `dotnet new mcpbiz-isolated -n Route --logical-service depot --slot 1 --tool order_route --key orderId --target get_orders` | 一个独立工具仓。另一仓使用槽位 2，各自唯一的 .slnx 和包锁 |
| `dotnet new genericmcp-business -n Warehouse --service warehouse` | 原库存演练，保留原命令、工具与规则边界 |

新模板支持 `--local-dev false`、`--docker false` 和 `--ci github`。首次还原后审核提交每个项目的 packages.lock.json，此后使用 `--locked-mode`。变更已有业务时保留原仓和批准基线，不能用模板强制覆盖。外部任务验证工具 `mcpbiz verify` 由独立的 GenericMcp.Business.Cli 包提供。

## 版本与构建

SDK、Contracts、Client、Analyzers、Testing 为 1.0.0-preview.1，Core 为 0.4.0。单工具和独立工具 Hosting 为 1.0.0-preview.1，双工具 Hosting 和 CLI 为 1.0.0-preview.2。MCP AspNetCore、主包与 Core 均为 2.5.0。平台升级时同步更新版本并运行下方对照测试。

在独立的 templates 目录内即可打包。打包项目只读取本目录。测试另需提供主机包锁与包含两个 Hosting 版本的已核验包源。

```powershell
dotnet restore GenericMcp.Business.Templates.slnx --locked-mode
dotnet pack GenericMcp.Business.Templates.csproj -c Release --no-restore -o ../feed
./tests/Test-Templates.ps1 -Feed ../feed -HostLock ../src/GenericMcp.Host/packages.lock.json
```

源代码中的 common、read 为共享文件层，打包后展开到每个模板根。安装测试必须使用生成的 nupkg，直接安装源码子目录会缺文件。
