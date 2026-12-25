using System.Text;

namespace GenericMcp.Generator;

/// <summary>
/// 生成按表写工具：<c>insert_{table}</c> / <c>update_{table}</c> / <c>delete_{table}</c>。
/// <para>
/// 写工具只在白名单 <c>allow_write = true</c> 时生成；全部经 <c>WriteToolExecutor</c> 走 MRTR 用户确认，
/// 并在功能组 <c>Features:Crud:Write</c> 开启后才允许执行。数据权限仍走用户 JWT（RLS）。
/// </para>
/// </summary>
internal static class TableWriteToolsEmitter
{
    public static void Emit(StringBuilder sb, TablePlan plan)
    {
        ArgumentNullException.ThrowIfNull(sb);
        ArgumentNullException.ThrowIfNull(plan);

        EmitInsert(sb, plan);

        if (plan.SinglePrimaryKey is not null && plan.Columns.Count > 1)
        {
            EmitUpdate(sb, plan, plan.SinglePrimaryKey);
        }

        if (plan.SinglePrimaryKey is not null)
        {
            EmitDelete(sb, plan, plan.SinglePrimaryKey);
        }
    }

    private static void EmitInsert(StringBuilder sb, TablePlan plan)
    {
        var toolName = "insert_" + plan.TableName;
        var parameters = new List<string>
        {
            "McpServer server",
            "RequestContext<CallToolRequestParams> context",
        };
        parameters.AddRange(plan.Columns.Select(c => $"{c.ClrType}? {c.ParamName} = null"));
        parameters.Add("CancellationToken ct = default");

        EmitHeader(
            sb,
            "row.insert",
            toolName,
            $"向 {plan.TableName} 表插入一条记录（需用户确认；仅发送已提供的字段）。",
            plan,
            "Insert" + plan.PascalName,
            parameters);

        sb.Append("        if (")
          .Append(string.Join(" && ", plan.Columns.Select(c => c.ParamName + " is null")))
          .Append(")\n");
        sb.Append("        {\n");
        sb.Append("            throw new ArgumentException(\"至少提供一个字段。\");\n");
        sb.Append("        }\n\n");
        sb.Append("        var principal = await principalAccessor.GetRequiredAsync(ct);\n");
        sb.Append("        var arguments = new Dictionary<string, object?>\n        {\n");

        foreach (var column in plan.Columns)
        {
            sb.Append("            [\"")
              .Append(Naming.EscapeStringLiteral(column.ColumnName))
              .Append("\"] = ")
              .Append(column.ParamName)
              .Append(",\n");
        }

        sb.Append("        };\n\n");
        sb.Append("        return await (writer ?? throw new InvalidOperationException(\"写工具执行器未注册。\")).ExecuteAsync(\n");
        AppendCallArguments(sb, plan, toolName);
        sb.Append("            ct);\n");
        sb.Append("    }\n\n");
    }

