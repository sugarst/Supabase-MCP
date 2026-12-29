# serviceSeed 只读业务约定 1.2

此仓处于首次接入准备阶段。业务方和平台复核工具、投影、权限、结果白名单、固定向量与变更边界后才能冻结基线。get_demo_records 是保留示例目标，禁止登记。下列每个工具仅允许一次受限查找。

| 公开工具 | 读取映射 | 规则文件 |
|---|---|---|
| serviceSeed__firstToolSeed | firstKeySeed → firstTargetSeed(id) | BizSeed_firstToolSeed.Domain/Policy.cs |
| serviceSeed__secondToolSeed | secondKeySeed → secondTargetSeed(id) | BizSeed_secondToolSeed.Domain/Policy.cs |

输入为单个非空 UUID。缺参、多参、错参不读取。能力锁列出每个工具的独立投影、允许结果与参数。id 必须匹配，批准的事实列为非负整数。初始规则通过时返回 positiveSeed，未通过返回 negativeSeed。演示列 score 只供开发，生产发布需要外部批准摘要。不可见或不存在返回 not_visible。错行、损坏响应、取消和下游故障不返回业务成功。只输出 result 和 traceId。

外部任务系统锁定基线提交、SDK 原始快照摘要和允许文件。R 只能改指定工具的已有领域规则，不得改同伴或测试。两个工具必须同时复验。通过已安装的 mcpbiz verify --task 外部任务文件 --format json 和独立区分向量复验，不能自行更新批准值。

## B15 资源预算

read-v1 使用服务共享预算。并发、限额和资源预算由平台审批。领域规则只处理标量。不直连、不读凭据、不重试、不并发扇出、不执行后台任务。不允许在 R 中改变身份、授权、宿主、包锁或部署。缺少能力时报告 BLOCKED。
