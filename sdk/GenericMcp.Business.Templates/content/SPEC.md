# 只读业务定开规范 1.0

这个模板以单 UUID 库存核对示范独立服务。首次登记由负责人替换业务定义，审批后冻结工具描述、输入、结果、错误、权限、单次查找和基准样例。将 MCP_BUSINESS_FEED 指向受信包源，首次 dotnet restore 并审核提交锁文件，之后只使用锁定还原。审批前不得上线。

规则任务由外部系统按 task.schema.json 发放，base 是业务仓完整提交，snapshot 对应实际 SDK 输出文件的 SHA-256。只可修改任务明确列出的 InventoryMcp.Domain 规则文件、新增指定的 InventoryMcp.Tests 单测。禁止改变原有测试、直接访问数据或令牌、追加调用、绕开审核。缺能力时报告 BLOCKED。

先写边界测试，再实现纯规则。库存等于需求时充足。不可见记录返回 not_visible，非法请求不得发起查询。按任务提交后在干净仓根执行 dotnet mcpbiz verify --task 外部任务文件 --format json。独立 CI 使用受保护的同版本检查器复核。不得向构建环境提供真实用户凭据。
