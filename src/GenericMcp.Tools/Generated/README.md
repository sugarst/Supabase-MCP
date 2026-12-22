# 按表生成的模型与工具

`GenericMcp.Generator` 从 PostgreSQL 元数据和 `mcp_exposed_tables` 生成 PostgREST 模型与按表工具。提交生成文件前，确认表开启了 RLS、调用者有相应读取权限、且数据库注释准确。

- `list_{table}` 支持等值过滤、分页和最多 1,000 行。单列主键表另有 `get_{table}`，`count_{table}` 返回当前用户可见的精确计数。
- `export_{table}_csv` 使用同一用户 JWT 读取强类型行，再生成最多 1,000 行的 CSV。Host 只在 `Features:Crud:Read` 和 `Features:ExportCsv` 同时开启时注册它。
- `allow_write=true` 时生成器产生带 `GeneratedTableWrite` 标记的写方法。Host 须启用扩展与写入、配置确认密钥、安装确认流水与逐表写策略。writer 可新增和更新，删除须 admin。调用时仍检查白名单、RLS 和 MRTR 确认。新表按[新增暴露表 SOP](../../../docs/SOP-新增暴露表.md)补齐数据库策略。

生成器接受 `--connection` 或环境变量 `MCP_SCHEMA_CONNECTION_STRING`，输出默认为 `src/GenericMcp.Tools/Generated`。全量生成在完成文件写入后清除带本生成器标识的旧文件。`--table a,b` 采用增量模式，保留其余文件。请在代码评审中核对生成结果。

[项目启动与部署说明](../../../README.md)
