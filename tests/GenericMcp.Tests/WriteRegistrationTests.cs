using GenericMcp.Core;
using GenericMcp.Host;
using GenericMcp.Tools;
using Microsoft.Extensions.Configuration;

namespace GenericMcp.Tests;

public sealed class WriteRegistrationTests
{
    private static FeatureOptions Features(string? id = null) => new()
    {
        Extended = true, WriteAdapter = id, Crud = new() { Write = true }
    };

    [Fact]
    public void LegacyFlagMapsOnlyToTheCompiledAdapterAndRejectsConflictingFormats()
    {
        var config = new ConfigurationManager { ["Features:AtomicOrderWrites"] = "true" };
        var features = Features();
        BuildProfile.Configure(config, features);
        Assert.Equal("orders-v1", features.WriteAdapter);
        Assert.IsType<OrderWriteAdapter>(BuildProfile.Select(features));
        Assert.Throws<InvalidOperationException>(() => BuildProfile.Configure(config, Features("orders-v1")));
        config["Features:AtomicOrderWrites"] = "false";
        Assert.Throws<InvalidOperationException>(() => BuildProfile.Configure(config, Features("orders-v1")));
        Assert.Throws<InvalidOperationException>(() => BuildProfile.Configure(config, Features()));
    }

    [Fact]
    public void UnapprovedWritesHaveNeitherToolsNorReceipts()
    {
        var options = Features();
        var catalog = new ToolCatalog(options, null, [typeof(GenericMcp.Tools.Generated.OrdersTools)]);
        Assert.Null(catalog.Adapter);
        Assert.DoesNotContain(catalog.Entries, t => t.Operation is "row.insert" or "row.update" or "row.delete" or "receipt.read");
        Assert.Throws<InvalidOperationException>(() => BuildProfile.Configure(new ConfigurationManager(), options));
        options.WriteAdapter = "mcp_apply_order";
        Assert.Throws<InvalidOperationException>(() => BuildProfile.Select(options));
        options.WriteAdapter = OrderWriteAdapter.Name;
        options.WritePolicyVersion = 0;
        Assert.Throws<InvalidOperationException>(() => BuildProfile.Select(options));
    }

    [Fact]
    public void MissingCompiledTableOrStrictReadProfileCannotExposeAdapter()
    {
        var options = Features(OrderWriteAdapter.Name);
        Assert.Throws<InvalidOperationException>(() => new ToolCatalog(options, null, []));
        var profile = ReadCatalog.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "generic-candidate.json")));
        var catalog = new ToolCatalog(options, profile, [typeof(GenericMcp.Tools.Generated.OrdersTools)]);
        Assert.Null(catalog.Adapter);
        Assert.Equal(7, catalog.Tools.Count);
        Assert.Null(catalog.Find("get_order_operation"));
    }
}
