using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using GenericMcp.Core.Auditing;
using GenericMcp.Host;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

internal static class DeliveryCheck
{
    // Consume data, never scripts, from the same rehearsal as the offline Kustomize checks.
    // This runs only in DatabaseChecks' disposable inventory database.
    internal static async Task Run(NpgsqlConnection db, NpgsqlConnectionStringBuilder connection, string output)
    {
        var directory = Directory.EnumerateDirectories(output, "rehearsal-*").Single();
        var report = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "review.json")))!;
        var steps = report["profiles"]!["inventory-only"]!.AsArray();
        if (!report["offlineOnly"]!.GetValue<bool>() || steps.Count != 3)
            throw new InvalidOperationException("Expected the offline inventory sequence.");

        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using (var role = new NpgsqlCommand($"""
            create role mcp_audit_login login inherit password '{password}';
            grant mcp_audit_writer to mcp_audit_login;
            """, db))
            await role.ExecuteNonQueryAsync();
        var config = new NpgsqlConnectionStringBuilder(connection.ConnectionString)
            { Username = "mcp_audit_login", Password = password };
        await using var sink = new PostgresAuditSink(config.ConnectionString,
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), true,
            new LoggingAuditSink(NullLogger<LoggingAuditSink>.Instance));
        var trace = ActivityTraceId.CreateRandom().ToString();
        var generic = Guid.NewGuid();
        var business = new ReadAuditResult(Guid.NewGuid(), trace, ActivitySpanId.CreateRandom().ToString(),
            new string('A', 64), 1, "ok");
        var denied = business with { CallId = Guid.NewGuid(), TraceId = ActivityTraceId.CreateRandom().ToString(), Outcome = "denied" };

        for (var revision = 1; revision <= steps.Count; revision++)
        {
            var plan = steps[revision-1]!["plan"]!;
            var record = plan["record"]!.DeepClone();
            if (!plan["dirty"]!.GetValue<bool>() || record["environment"]!.GetValue<string>() != "rehearsal" ||
                record["revision"]!.GetValue<int>() != revision)
                throw new InvalidOperationException("Unexpected rehearsal step.");
            record["planSha256"] = plan["planSha256"]!.DeepClone();
            record["businessApproval"] = "FIXTURE-B";
            record["dataApproval"] = "FIXTURE-D";
            await using var publish = new NpgsqlCommand("""
                set role mcp_catalog_publisher;
                select verify(mcp_private.publish_catalog(@record::jsonb)=@revision,'activate rendered plan');
                reset role;
                select verify((select exposed and not allow_write from public.mcp_exposed_tables
                    where table_name='stock_items'),'visibility');
                select verify((select count(*)=1 from mcp_private.catalog_releases
                    where environment='rehearsal' and revision=@revision and retired_at is null
                    and plan_sha256=@plan),'release evidence');
                """, db);
            publish.Parameters.AddWithValue("record", record.ToJsonString());
            publish.Parameters.AddWithValue("revision", revision);
            publish.Parameters.AddWithValue("plan", record["planSha256"]!.GetValue<string>());
            await publish.ExecuteNonQueryAsync();

            if (revision != 2) continue;
            await using var register = new NpgsqlCommand("insert into mcp_private.audit_workloads values ('inventory','check_stock')", db);
            await register.ExecuteNonQueryAsync();
            await sink.WriteAsync(new AuditRecord("get_stock_items", "fixture", "a", null, true, 1, null, DateTimeOffset.UtcNow)
                { TraceId = trace, CallId = generic, Issuer = "fixture" });
            await sink.RecordWorkloadAsync("inventory", "check_stock", business, default);
            await sink.RecordWorkloadAsync("inventory", "check_stock", denied, default);
        }
        await using (var retire = new NpgsqlCommand("delete from mcp_private.audit_workloads where service='inventory' and tool='check_stock'", db))
            await retire.ExecuteNonQueryAsync();
        try
        {
            await sink.RecordWorkloadAsync("inventory", "check_stock", business with { CallId = Guid.NewGuid() }, default);
            throw new InvalidOperationException("Retired audit writer accepted.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege) { }

        await using var check = new NpgsqlCommand("""
            set role mcp_audit_reader;
            select verify((select count(*)=2 and count(*) filter(where service='generic'
                    and tool='get_stock_items' and call_id=@generic)=1 and count(*) filter(where service='inventory'
                    and tool='check_stock' and call_id=@business)=1
                from mcp_private.audit_events where trace_id=@trace and phase='result'
                    and actor_ref is not null and outcome='ok'), 'paired audit after retirement');
            select verify((select count(*)=1 and bool_and(service='inventory' and tool='check_stock'
                    and call_id=@denied and outcome='denied' and actor_ref is not null)
                from mcp_private.audit_events where trace_id=@rejected), 'denial without downstream result');
            select verify((select count(*)=3 and count(retired_at)=2 from mcp_private.catalog_releases
                where environment='rehearsal'), 'release history');
            reset role;
            """, db);
        check.Parameters.AddWithValue("trace", trace);
        check.Parameters.AddWithValue("generic", generic);
        check.Parameters.AddWithValue("business", business.CallId);
        check.Parameters.AddWithValue("denied", denied.CallId);
        check.Parameters.AddWithValue("rejected", denied.TraceId);
        await check.ExecuteNonQueryAsync();
        Console.WriteLine("PASS rendered inventory plans, visibility, paired audit, denial and retirement");
    }
}
