using GenericMcp.Core;
using GenericMcp.Host;
using GenericMcp.Tools;

namespace GenericMcp.Tests;

public sealed class WriteRegistrationTests
{
    private static FeatureOptions Features(string? id = null) => new()
    {
        Extended = true, WriteAdapter = id, Crud = new() { Write = true }
    };

    [Fact]
    public void PlatformContainsOnlyDiscoveryWithoutAProjection()
    {
        var types = typeof(ToolCatalog).Assembly.GetTypes();
        Assert.DoesNotContain(types, t => t.Name is "OrdersTools" or "OrderWriteAdapter" or "OrderReceiptTools");
        var profile = ReadCatalog.Parse("""{"releaseId":"empty","tables":{},"views":{}}""");
        Assert.Equal(3, new ToolCatalog(new(), profile, types).Tools.Count);
    }

    [Fact]
    public void UnapprovedWritesHaveNeitherToolsNorReceipts()
    {
        var options = Features();
        var catalog = new ToolCatalog(options, null, [typeof(GenericMcp.Tools.Generated.OrdersTools)]);
        Assert.Null(catalog.Adapter);
        Assert.DoesNotContain(catalog.Entries, t => t.Operation is "row.insert" or "row.update" or "row.delete" or "receipt.read");
        Assert.Throws<InvalidOperationException>(() => new ToolCatalog(options, null, [], new OrderWriteAdapter()));
    }

    [Fact]
    public void MissingCompiledTableOrStrictReadProfileCannotExposeAdapter()
    {
        var options = Features(OrderWriteAdapter.Name);
        Assert.Throws<InvalidOperationException>(() => new ToolCatalog(options, null, [], new OrderWriteAdapter()));
        var profile = ReadCatalog.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "generic-candidate.json")));
        var catalog = new ToolCatalog(options, profile, [typeof(GenericMcp.Tools.Generated.OrdersTools)]);
        Assert.Null(catalog.Adapter);
        Assert.Equal(7, catalog.Tools.Count);
        Assert.Null(catalog.Find("get_order_operation"));
    }
}
