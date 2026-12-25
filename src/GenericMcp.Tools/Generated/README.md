# 按表生成的模型与工具

`GenericMcp.Generator` 从 PostgreSQL 元数据和 `mcp_exposed_tables` 生成 PostgREST 模型与按表工具。提交生成文件前，确认表开启了 RLS、调用者有相应读取权限、且数据库注释准确。

- `list_{table}` 支持等值过滤、分页（默认 limit 20、offset 0）和最多 1,000 行。单列主键表另有 `get_{table}`，`count_{table}` 返回当前用户可见的精确计数。
- `export_{table}_csv` 使用同一用户 JWT 读取强类型行，再生成最多 1,000 行的 CSV。Host 只在 `Features:Crud:Read` 和 `Features:ExportCsv` 同时开启时注册它。
- 生成类使用 `GeneratedTableContract` 记录表、列投影、主键和可选发布版本，方法使用 `GeneratedTableTool` 标明操作。[只读清单模式](../../../docs/Generic-MCP-统一授权与列投影.md)通过 `--catalog` 启用，Host 要求加载匹配版本，清单模式不生成写方法。
- 常规生成且 `allow_write=true` 时产生写方法。insert 可用于无单列主键的表，delete 要求单列主键，update 还要求至少一列非主键字段。Host 须启用扩展与写入、配置确认密钥、安装确认流水与逐表写策略。writer 可新增和更新，删除须 admin。调用时仍检查白名单、RLS 和 MRTR 确认。新表按[新增暴露表 SOP](../../../docs/SOP-新增暴露表.md)补齐数据库策略。

订单扩展单独使用 `--table orders --output samples/OrderExtension/Host/Generated`。新表写入需提供获批的[编译期适配器](../../../docs/Generic-MCP-数据库基线与写入扩展.md)、原子事务和回执。没有适配器时不会执行生成的写方法。

生成器接受 `--connection` 或环境变量 `MCP_SCHEMA_CONNECTION_STRING`，输出默认为 `src/GenericMcp.Tools/Generated`。全量生成在完成文件写入后清除带本生成器标识的旧文件。`--table a,b` 采用增量模式，保留其余文件。筛选后完全无匹配时返回退出码 3。全量模式即便没有匹配表也会清理旧产物。生成前核对连接指向的库和写白名单，生成后检查 Git 差异。网关聚合还需要独立授权。

[项目启动与部署说明](../../../README.md)
