namespace GenericMcp.Tools;

/// <summary>Marks a generated read method for registration by the public host.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class GeneratedTableReadAttribute(string tableName) : Attribute
{
    public string TableName { get; } = tableName;

    public bool IsExport { get; init; }
}
