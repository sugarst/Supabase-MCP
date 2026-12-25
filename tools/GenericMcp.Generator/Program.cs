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

var options = new Dictionary<string, string>(StringComparer.Ordinal);
for (var i = 0; i < args.Length; i += 2)
{
    if (args[i] is not ("--connection" or "--output" or "--namespace" or "--table" or "--catalog") ||
        i + 1 == args.Length || string.IsNullOrWhiteSpace(args[i + 1]) ||
        args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(args[i], args[i + 1]))
    {
        Console.Error.WriteLine("未知、重复或缺失参数值。");
        PrintUsage();
        return 2;
    }
}

var connection = options.GetValueOrDefault("--connection")
                 ?? Environment.GetEnvironmentVariable("MCP_SCHEMA_CONNECTION_STRING");

if (string.IsNullOrWhiteSpace(connection))
{
    Console.Error.WriteLine("缺少连接串：请传 --connection 或设置环境变量 MCP_SCHEMA_CONNECTION_STRING。");
    PrintUsage();
    return 2;
}

var output = options.GetValueOrDefault("--output") ?? Path.Combine("src", "GenericMcp.Tools", "Generated");
var ns = options.GetValueOrDefault("--namespace") ?? "GenericMcp.Tools.Generated";
var catalogPath = options.GetValueOrDefault("--catalog");
var catalog = catalogPath is null ? null : ReadCatalog.Parse(await File.ReadAllTextAsync(catalogPath));
var tableFilter = options.GetValueOrDefault("--table")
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

if (catalog != null)
{
    var selected = catalog.Tables.Keys.Where(name => tableFilter == null || tableFilter.Contains(name)).ToHashSet();
    if (selected.Count == 0 || tableFilter?.Any(name => !selected.Contains(name)) == true ||
        selected.Except(tables.Select(t => t.Name)).Any())
        throw new InvalidOperationException("登记表必须同时在生成范围、实时暴露白名单及可见结构中。");
    tables = tables.Where(t => selected.Contains(t.Name)).ToArray();
}

if (tables.Count == 0 && tableFilter is not null)
{
    Console.Error.WriteLine("没有可生成的表：请确认 public.mcp_exposed_tables 中已有 exposed = true 的记录。");
    return 3;
}

var plans = tables.Select(t => TablePlan.From(t, catalog)).ToArray();
if (plans.Select(p => p.PascalName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != plans.Length)
    throw new InvalidOperationException("生成的表类型或文件名称冲突。");
var modelsDir = Path.Combine(output, "Models");
Directory.CreateDirectory(modelsDir);

var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
var modelNamespace = ns + ".Models";
var generatedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

foreach (var plan in plans)
{
    var modelFile = TableModelEmitter.ClassName(plan) + ".cs";
    var modelPath = Path.GetFullPath(Path.Combine(modelsDir, modelFile));
    await File.WriteAllTextAsync(
        modelPath,
        TableModelEmitter.Emit(plan, modelNamespace),
        utf8);
    generatedFiles.Add(modelPath);

    var toolsFile = TableToolsEmitter.ClassName(plan) + ".cs";
    var toolsPath = Path.GetFullPath(Path.Combine(output, toolsFile));
    await File.WriteAllTextAsync(
        toolsPath,
        TableToolsEmitter.Emit(plan, ns, modelNamespace),
        utf8);
    generatedFiles.Add(toolsPath);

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

    Console.WriteLine($"  [OK] {plan.TableName,-20} -> {modelFile}, {toolsFile} ({tools})");
}

if (tableFilter is null)
{
    foreach (var directory in new[] { Path.GetFullPath(output), Path.GetFullPath(modelsDir) })
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.cs"))
        {
            if (generatedFiles.Contains(path) || !HasGeneratorHeader(path))
            {
                continue;
            }

            File.Delete(path);
            Console.WriteLine($"  [移除] {Path.GetRelativePath(output, path)}");
        }
    }
}

Console.WriteLine($"已生成 {tables.Count} 张表 -> {Path.GetFullPath(output)}");
return 0;

static bool HasGeneratorHeader(string path)
{
    using var reader = File.OpenText(path);
    return reader.ReadLine() == "// <auto-generated>" &&
        reader.ReadLine() == "// 由 tools/GenericMcp.Generator 依据 information_schema + mcp_exposed_tables 生成，请勿手工修改。";
}

static void PrintUsage()
{
    Console.WriteLine("""
        用法: GenericMcp.Generator --connection <conn> [--output <dir>] [--namespace <ns>] [--table a,b] [--catalog <json>]

          --connection  只读角色连接串（也可用环境变量 MCP_SCHEMA_CONNECTION_STRING）
          --output      输出目录，默认 src/GenericMcp.Tools/Generated
          --namespace   C# 命名空间，默认 GenericMcp.Tools.Generated
          --table       只生成指定表（逗号分隔），默认全部白名单表
          --catalog     可选只读资源清单。仅生成其中登记的表和列，禁用写入生成

        生成器只读取 public.mcp_exposed_tables 中 exposed = true 的表，且永不生成白名单表自身。
        """);
}
