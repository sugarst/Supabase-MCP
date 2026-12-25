namespace GenericMcp.Delegation;

// A clean platform build has no implicit tools, credentials or legacy endpoint.
internal static partial class Compatibility
{
    internal static readonly HashSet<string> Reads = new(StringComparer.Ordinal);
    internal static readonly HashSet<string> Writes = new(StringComparer.Ordinal);
    internal static readonly HashSet<string> Receipts = new(StringComparer.Ordinal);
    internal static readonly Dictionary<string, string> Keys = new(StringComparer.Ordinal);

    static Compatibility() => Register();
    static partial void Register();

    internal static string DefaultKey(string service) =>
        Keys.GetValueOrDefault(service, service.ToUpperInvariant() + "_WORKLOAD_KEY");

    internal static void Check(IConfiguration config, bool enforce)
    {
        if (!enforce && Reads.Count == 0)
            throw new InvalidOperationException("This build requires an approved release in enforce mode.");
        foreach (var (service, legacy) in Keys)
            if (config[legacy] != null && config[service.ToUpperInvariant() + "_WORKLOAD_KEY"] != null)
                throw new InvalidOperationException("Choose one workload credential format.");
    }
}
