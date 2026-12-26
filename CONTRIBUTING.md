# 参与贡献

欢迎提交可复现的问题、文档修订和小范围 PR。安全问题请走[私下报告流程](SECURITY.md)。请只贡献有权提交的内容。除非事先明确说明并另行协商，提交供项目合入的贡献按 [Apache-2.0](LICENSE) 提供。引入第三方代码时附来源、版本、原始声明和许可。

## 开发与验证

1. 从 main 创建分支。使用 [global.json](global.json) 选定的稳定版 .NET 10 SDK（10.0.405 或更高的 10.0 功能带），在仓库根目录执行 `dotnet restore GenericMcp.slnx --locked-mode` 和 `dotnet test GenericMcp.slnx -c Release --no-restore`。依赖变更同时审查中央版本和锁文件。
2. 涉及 Core、Order 或网关时按[独立解决方案构建](docs/第二阶段-隔离原型与验收.md#4-在本机复现)测试两套解决方案。新增表按 [SOP](docs/SOP-新增暴露表.md) 修改生成器并重新生成。数据库变更使用增量 SQL，说明权限、回退和对既有数据的影响。
3. 权限相关修改要覆盖跨用户、跨租户、撤权和缓存工具直调。写入还需覆盖取消、重放及结果不确定。仅使用合成数据和隔离环境。[临时 k3s](docs/第二阶段-P1工程治理与隔离验收.md)需要本机 Docker 特权节点，不在共享运行器执行不受信任的 PR。
4. 文档站使用 Node 24。运行 `npm --prefix site ci` 和 `npm --prefix site test`。涉及部署脚本时再运行 `python -m unittest discover -s tests/governance`。依赖变化时按[第三方审查](THIRD_PARTY_NOTICES.md)更新清单。

## 持续集成

向 main 推送或提交 PR 时，GitHub Actions 自动执行三项检查。也可从 Actions 页面手动运行。

- `verify` 在 Ubuntu 上锁定还原并测试主解决方案及两个独立业务示例，使用本次打包的 Core，对照 C# 与 Python 的依赖许可清单，执行 .NET 10 委托契约、Node 验收脚本自测和 Python 发布保护测试，验证文档站根路径与 `/docs` 的链接及搜索。
- `tools-windows` 和 Ubuntu 的 `verify` 都运行 [迁移清单检查](tests/migration/Test-Baseline.ps1) 和 [单文件工具回归](tests/migration/Test-Tools.ps1)。本地在 PowerShell 7.4+ 执行这两个脚本。后者默认调用 `python`，可传 `-Python python3` 或解释器路径。新增或移除 Python、JS、TS 文件时同步更新 [Inventory.csv](tests/migration/Inventory.csv)。
- 部署命令回归使用 `./tests/migration/Test-Deployment.ps1`，只在临时目录模拟外部命令。`./tests/migration/Test-Retirement.ps1` 报告旧入口和调用位置数量。仅在计划退役时传 `-RequireComplete`，再逐项核对[迁移方案](docs/Python和Node.js技术栈统一迁移到.NET10技术方案.md)中的隔离验收记录。
- 对照业务候选前，按 CI 构建 Release 并准备含 `partner.json` 的 SDK 快照目录。运行 `./tests/migration/Test-Candidates.ps1 -Evidence <目录>` 比较 .NET 和 Node 归档、演练计划与 SQL，再用 `./tests/migration/Test-Offline.ps1 -Evidence <目录>` 检查受限 PATH 下的 .NET 入口。两者均在临时副本中工作。集群模拟与已保存回执的复核方式见迁移方案第 7 节。
- `secret-scan` 对当前源码和可用的增量提交执行脱敏凭据扫描。首次导入或缺少基准提交时只扫描当前源码。正式发布前仍按[发布检查](docs/发布检查.md)复核完整历史。

工作流只有仓库读取权限，不使用部署凭据。特权 k3s 联调和真实客户端验收在受控环境单独完成。请通过 PR 合并，勿把旧克隆的分支或标签直接推回远端。

## 提交前

审查 `git diff --cached` 和 `git diff --cached --check`。运行 `gitleaks git --staged --redact` 和 `dotnet run --file tools/scripts/ReviewHistory.cs -- --locations`，人工复核提示。不要提交访问凭据、真实环境标识、日志、镜像归档、构建产物和 kubeconfig。PR 中写清验证范围、结果和未执行项。
