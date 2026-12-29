using System.Text;
using System.Text.Json;

namespace GenericMcp.Delegation;

internal static class LivePolicy
{
    internal static CatalogFiles<ReleasePolicy> Create(IConfiguration config)
    {
        if (config["CATALOG_MODE"] != "enforce" || config["CATALOG_FILE"] is not { Length: > 0 } file ||
            config.GetValue<bool>("ENABLE_MRTR") ||
            !Uri.TryCreate(config["CAPABILITIES"], UriKind.Absolute, out var api) ||
            !Uri.TryCreate(config["GENERIC"], UriKind.Absolute, out var backend) ||
            api.Scheme != "https" || backend.Scheme != "https" || api.Authority != backend.Authority ||
            api.AbsolutePath != "/internal/capabilities" || backend.AbsolutePath != "/mcp" ||
            api.Query + api.Fragment + api.UserInfo + backend.Query + backend.UserInfo + backend.Fragment != "")
            throw new InvalidOperationException("Invalid governed endpoint.");

        return new CatalogFiles<ReleasePolicy>(Path.GetDirectoryName(Path.GetFullPath(file))!, (text, data) =>
        {
            var policy = ReleasePolicy.Parse(Encoding.UTF8.GetBytes(text));
            using var json = JsonDocument.Parse(data);
            var tables = json.RootElement.GetProperty("tables");
            if (policy.Metadata == null || !policy.Metadata.Keys.ToHashSet(StringComparer.Ordinal)
                .SetEquals(tables.EnumerateObject().Select(t => t.Name)) ||
                policy.Direct.Length != 3 + tables.EnumerateObject().Sum(t =>
                    t.Value.GetProperty("operations").EnumerateObject().Count()))
                throw new InvalidDataException("Incomplete catalog metadata.");
            foreach (var item in policy.Direct.Where(d => d.Operation != "metadata"))
            {
                var name = item.Resource[7..];
                var expected = "generic__" + item.Operation[4..] + "_" + name +
                    (item.Operation == "row.export" ? "_csv" : "");
                if (item.Tool != expected || !tables.TryGetProperty(name, out var table) ||
                    !table.GetProperty("operations").TryGetProperty(item.Operation, out _))
                    throw new InvalidDataException("Unbound data rule.");
            }
            return policy;
        }, version => new Settings(config, version).Validate(),
            policy => CatalogVerifiers.Load("/proofs", policy.Rules.Select(r => r.Service)));
    }

    private static Task<CatalogVersion<ReleasePolicy>> Resolve(Settings settings, CatalogFiles<ReleasePolicy> files,
        State state, CancellationToken token) =>
        files.ResolveAsync(async (v, ct) =>
            await state.Execute<CatalogStatus>("catalog", new
            {
                environment = settings.EnvironmentName, policy = v.Policy, projection = v.Projection, subject = new string('0', 64)
            }, ct) is { Epoch: > 0, Denied: not null }, token);

    internal static VerifyCatalog Verifier(Settings settings, CatalogFiles<ReleasePolicy> files, State state) =>
        async (headers, ct) =>
        {
            var current = await Resolve(settings, files, state, ct);
            if (headers != null) files.Report(headers, current);
        };

    internal static void UseLivePolicy(this WebApplication app, Settings settings, CatalogFiles<ReleasePolicy> files)
    {
        var state = app.Services.GetRequiredService<State>();
        app.Use(async (context, next) =>
        {
            try
            {
                settings.Pin(await Resolve(settings, files, state, context.RequestAborted));
            }
            catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
            {
                settings.Pin(null);
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            try { await next(context); }
            finally { settings.Pin(null); }
        });
    }
}
