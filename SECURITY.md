# 安全报告与响应

维护范围为 main 的最新代码。实验网关、测试身份服务和部署示例仍需按目标环境评审。发现问题请先私下联系维护者。

## 私下报告

优先使用 [GitHub 私密漏洞报告](https://github.com/sugarst/Supabase-MCP/security/advisories/new)。若功能未启用，请通过[维护者主页](https://github.com/sugarst)列出的联系渠道或现有私有协作渠道索取安全联系地址。请勿在公开 Issue、PR 或讨论区披露漏洞细节。

提供受影响版本、部署模式、预期与实际权限、最小合成复现和影响范围。请移除真实订单、内部地址、令牌、私钥、确认状态和完整请求头。仅在自己获授权的隔离环境验证。

## 发现泄露或异常写入

- 优先撤销或轮换已暴露凭据，检查会话、授权映射和审计范围。删除当前文件无法撤回历史副本。
- 发现跨用户读取时隔离入口并撤销委托。遇到不确定写入时停写，按调用标识、意图、结果和业务行核对。禁止自动重放或关闭必需审计。
- 维护者在私有渠道确认影响、安排修复与回归，再协调更新及披露。正式开放前先验证报告渠道可达。

## Reporting in English

Use GitHub private vulnerability reporting where available. Otherwise request a private contact from the maintainer. Do not post sensitive details publicly. Include a version, impact and a minimal synthetic reproduction without credentials or customer data.
