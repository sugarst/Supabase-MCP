# BizSeed

服务 `serviceSeed`，作用域 `serviceSeed.check`。先读 SPEC.md、AGENTS.md 和 capabilities.lock.json。由受信初始化方核对能力锁中的列名、类型、工具输入、结果、授权及单次调用预算。合成字段 score 仅用于开发。业务团队日常只改已批准的领域规则。不要给模拟环境输入真实数据或凭据。

发布时由仓外审批方提供 MCP_APPROVED_CAPABILITY_SHA256，绑定 capabilities.lock.json 原始字节，禁止从待发布工作树自签。可观测默认关闭。开启时由部署方为目标服务提供 Telemetry__Enabled=true 和 OTEL_EXPORTER_OTLP_ENDPOINT。审计、认证和限流始终独立运行。使用 .NET 10 SDK，将环境变量 MCP_BUSINESS_FEED 设为已批准的包源地址或绝对目录。

```powershell
dotnet restore BizSeed.slnx
dotnet build BizSeed.slnx -c Release --no-restore -warnaserror
dotnet test BizSeed.slnx -c Release --no-build
dotnet publish BizSeed.Host/BizSeed.Host.csproj -c Release --no-restore -o publish -p:UseAppHost=false "-p:ApprovedCapabilitySha256=$env:MCP_APPROVED_CAPABILITY_SHA256"
Import-Module ./eng/McpPackages.psm1
Assert-McpConsumer 'BizSeed'
```

设置 MCP_CATALOG_OUTPUT 到仓外目录后运行测试可得到 serviceSeed.json。MCP 三个 NuGet 包必须精确为 2.5.0。核对受信发行清单和任务规范 1.2 后，首次审核并提交各项目 packages.lock.json，以后使用锁定还原。启用 GitHub 工作流时配置同名包源变量 MCP_BUSINESS_FEED。若有 Dockerfile，从仓根执行 `docker build -t serviceSeed .`，仅复制上述发布目录。

若生成了 development 目录，执行 `dotnet run --project development/BizSeed.LocalHost --launch-profile LocalMock`，使用控制台输出的回环 MCP 地址。用工具的 UUID 参数分别传入 11111111-1111-4111-8111-111111111111 和 22222222-2222-4222-8222-222222222222。生产 Host 由平台注入委托、审计和证书配置，不包含模拟启动入口。

模板回归测试可通过环境变量 `MCP_FIXTURE_SCORE_FIVE` 传入以本地工具名为键、分数 5 的预期结果为值的 JSON 对象。设置时需覆盖全部工具。边界调用不写入固定快照。首次登记时按真实业务替换示例，独立预期由受信测试方提供。
