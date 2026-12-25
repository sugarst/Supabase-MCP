using GenericMcp.Core;
using GenericMcp.Tools;

namespace GenericMcp.Host;

internal static partial class BuildProfile
{
    // Statically linked extensions only. Never resolve a type or RPC name supplied in configuration.
    private static readonly Dictionary<string, IWriteAdapter> Adapters = new(StringComparer.Ordinal);

    static BuildProfile() => Register(Adapters);
    static partial void Register(Dictionary<string, IWriteAdapter> adapters);
    static partial void Migrate(IConfiguration config, FeatureOptions features);
    static partial void RegisterAudit(IConfiguration config, Action<string, string, string> add);

    internal static void AddLegacyAudit(IConfiguration config, Action<string, string, string> add) =>
        RegisterAudit(config, add);

    internal static void Configure(IConfiguration config, FeatureOptions features)
    {
        Migrate(config, features);
        if (features.Extended && features.Crud.Write && Select(features) == null)
            throw new InvalidOperationException("Writing requires an approved, compiled adapter.");
    }

    internal static IWriteAdapter? Select(FeatureOptions features)
    {
        if (!features.Extended || !features.Crud.Write || features.WriteAdapter == null) return null;
        if (features.WritePolicyVersion <= 0 || !Adapters.TryGetValue(features.WriteAdapter, out var adapter))
            throw new InvalidOperationException("Unknown write adapter or invalid policy version.");
        return adapter;
    }
}
