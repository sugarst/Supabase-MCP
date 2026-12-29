# 只读投影与运行目录

正式 Generic Host 从 `catalog-live` 读取成对的 `generic.json` 和 `delegation.json`。表、字段和操作由 [目录编译器](../../../tools/GenericMcp.Catalog/Business.cs) 生成描述，授权生效后按请求使用。更新步骤见[部署说明](../../../deploy/k3s/overlays/README.md)。

公共工具项目排除本目录的 C# 文件。既有生成器与示例类型用于隔离验证，不参与正式 Host 的按表注册。复核候选时使用 `dotnet GenericMcp.Host.dll --verify-projection <候选目录>/generic.json <文件SHA256>`。实际激活还需核验完整清单、审批和环境活动头。
