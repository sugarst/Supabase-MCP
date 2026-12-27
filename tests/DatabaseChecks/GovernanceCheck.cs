using System.Security.Cryptography;
using GenericMcp.Delegation;
using GenericMcp.Host;
using Npgsql;

internal static class GovernanceCheck
{
    // Hold the write lock until a second real connection is waiting to consume the same grant.
    internal static async Task Run(NpgsqlConnection db, NpgsqlConnectionStringBuilder connection)
    {
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var metadata = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using (var setup = new NpgsqlCommand($"""
            create role policy_fixture login inherit password '{password}';
            grant mcp_delegation_runtime to policy_fixture;
            alter role mcp_readonly login password '{metadata}';
            select verify(mcp_identity.apply_guarded('issue',pg_temp.payload('pending',6,3))='true','race fixture');
            """, db))
            await setup.ExecuteNonQueryAsync();

        var policy = new string('3', 64);
        var projection = new string('a', 64);
        var app = new NpgsqlConnectionStringBuilder(connection.ConnectionString)
            { Username = "policy_fixture", Password = password, ApplicationName = "one-grant" };
        var reader = new NpgsqlConnectionStringBuilder(connection.ConnectionString)
            { Username = "mcp_readonly", Password = metadata };
        await using var source = NpgsqlDataSource.Create(app.ConnectionString);
        var state = new PostgresState(source);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        const string id = "11111111-1111-1111-1111-111111111111";
        var query = new { environment = "fixture", policy, projection, subject = Vault.Hash(id) };
        var current = await state.Execute<CatalogStatus>("catalog", query, ct);
        if (current is not { Epoch: 6, Denied.Length: 0 }) throw new InvalidOperationException("Unexpected active revision.");
        var gate = new CatalogGate(reader.ConnectionString, "fixture", policy, projection);
        var request = new CapabilityRequest("fixture", id, "nested", true,
            ["generic__get_stock_items"], ["public.stock_items"], 6, policy, "inventory__check_stock", "fixture");
        await gate.CheckAsync(request, ct);
        async Task Denied(CapabilityRequest context)
        {
            try { await gate.CheckAsync(context, ct); }
            catch (UnauthorizedAccessException) { return; }
            throw new InvalidOperationException("Stale or blocked context accepted.");
        }
        await Denied(request with { Policy = new string('1', 64) });
        await Denied(request with { Environment = "different" });
        await Denied(request with { Epoch = null });
        await Denied(request with { Source = null });
        await using (var tx = await db.BeginTransactionAsync(ct))
        {
            await using var revoke = new NpgsqlCommand("""
                select mcp_private.set_catalog_block('fixture','tool','inventory__check_stock',true,'RACE-1',6)
                """, db, tx);
            await revoke.ExecuteNonQueryAsync(ct);
            var waiting = state.Try("consume", new
            {
                environment = "fixture", policy, epoch = 6L, id = "22222222-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                digest = "pending", principal = "governed", login = "bound"
            }, ct);
            await using var blocked = new NpgsqlCommand("""
                select exists(select from pg_stat_activity where application_name='one-grant'
                    and pg_backend_pid()=any(pg_blocking_pids(pid)))
                """, db, tx);
            while (await blocked.ExecuteScalarAsync(ct) is not true)
            {
                if (waiting.IsCompleted) throw new InvalidOperationException("Consumption bypassed the release lock.");
                await using var refresh = new NpgsqlCommand("select pg_stat_clear_snapshot()", db, tx);
                await refresh.ExecuteNonQueryAsync(ct);
                await Task.Delay(10, ct);
            }
            await tx.CommitAsync(ct);
            if (await waiting) throw new InvalidOperationException("Stale grant consumed after block committed.");
        }
        await Denied(request);
        await Denied(request with { Epoch = 7 });
        var direct = request with { Epoch = 7, Kind = "direct", Source = null };
        await gate.CheckAsync(direct, ct);
        await using (var revoke = new NpgsqlCommand("""
            select verify((select consumed_at is null from mcp_identity.grants where digest='pending'),'old grant not consumed');
            select mcp_private.set_catalog_block('fixture','resource','public.stock_items',true,'EM-3',7);
            """, db))
            await revoke.ExecuteNonQueryAsync(ct);
        await Denied(direct with { Epoch = 8 });
        await using (var revoke = new NpgsqlCommand("""
            select mcp_private.set_catalog_block('fixture','subject',@subject,true,'EM-4',8);
            """, db))
        {
            revoke.Parameters.AddWithValue("subject", query.subject);
            await revoke.ExecuteNonQueryAsync(ct);
        }
        await Denied(direct with { Epoch = 9, Resources = [], Tools = ["generic__list_tables"] });
        var denied = await state.Execute<CatalogStatus>("catalog", query, ct);
        if (denied is not { Epoch: 9 } || !denied.Denied.Contains("subject"))
            throw new InvalidOperationException("Subject denial missing.");
        Console.WriteLine("PASS concurrent revoke/consume and independent final Generic authorization");
    }
}
