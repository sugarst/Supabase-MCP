using System.Reflection;
using GenericMcp.Core;
using GenericMcp.Tools;
using ModelContextProtocol.Server;

namespace GenericMcp.Host;

internal sealed record CatalogTool(string Name, string Operation, string? Table, IReadOnlySet<string> Parameters);

// Build descriptors and SDK registrations together. Authorization never parses the caller's tool name.
internal sealed class ToolCatalog
{
    private readonly Dictionary<string, CatalogTool> entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string[] Columns, string? Key)> projections = new(StringComparer.Ordinal);
    private readonly List<McpServerTool> tools = [];
    internal IReadOnlyList<McpServerTool> Tools => tools;
    internal IEnumerable<CatalogTool> Entries => entries.Values;
    internal CatalogTool? Find(string name) => entries.GetValueOrDefault(name);
    internal ReadSnapshot? Runtime { get; }
    internal IReadOnlyDictionary<string, (string Target, string Resource)>? BusinessBindings { get; }
    internal FeatureOptions Features { get; }
    internal ReadCatalog? Profile { get; }
    internal IWriteAdapter? Adapter { get; }

    // The governed host registers discovery once. Row operations are indexed per revision.
    internal ToolCatalog(FeatureOptions features, ReadCatalog profile,
        IReadOnlyDictionary<string, (string Target, string Resource)>? bindings = null) : this(features, null, [])
    {
        Profile = profile;
        Runtime = new ReadSnapshot(profile);
        BusinessBindings = bindings;
        foreach (var (name, read) in Runtime.Reads)
        {
            if (!features.Crud.Read || (read.Operation == "row.export" && !features.ExportCsv)) continue;
            var parameters = read.Description.InputSchema.GetProperty("properties").EnumerateObject()
                .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            entries.Add(name, new(name, read.Operation, read.Table, parameters));
        }
    }

    internal ToolCatalog(FeatureOptions features, ReadCatalog? profile, IEnumerable<Type> generatedTypes, IWriteAdapter? adapter = null)
    {
        Features = features;
        Profile = profile;
        if (adapter != null && (profile != null || !features.Extended || !features.Crud.Write ||
            features.WriteAdapter != adapter.Id || features.WritePolicyVersion <= 0))
            throw new InvalidOperationException("Invalid explicit write adapter.");
        Adapter = adapter;
        Add(typeof(DiscoveryTools), nameof(DiscoveryTools.ListTables), "metadata.tables");
        Add(typeof(DiscoveryTools), nameof(DiscoveryTools.ListViews), "metadata.views");
        Add(typeof(DiscoveryTools), nameof(DiscoveryTools.DescribeTable), "metadata.describe");

        var declared = new HashSet<(string Table, string Operation)>();
        foreach (var type in generatedTypes.Where(t => t.IsDefined(typeof(McpServerToolTypeAttribute))))
        {
            if (type.GetCustomAttribute<GeneratedTableContractAttribute>() is not { } contract) continue;
            var table = contract.TableName;
            var columns = contract.Projection.Split(',');
            if (!ReadCatalog.Identifier(table) || !columns.All(ReadCatalog.Identifier) ||
                columns.Distinct(StringComparer.Ordinal).Count() != columns.Length ||
                (contract.PrimaryKey != null && !columns.Contains(contract.PrimaryKey, StringComparer.Ordinal)) ||
                !projections.TryAdd(table, (columns, contract.PrimaryKey)))
                throw new InvalidOperationException($"Invalid or duplicate projection for {table}");
            if (contract.CatalogRelease != null && contract.CatalogRelease != profile?.ReleaseId)
                throw new InvalidOperationException($"Missing or incompatible read catalog for {table}.");
            if (profile != null && profile.Tables.TryGetValue(table, out var approved) && !columns.SequenceEqual(approved.Columns))
                throw new InvalidOperationException($"Rebuild {table} with the approved column projection.");

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (method.GetCustomAttribute<McpServerToolAttribute>() is not { } sdk) continue;
                var operation = method.GetCustomAttribute<GeneratedTableToolAttribute>()?.Operation
                    ?? throw new InvalidOperationException($"Missing operation for {method.Name}.");
                var read = operation switch
                {
                    "row.get" or "row.list" or "row.count" or "row.export" => true,
                    "row.insert" or "row.update" or "row.delete" => false,
                    _ => throw new InvalidOperationException($"Unknown operation: {operation}")
                };
                if (sdk.ReadOnly != read || (operation == "row.get" && contract.PrimaryKey == null))
                    throw new InvalidOperationException($"Inconsistent operation for {method.Name}.");
                if (profile != null && (!profile.Tables.TryGetValue(table, out var resource) ||
                    !resource.Operations.ContainsKey(operation))) continue;
                if (!declared.Add((table, operation)))
                    throw new InvalidOperationException($"Duplicate registered operation {table}/{operation}");
                if (read ? features.Crud.Read && (operation != "row.export" || features.ExportCsv)
                         : Adapter?.Table == table && Adapter.Operations.TryGetValue(sdk.Name!, out var approvedOperation) &&
                           approvedOperation == operation)
                    Register(method, operation, table);
            }
        }

        if (profile != null)
        {
            // A strict read profile cannot fall through to generic SQL, other extensions or writes.
            foreach (var (table, rule) in profile.Tables)
            foreach (var operation in rule.Operations.Keys)
                if (!declared.Contains((table, operation)))
                    throw new InvalidOperationException($"Missing or ambiguous registered operation {table}/{operation}");
            return;
        }
        if (!features.Extended) return;
        if (Adapter != null)
        {
            if (Adapter.Operations.Count == 0 || Adapter.Operations.Any(pair =>
                Find(pair.Key) is not { } tool || tool.Operation != pair.Value || tool.Table != Adapter.Table ||
                tool.Operation is not ("row.insert" or "row.update" or "row.delete")))
                throw new InvalidOperationException("The write adapter does not match the compiled table contract.");
            Register(Adapter.ReceiptTool, "receipt.read", Adapter.Table);
        }
        if (features.RunSql)
        {
            Add(typeof(SqlTools), nameof(SqlTools.RunSql), "sql.read");
            if (features.ExportCsv) Add(typeof(ExportTools), nameof(ExportTools.ExportTableCsv), "sql.export");
        }
        if (features.StorageBuckets.Length > 0)
        {
            Add(typeof(SupabaseTools), nameof(SupabaseTools.ListBuckets), "storage.buckets");
            Add(typeof(SupabaseTools), nameof(SupabaseTools.ListFiles), "storage.files");
        }
        if (features.ReadOnlyFunctions.Length > 0)
            Add(typeof(SupabaseTools), nameof(SupabaseTools.InvokeFunction), "function.read");
        if (features.AdminTools)
            Add(typeof(SupabaseTools), nameof(SupabaseTools.AuthListUsers), "directory.read");
    }

    private void Add(Type type, string method, string operation, string? table = null) =>
        Register(type.GetMethod(method)!, operation, table);

    private void Register(MethodInfo method, string operation, string? table)
    {
        var tool = McpServerTool.Create(method, context =>
            ActivatorUtilities.CreateInstance(context.Services!, method.DeclaringType!));
        var name = tool.ProtocolTool.Name;
        var parameters = tool.ProtocolTool.InputSchema.GetProperty("properties").EnumerateObject()
            .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        if (!entries.TryAdd(name, new(name, operation, table, parameters)))
            throw new InvalidOperationException($"Duplicate tool name: {name}");
        tools.Add(tool);
    }

    // A live column withdrawal disables the whole compiled projection. Added columns stay hidden.
    internal TableInfo? Project(TableInfo? table)
    {
        if (table is null || table.Schema != "public" || Runtime?.Matches(table) == false) return null;
        var (columns, key) = projections.GetValueOrDefault(table.Name);
        if (key != null && !table.Columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).SequenceEqual([key]))
            return null;
        if (Profile != null)
        {
            if (!Profile.Tables.TryGetValue(table.Name, out var resource)) return null;
            columns = resource.Columns;
        }
        if (columns is null) return table;
        var available = table.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
        if (!columns.All(available.ContainsKey)) return null;
        return table with { Columns = columns.Select(c => available[c]).ToArray() };
    }
}
