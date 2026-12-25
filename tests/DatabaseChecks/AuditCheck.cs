using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Host;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

internal static class AuditCheck
{
    // Use the actual append-only login, guard and SQL function. Simulate a transport failure after COMMIT.
    internal static async Task Run(NpgsqlConnection db, NpgsqlConnectionStringBuilder connection)
    {
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using (var grant = new NpgsqlCommand($"""
            create role mcp_audit_login login inherit password '{password}';
            grant mcp_audit_writer to mcp_audit_login;
            update public.mcp_exposed_tables set allow_write=true where table_name='orders';
            """, db))
            await grant.ExecuteNonQueryAsync();
        var config = new NpgsqlConnectionStringBuilder(connection.ConnectionString)
            { Username = "mcp_audit_login", Password = password };
        await using var sink = new PostgresAuditSink(config.ConnectionString,
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), true,
            new LoggingAuditSink(NullLogger<LoggingAuditSink>.Instance));
        using var limiter = new ToolRateLimiter(Options.Create(new RateLimitOptions()));
        var guard = new ToolGuard(sink, limiter);
        var user = await new PlatformCheck().ValidateAsync("fixture");
        foreach (var lost in new[] { false, true })
        {
            using var trace = new Activity("db-check").SetIdFormat(ActivityIdFormat.W3C).Start();
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(11));
            var operation = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nonce)));
            try
            {
                await guard.RunAsync("insert_orders", user, null, false, async ct =>
                {
                    await using var cmd = new NpgsqlCommand("""
                        begin;
                        set local session authorization mcp_gateway;
                        set local role authenticated;
                        set local request.jwt.claims='{"sub":"11111111-1111-1111-1111-111111111111","iss":"fixture","tenant_id":"a"}';
                        select public.mcp_apply_order(@nonce,'insert_orders','{"amount":42}', '');
                        commit;
                        """, db);
                    cmd.Parameters.AddWithValue("nonce", nonce);
                    await cmd.ExecuteNonQueryAsync(ct);
                    return lost ? throw new IOException("Simulated lost response.") : "ok";
                }, confirmationId: nonce);
            }
            catch (IOException ex) when (lost && ex.Message == "Simulated lost response.") { }

            await using var check = new NpgsqlCommand("""
                select verify((select count(*)=1 from mcp_private.order_reconciliation v
                    where v.operation_id=@op and v.trace_id=@trace and v.status=@status and v.result=@result
                      and (select count(*)=2 from mcp_private.audit_events e where e.service='generic'
                         and e.tool=v.tool and e.call_id=v.call_id and e.confirmation_ref=v.operation_id
                         and e.trace_id=v.trace_id)
                      and exists(select from mcp_private.open_intents p
                          where p.call_id=v.call_id and p.service='generic')=@lost), 'guard to database reconciliation');
                """, db);
            check.Parameters.AddWithValue("op", operation);
            check.Parameters.AddWithValue("trace", trace.TraceId.ToString());
            check.Parameters.AddWithValue("lost", lost);
            check.Parameters.AddWithValue("status", lost ? "review_result" : "matched");
            check.Parameters.AddWithValue("result", lost ? "outcome_unknown" : "ok");
            await check.ExecuteNonQueryAsync();
        }
        Console.WriteLine("PASS durable audit by operation, call and trace for success and lost response");
    }
}