    private static void EmitUpdate(
        StringBuilder sb, TablePlan plan, ColumnPlan primaryKey)
    {
        var toolName = "update_" + plan.TableName;
        var updateColumns = plan.Columns.Where(c => !c.IsPrimaryKey).ToList();

        var parameters = new List<string>
        {
            $"{primaryKey.ClrType} {primaryKey.ParamName}",
            "McpServer server",
            "RequestContext<CallToolRequestParams> context",
        };
        parameters.AddRange(updateColumns.Select(c => $"{c.ClrType}? {c.ParamName} = null"));
        parameters.Add("CancellationToken ct = default");

        EmitHeader(
            sb,
            "row.update",
            toolName,
            $"按主键 {primaryKey.ColumnName} 更新 {plan.TableName} 表记录（需用户确认；仅更新已提供的字段）。",
            plan,
            "Update" + plan.PascalName,
            parameters);

        sb.Append("        if (")
          .Append(string.Join(" && ", updateColumns.Select(c => c.ParamName + " is null")))
          .Append(")\n");
        sb.Append("        {\n");
        sb.Append("            throw new ArgumentException(\"至少提供一个要更新的字段。\");\n");
        sb.Append("        }\n\n");
        sb.Append("        var principal = await principalAccessor.GetRequiredAsync(ct);\n");
        sb.Append("        var arguments = new Dictionary<string, object?>\n        {\n");
        sb.Append("            [\"")
          .Append(Naming.EscapeStringLiteral(primaryKey.ColumnName))
          .Append("\"] = ")
          .Append(primaryKey.ParamName)
          .Append(",\n");

        foreach (var column in updateColumns)
        {
            sb.Append("            [\"")
              .Append(Naming.EscapeStringLiteral(column.ColumnName))
              .Append("\"] = ")
              .Append(column.ParamName)
              .Append(",\n");
        }

        sb.Append("        };\n\n");
        sb.Append("        return await (writer ?? throw new InvalidOperationException(\"写工具执行器未注册。\")).ExecuteAsync(\n");
        AppendCallArguments(sb, plan, toolName);
        sb.Append("            ct);\n");
        sb.Append("    }\n\n");
    }

    private static void EmitDelete(
        StringBuilder sb, TablePlan plan, ColumnPlan primaryKey)
    {
        var toolName = "delete_" + plan.TableName;
        var parameters = new List<string>
        {
            $"{primaryKey.ClrType} {primaryKey.ParamName}",
            "McpServer server",
            "RequestContext<CallToolRequestParams> context",
            "CancellationToken ct = default",
        };

        EmitHeader(
            sb,
            "row.delete",
            toolName,
            $"按主键 {primaryKey.ColumnName} 删除 {plan.TableName} 表记录（需用户确认；删除后不可恢复）。",
            plan,
            "Delete" + plan.PascalName,
            parameters);

        sb.Append("        var principal = await principalAccessor.GetRequiredAsync(ct);\n");
        sb.Append("        var arguments = new Dictionary<string, object?>\n        {\n");
        sb.Append("            [\"")
          .Append(Naming.EscapeStringLiteral(primaryKey.ColumnName))
          .Append("\"] = ")
          .Append(primaryKey.ParamName)
          .Append(",\n");
        sb.Append("        };\n\n");
        sb.Append("        return await (writer ?? throw new InvalidOperationException(\"写工具执行器未注册。\")).ExecuteAsync(\n");
        AppendCallArguments(sb, plan, toolName);
        sb.Append("            ct);\n");
        sb.Append("    }\n\n");
    }

    private static void EmitHeader(
        StringBuilder sb,
        string operation,
        string toolName,
        string prefix,
        TablePlan plan,
        string methodName,
        List<string> parameters)
    {
        sb.Append("    [GeneratedTableTool(\"").Append(operation).Append("\")]\n");
        sb.Append("    [McpServerTool(Name = \"").Append(toolName).Append("\")]\n");
        sb.Append("    [Description(\"")
          .Append(Naming.EscapeStringLiteral(Describe(prefix, plan.Comment)))
          .Append("\")]\n");
        sb.Append("    public async Task<string> ").Append(methodName)
          .Append("(\n        ")
          .Append(string.Join(",\n        ", parameters))
          .Append(")\n    {\n");
    }

    private static void AppendCallArguments(StringBuilder sb, TablePlan plan, string toolName)
    {
        sb.Append("            server,\n");
        sb.Append("            context,\n");
        sb.Append("            principal,\n");
        sb.Append("            \"").Append(Naming.EscapeStringLiteral(plan.TableName)).Append("\",\n");
        sb.Append("            \"").Append(Naming.EscapeStringLiteral(toolName)).Append("\",\n");
        sb.Append("            arguments,\n");
    }

    private static string Describe(string prefix, string? comment) =>
        string.IsNullOrWhiteSpace(comment)
            ? prefix
            : prefix + Naming.FlattenDescription(comment);
}
