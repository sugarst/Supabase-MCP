using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Npgsql;

// Use an entirely new cluster per scenario, including new roles. Never accept a target DSN.
var root = new DirectoryInfo(AppContext.BaseDirectory);
while (root != null && !File.Exists(Path.Combine(root.FullName, "GenericMcp.slnx"))) root = root.Parent;
if (root == null) throw new InvalidOperationException("Run from the source checkout.");
var bin = Environment.GetEnvironmentVariable("MCP_PG_BIN") ?? throw new InvalidOperationException("Set MCP_PG_BIN.");
var migration = Path.Combine(root.FullName, "docs", "migrations");
foreach (var scenario in new[] { "inventory", "extension", "upgrade", "governed" })
{
    var temp = Directory.CreateTempSubdirectory("mcp-db-");
    var data = Path.Combine(temp.FullName, "pgdata");
    var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var pw = Path.Combine(temp.FullName, "init-password");
    var started = false;
    try
    {
        await File.WriteAllTextAsync(pw, password + "\n");
        await Run("initdb", "-D", data, "--no-sync", "--locale=C", "-E", "UTF8", "-U", "postgres",
            "--auth=scram-sha-256", "--pwfile=" + pw);
        File.Delete(pw);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var options = $"-h 127.0.0.1 -p {port} -c fsync=off -c jit=off";
        if (!OperatingSystem.IsWindows()) options += " -k " + temp.FullName;
        await Run("pg_ctl", "-D", data, "-l", Path.Combine(temp.FullName, "server.log"), "-o", options, "-w", "start");
        started = true;
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = port, Database = "postgres", Username = "postgres",
            Password = password, Pooling = false, SslMode = SslMode.Disable
        };
        await using var db = new NpgsqlConnection(connection.ConnectionString);
        await db.OpenAsync();
        async Task Sql(string file)
        {
            var path = Path.GetFullPath(Path.Combine(migration, file));
            try
            {
                var sql = await File.ReadAllTextAsync(path);
                if (file.EndsWith("install.sql", StringComparison.Ordinal))
                {
                    foreach (var line in sql.Split('\n').Select(s => s.Trim()))
                    {
                        if (line.StartsWith(@"\ir ", StringComparison.Ordinal))
                            await Sql(Path.Combine(Path.GetDirectoryName(path)!, line[4..]));
                        else if (!(line == "" || line.StartsWith("--") || line == @"\set ON_ERROR_STOP on"))
                            throw new InvalidOperationException("Unexpected install directive.");
                    }
                    return;
                }
                await using var cmd = new NpgsqlCommand(sql, db);
                await cmd.ExecuteNonQueryAsync();
            }
            catch (PostgresException ex)
            {
                Console.Error.WriteLine($"{file}: {ex.SqlState} {ex.MessageText} {ex.Where}");
                throw;
            }
        }

        const string tests = "../../tests/DatabaseChecks/";
        await Sql(tests + "provider.sql");
        if (scenario == "governed")
        {
            foreach (var line in File.ReadLines(Path.Combine(migration, "platform", "install.sql")))
                if (line.StartsWith(@"\ir ", StringComparison.Ordinal) && !line.EndsWith("/024_identity_guard.sql", StringComparison.Ordinal) &&
                    !line.EndsWith("/025_personal_tokens.sql", StringComparison.Ordinal) &&
                    !line.EndsWith("/026_portal_sessions.sql", StringComparison.Ordinal) &&
                    !line.EndsWith("/027_delegation_reservations.sql", StringComparison.Ordinal))
                    await Sql(Path.Combine("platform", line[4..].Trim()));
            await Sql(tests + "governance.sql");
            await Sql("024_identity_guard.sql");
            await Sql("025_personal_tokens.sql");
            await Sql("026_portal_sessions.sql");
            await Sql("027_delegation_reservations.sql");
            await Sql(tests + "after-governed.sql");
            await Sql(tests + "personal-tokens.sql");
            await Sql(tests + "portal.sql");
            Console.WriteLine("PASS identity cutover with pre-existing catalog, blocks and pending grant");
            continue;
        }
        if (scenario == "upgrade")
        {
            foreach (var file in new[] { "001_exposed_tables", "002_readonly_role", "003_rls_policies",
                "005_read_only_launch", "optional/006_select_rows", "optional/007_order_writes", "009_tool_rbac",
                "010_audit_events", "011_audit_lifecycle", "012_identity_bindings", "013_delegation_sessions",
                "014_delegation_grants", "015_delegation_lifecycle", "optional/016_atomic_order_writes",
                "017_binding_recovery", "018_workload_audit", "optional/019_order_receipt",
                "020_identity_upgrade", "021_workload_tools" })
            {
                if (file == "001_exposed_tables") await Sql(tests + "historical-table.sql");
                await Sql(file + ".sql");
            }
            await Sql(tests + "before-upgrade.sql");
            await Sql("022_platform_upgrade.sql");
            await Sql("023_catalog_governance.sql");
            await Sql("024_identity_guard.sql");
            await Sql("025_personal_tokens.sql");
            await Sql("026_portal_sessions.sql");
            await Sql("027_delegation_reservations.sql");
            await Sql(tests + "after-upgrade.sql");
        }
        else
        {
            await Sql("platform/install.sql");
            await Sql(tests + "empty.sql");
            if (scenario == "inventory")
            {
                await Sql("../../samples/InventoryMcp/database/stock-read.sql");
                await Sql(tests + "inventory.sql");
                await PlatformCheck.Run(db, connection, root.FullName);
            }
            else
            {
                await Sql("../../samples/OrderExtension/database/order-read.sql");
                await Sql("../../samples/OrderExtension/database/order-permissions.sql");
                await Sql("optional/016_atomic_order_writes.sql");
                await Sql("optional/019_order_receipt.sql");
            }
        }
        if (scenario != "inventory")
        {
            await Sql("../../samples/OrderExtension/database/order-reconciliation.sql");
            await Sql(tests + "writes.sql");
            await Sql(tests + "reconciliation.sql");
            await AuditCheck.Run(db, connection);
        }
        await Sql(tests + "identity-guard.sql");
        await Sql(tests + "personal-tokens.sql");
        await Sql(tests + "portal.sql");
        await Sql(tests + "audit.sql");
        await Sql(tests + "governance.sql");
        await GovernanceCheck.Run(db, connection);
        if (scenario == "inventory" && Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT") is { Length: > 0 } output)
            await DeliveryCheck.Run(db, connection, output);
        Console.WriteLine("PASS catalog activation, rollback, old grants, persistent blocks and role separation");
        Console.WriteLine($"PASS PostgreSQL {db.PostgreSqlVersion} {scenario}");
    }
    finally
    {
        if (started || File.Exists(Path.Combine(data, "postmaster.pid")))
            await Run("pg_ctl", "-D", data, "-m", "fast", "-w", "stop");
        if (temp.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
            temp.Name.StartsWith("mcp-db-", StringComparison.Ordinal))
            temp.Delete(recursive: true);
    }

    async Task Run(string command, params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(bin, command + (OperatingSystem.IsWindows() ? ".exe" : "")))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = temp.FullName
        };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException(command);
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"{command} exited with {process.ExitCode}");
    }
}
