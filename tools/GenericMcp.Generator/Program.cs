using System.Text;
using GenericMcp.Core;
using GenericMcp.Generator;
using Microsoft.Extensions.Options;

// GenericMcp 代码生成器：
//   读 public.mcp_exposed_tables 白名单 + information_schema/pg_description，
//   生成 Supabase.Postgrest 强类型模型与只读 MCP 工具到 src/GenericMcp.Tools/Generated/。
//
// 用法：
//   dotnet run --project tools/GenericMcp.Generator -- --connection "<readonly-conn>"
// 其他参数：
//   --output <dir>      输出目录，默认 src/GenericMcp.Tools/Generated
//   --namespace <ns>    C# 命名空间，默认 GenericMcp.Tools.Generated
//   --table a,b         只生成指定表（逗号分隔），默认全部白名单表
// 连接串也可由环境变量 MCP_SCHEMA_CONNECTION_STRING 提供。

if (args.Contains("--help") || args.Contains("-h"))
{
    PrintUsage();
    return 0;
}

var connection = GetOption(args, "--connection")
                 ?? Environment.GetEnvironmentVariable("MCP_SCHEMA_CONNECTION_STRING");

if (string.IsNullOrWhiteSpace(connection))
{
    Console.Error.WriteLine("缺少连接串：请传 --connection 或设置环境变量 MCP_SCHEMA_CONNECTION_STRING。");
    PrintUsage();
    return 2;
}

var output = GetOption(args, "--output") ?? Path.Combine("src", "GenericMcp.Tools", "Generated");
var ns = GetOption(args, "--namespace") ?? "GenericMcp.Tools.Generated";
var tableFilter = GetOption(args, "--table")
    ?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .ToHashSet(StringComparer.OrdinalIgnoreCase);

var introspector = new SchemaIntrospector(Options.Create(new DatabaseOptions
{
    ReadOnlyConnectionString = connection
}));

var tables = await introspector.ListTablesAsync();

if (tableFilter is not null)
{
    tables = tables.Where(t => tableFilter.Contains(t.Name)).ToList();
}

// 白名单表自身永不生成工具（避免泄露可暴露表清单）
tables = tables.Where(t => !string.Equals(t.Name, "mcp_exposed_tables", StringComparison.OrdinalIgnoreCase)).ToList();

if (tables.Count == 0)
{
    Console.Error.WriteLine("没有可生成的表：请确认 public.mcp_exposed_tables 中已有 exposed = true 的记录。");
    return 3;
}

var modelsDir = Path.Combine(output, "Models");
Directory.CreateDirectory(modelsDir);

var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
var modelNamespace = ns + ".Models";

foreach (var table in tables)
{
    var plan = TablePlan.From(table);

    var modelFile = TableModelEmitter.ClassName(plan) + ".cs";
    await File.WriteAllTextAsync(
        Path.Combine(modelsDir, modelFile),
        TableModelEmitter.Emit(plan, modelNamespace),
        utf8);

    var toolsFile = TableToolsEmitter.ClassName(plan) + ".cs";
    await File.WriteAllTextAsync(
        Path.Combine(output, toolsFile),
        TableToolsEmitter.Emit(plan, ns, modelNamespace),
        utf8);

    var tools = plan.SinglePrimaryKey is null
        ? "list/count/export(无单列主键，跳过 get)"
        : "list/get/count/export";

    if (plan.AllowWrite)
    {
        tools += plan.SinglePrimaryKey is null
            ? " + insert(确认)"
            : plan.Columns.Count > 1
                ? " + insert/update/delete(确认)"
                : " + insert/delete(确认)";
    }

    Console.WriteLine($"  [OK] {table.Name,-20} -> {modelFile}, {toolsFile} ({tools})");
}

Console.WriteLine($"已生成 {tables.Count} 张表 -> {Path.GetFullPath(output)}");
return 0;

static string? GetOption(string[] args, string name)
{
    for (var i = 0; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], name, StringComparison.Ordinal))
        {
            return args[i + 1];
        }
    }

    return null;
}

static void PrintUsage()
{
    Console.WriteLine("""
        用法: GenericMcp.Generator --connection <conn> [--output <dir>] [--namespace <ns>] [--table a,b]

          --connection  只读角色连接串（也可用环境变量 MCP_SCHEMA_CONNECTION_STRING）
          --output      输出目录，默认 src/GenericMcp.Tools/Generated
          --namespace   C# 命名空间，默认 GenericMcp.Tools.Generated
          --table       只生成指定表（逗号分隔），默认全部白名单表

        生成器只读取 public.mcp_exposed_tables 中 exposed = true 的表，且永不生成白名单表自身。
        """);
}
