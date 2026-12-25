namespace GenericMcp.Tools;

/// <summary>Generated resource, exact PostgREST projection, single key and optional required release.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class GeneratedTableContractAttribute(
    string tableName, string projection, string? primaryKey, string? catalogRelease) : Attribute
{
    public string TableName { get; } = tableName;
    public string Projection { get; } = projection;
    public string? PrimaryKey { get; } = primaryKey;
    public string? CatalogRelease { get; } = catalogRelease;
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class GeneratedTableToolAttribute(string operation) : Attribute
{
    public string Operation { get; } = operation;
}
