using GenericMcp.Core;
using GenericMcp.Core.Auth;
using GenericMcp.Tools;

namespace GenericMcp.Host;

// Scoped to one HTTP request. No accepted role or data-source result survives the request.
internal sealed class CatalogAuthorization(ToolCatalog catalog, ISchemaIntrospector schema,
    IServiceProvider services) : ITablePermissions
{
    private readonly FeatureOptions features = catalog.Features;
    private readonly ReadCatalog? profile = catalog.Profile;
    private CapabilityRequest? restriction;
    private Task<ToolRoles>? roles;

    internal string? Source => restriction?.Source;
    internal Task CheckCurrentAsync(CancellationToken ct)
    {
        var gate = services.GetService<ICatalogGate>();
        if (gate != null) return gate.CheckAsync(restriction, ct);
        if (restriction is { Epoch: not null } or { Policy: not null } or { Source: not null } or { Environment: not null })
            throw new UnauthorizedAccessException();
        return Task.CompletedTask;
    }

    internal void Restrict(CapabilityRequest request, AuthenticatedPrincipal principal)
    {
        if (restriction != null || profile == null || request.ReleaseId != profile.ReleaseId ||
            principal.Claims.FindAll("sub").ToArray() is not [var sub] || request.Subject != sub.Value ||
            request.Subject != principal.UserId || string.IsNullOrWhiteSpace(request.Subject) ||
            !request.ReadOnly || request.Kind is not ("direct" or "nested") ||
            request.Tools.Any(t => t is null || !t.StartsWith("generic__", StringComparison.Ordinal) ||
                catalog.Find(t[9..]) == null) ||
            (request.Kind == "nested" && (request.Tools.Length != 1 || request.Resources.Length != 1 ||
                !ValidNestedTarget(catalog.Find(request.Tools[0][9..]), request.Resources[0]))) ||
            request.Resources.Any(r => r is null || !r.StartsWith("public.", StringComparison.Ordinal) ||
                (!profile.Tables.ContainsKey(r[7..]) && !profile.Views.ContainsKey(r[7..]))) ||
            request.Tools.Distinct(StringComparer.Ordinal).Count() != request.Tools.Length ||
            request.Resources.Distinct(StringComparer.Ordinal).Count() != request.Resources.Length)
            throw new UnauthorizedAccessException();
        if (request.Kind == "nested" && catalog.Runtime != null)
        {
            if (request.Source == null || catalog.BusinessBindings == null ||
                !catalog.BusinessBindings.TryGetValue(request.Source, out var binding) ||
                binding != (request.Tools[0][9..], request.Resources[0]))
                throw new UnauthorizedAccessException();
        }
        restriction = request;
    }

    // The release can require the already authenticated Supabase role, independently of Keycloak scopes.
    private static bool Meets(IEnumerable<string> requirements, AuthenticatedPrincipal principal) =>
        requirements.All(scope => scope == "role:authenticated"
            ? principal.Claims.FindAll("role").ToArray() is [{ Value: "authenticated" }]
            : principal.HasScope(scope));

    private bool ValidNestedTarget(CatalogTool? tool, string? resource) => tool switch
    {
        { Operation: "row.get", Table: var target } => resource == "public." + target,
        { Operation: "metadata.describe" } => resource is { Length: > 7 } && profile!.Tables.ContainsKey(resource[7..]),
        _ => false
    };

    private bool Includes(string name) =>
        restriction == null || restriction.Resources.Contains("public." + name, StringComparer.Ordinal);

    public TableInfo? VisibleTable(TableInfo? table, AuthenticatedPrincipal principal)
    {
        if (table == null || !Includes(table.Name)) return null;
        if (profile != null && (!profile.Tables.TryGetValue(table.Name, out var rule) ||
            !Meets(rule.MetadataScopes, principal))) return null;
        var approved = catalog.Project(table);
        if (approved == null || Source == null || catalog.Runtime == null) return approved;
        var fields = profile!.Tables[approved.Name].Shape!.Nested[Source];
        return approved with { Columns = approved.Columns.Where(c => fields.Contains(c.Name)).ToArray() };
    }

    public bool VisibleView(string name, AuthenticatedPrincipal principal) =>
        Includes(name) && (profile == null ||
            (profile.Views.TryGetValue(name, out var scopes) && Meets(scopes, principal)));

    private Task<ToolRoles> RolesAsync(AuthenticatedPrincipal principal, CancellationToken ct)
    {
        if (!features.Extended || profile != null || principal.IsReadOnly ||
            principal.Claims.FindAll("iss").ToArray() is not [var issuer] ||
            string.IsNullOrWhiteSpace(issuer.Value) || principal.Claims.FindAll("sub").ToArray() is not [var sub] ||
            !Guid.TryParse(sub.Value, out var subject) || subject == Guid.Empty)
            return Task.FromResult(ToolRoles.Reader);
        return roles ??= services.GetRequiredService<IToolRoleStore>().LoadAsync(issuer.Value, subject, ct);
    }

    private bool Allows(CatalogTool tool, AuthenticatedPrincipal principal, ToolRoles grants, TableInfo? table)
    {
        if (restriction != null && !restriction.Tools.Contains("generic__" + tool.Name, StringComparer.Ordinal))
            return false;
        if (tool.Table != null)
        {
            if (table == null || table.Name != tool.Table || !Includes(tool.Table)) return false;
            if (profile != null && (!profile.Tables.TryGetValue(tool.Table, out var resource) ||
                !resource.Operations.TryGetValue(tool.Operation, out var scopes) ||
                !Meets(scopes, principal))) return false;
        }
        if (tool.Operation is "metadata.tables" or "metadata.views" or "metadata.describe") return true;
        if (tool.Operation is "row.get" or "row.list" or "row.count" or "row.export")
            return features.Crud.Read && (tool.Operation != "row.export" || features.ExportCsv);

        if (!features.Extended || principal.IsReadOnly || profile != null) return false;
        var admin = grants.HasFlag(ToolRoles.Admin);
        var writable = features.Crud.Write && table?.AllowWrite == true && catalog.Adapter?.Table == tool.Table;
        return tool.Operation switch
        {
            "row.insert" or "row.update" => writable && (admin || grants.HasFlag(ToolRoles.Writer)),
            "row.delete" => writable && admin,
            "receipt.read" => writable && (admin || grants.HasFlag(ToolRoles.Writer)),
            "sql.read" => features.RunSql && (admin || grants.HasFlag(ToolRoles.Analyst)),
            "sql.export" => features.RunSql && features.ExportCsv && (admin || grants.HasFlag(ToolRoles.Analyst)),
            "storage.buckets" or "storage.files" => features.StorageBuckets.Length > 0 &&
                (admin || grants.HasFlag(ToolRoles.Integrations)),
            "function.read" => features.ReadOnlyFunctions.Length > 0 && (admin || grants.HasFlag(ToolRoles.Integrations)),
            "directory.read" => admin && features.CanListUsers(principal),
            _ => false
        };
    }

    internal async Task<bool> CanCallAsync(CatalogTool tool, AuthenticatedPrincipal principal, CancellationToken ct)
    {
        var grants = await RolesAsync(principal, ct);
        var table = tool.Table == null ? null : catalog.Project(await schema.DescribeTableAsync(tool.Table, ct));
        await CheckCurrentAsync(ct);
        return Allows(tool, principal, grants, table);
    }

    internal async Task<HashSet<string>> VisibleAsync(AuthenticatedPrincipal principal, CancellationToken ct)
    {
        var tables = await schema.ListTablesAsync(ct);
        var visible = Visible(principal, await RolesAsync(principal, ct), tables);
        await CheckCurrentAsync(ct);
        return visible;
    }

    private HashSet<string> Visible(AuthenticatedPrincipal principal, ToolRoles grants, IReadOnlyList<TableInfo> tables)
    {
        var resources = tables.Select(catalog.Project).OfType<TableInfo>().ToDictionary(t => t.Name, StringComparer.Ordinal);
        return catalog.Entries.Where(t => Allows(t, principal, grants,
                t.Table == null ? null : resources.GetValueOrDefault(t.Table)))
            .Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
    }

    public async Task<TablePermissions> ResolveAsync(TableInfo table, AuthenticatedPrincipal principal, CancellationToken ct)
    {
        var grants = await RolesAsync(principal, ct);
        var projected = VisibleTable(table, principal);
        var ops = catalog.Entries.Where(t => t.Table == table.Name && Allows(t, principal, grants, projected))
            .Select(t => t.Operation).ToHashSet(StringComparer.Ordinal);
        return new(table.AllowWrite, ops.Overlaps(["row.list", "row.get", "row.count", "row.export"]),
            ops.Contains("row.insert"), ops.Contains("row.update"), ops.Contains("row.delete"));
    }

    internal async Task<Capabilities> CapabilitiesAsync(AuthenticatedPrincipal principal, CancellationToken ct)
    {
        var tables = await schema.ListTablesAsync(ct);
        var names = Visible(principal, await RolesAsync(principal, ct), tables);
        var resources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in catalog.Entries)
            if (tool.Table != null && names.Contains(tool.Name)) resources.Add("public." + tool.Table);
        if (names.Contains("list_tables") || names.Contains("describe_table"))
            foreach (var table in tables)
                if (VisibleTable(table, principal) != null) resources.Add("public." + table.Name);
        if (names.Contains("list_views"))
            foreach (var view in await schema.ListViewsAsync(ct))
                if (VisibleView(view, principal)) resources.Add("public." + view);
        await CheckCurrentAsync(ct);
        return new(profile!.ReleaseId, names.Select(n => "generic__" + n).Order(StringComparer.Ordinal).ToArray(),
            resources.Order(StringComparer.Ordinal).ToArray());
    }
}

internal sealed record CapabilityRequest(string ReleaseId, string Subject, string Kind, bool ReadOnly,
    string[] Tools, string[] Resources, long? Epoch = null, string? Policy = null, string? Source = null, string? Environment = null);
internal sealed record Capabilities(string ReleaseId, string[] Tools, string[] Resources);
