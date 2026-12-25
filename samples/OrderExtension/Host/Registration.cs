using GenericMcp.Core;
using GenericMcp.Tools;

namespace GenericMcp.Host;

internal static partial class BuildProfile
{
    static partial void Register(Dictionary<string, IWriteAdapter> adapters)
    {
        var adapter = new OrderWriteAdapter();
        adapters.Add(adapter.Id, adapter);
    }

    static partial void Migrate(IConfiguration config, FeatureOptions features)
    {
        var legacy = config.GetValue<bool?>("Features:AtomicOrderWrites");
        if (legacy == null) return;
        if (features.WriteAdapter != null)
            throw new InvalidOperationException("Configure either the legacy switch or WriteAdapter.");
        if (legacy.Value) features.WriteAdapter = OrderWriteAdapter.Name;
    }

    static partial void RegisterAudit(IConfiguration config, Action<string, string, string> add)
    {
        if (config["Audit:OrderIngressKey"] is { } key) add("order", "check_order", key);
    }
}
