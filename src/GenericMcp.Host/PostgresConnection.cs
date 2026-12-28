using Npgsql;

namespace GenericMcp;

// Shared source keeps the independent hosts on the same TLS policy without a host-to-host dependency.
internal static class PostgresConnection
{
    // External deployments bind the non-secret target in the approved runtime plan.
    // Connection strings in individual Secrets must agree, including the audit login.
    internal static void VerifyTarget(NpgsqlConnectionStringBuilder connection, string? host, string? port, string? database)
    {
        if (host == null && port == null && database == null) return;
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(database) ||
            connection.Host != host || connection.Database != database ||
            connection.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) != port ||
            connection.SslMode != SslMode.VerifyFull)
            throw new InvalidOperationException("Database connection does not match the approved foundation.");
    }

    internal static NpgsqlConnectionStringBuilder Configure(string value, bool development = false)
    {
        var options = new NpgsqlConnectionStringBuilder(value);
        if (options.GssEncryptionMode == GssEncryptionMode.Require)
            throw new InvalidOperationException("This deployment requires TLS and cannot require GSS encryption.");
        if (!development && options.SslMode != SslMode.VerifyFull)
            throw new InvalidOperationException("PostgreSQL connections require SSL Mode=VerifyFull.");
        options.GssEncryptionMode = GssEncryptionMode.Disable;
        return options;
    }
}
