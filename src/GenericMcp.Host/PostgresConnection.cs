using Npgsql;

namespace GenericMcp;

// Shared source keeps the independent hosts on the same TLS policy without a host-to-host dependency.
internal static class PostgresConnection
{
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
