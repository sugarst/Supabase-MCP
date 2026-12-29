# 业务开发入口

先读 SPEC.md，核对平台提供的外部任务单与 capabilities.lock.json。默认关闭 OpenTelemetry，由宿主提供标准接入。领域禁止增加遥测依赖或输出请求、身份和业务数据。不得修改已批准的规范、测试、宿主、依赖、授权或部署。按 result.schema.json 交付。没有执行能力时报告 PATCH_ONLY。

遵守 SPEC.md 的 B15 资源预算。规则任务不得自行增加并发、重试或后台工作，不得改发布预算。超出已批准能力时停止并报告 BLOCKED。
