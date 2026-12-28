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
foreach (var scenario in new[] { "inventory", "extension", "governed", "nonempty" })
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
            Password = password, Pooling = false, SslMode = SslMode.Disable,
            // This isolated loopback fixture authenticates with SCRAM and has no Kerberos service.
            GssEncryptionMode = GssEncryptionMode.Disable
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
        if (scenario == "nonempty")
        {
            await using var marker = new NpgsqlCommand("create table public.existing(id int)", db);
            await marker.ExecuteNonQueryAsync();
            try
            {
                await Sql("platform/install.sql");
                throw new InvalidOperationException("Nonempty database accepted.");
            }
            catch (PostgresException e) when (e.SqlState=="P0001" && e.MessageText=="Expected an empty application database") { }
            await using var untouched = new NpgsqlCommand("select to_regnamespace('mcp_identity') is null and not exists(select from pg_roles where rolname='mcp_readonly')", db);
            if (await untouched.ExecuteScalarAsync() is not true) throw new InvalidOperationException("Partial installation.");
            Console.WriteLine("PASS rejected nonempty database before installation");
            continue;
        }
        await Sql("platform/install.sql");
        await Sql(tests + "empty.sql");
        if (scenario == "inventory")
        {
            await Sql("../../samples/InventoryMcp/database/stock-read.sql");
            await Sql(tests + "inventory.sql");
            await PlatformCheck.Run(db, connection, root.FullName);
        }
        if (scenario == "extension")
        {
            await Sql("../../tests/fixtures/orders/database/order-read.sql");
            await Sql("../../tests/GenericMcp.Tests/read_only_migration_regression.sql");
            await Sql("../../tests/fixtures/orders/database/order-permissions.sql");
            await Sql("../../tests/fixtures/orders/database/atomic-writes.sql");
            await Sql("../../tests/fixtures/orders/database/receipt.sql");
            await Sql("../../tests/fixtures/orders/database/order-reconciliation.sql");
            await Sql(tests + "writes.sql");
            await Sql(tests + "reconciliation.sql");
            await AuditCheck.Run(db, connection);
        }
        await Sql(tests + "governance.sql");
        await Sql(tests + "identity-guard.sql");
        await Sql(tests + "personal-tokens.sql");
        await Sql(tests + "portal.sql");
        await Sql(tests + "audit.sql");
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
