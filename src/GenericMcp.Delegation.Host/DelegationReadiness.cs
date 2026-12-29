using System.Net;
using System.Security.Authentication;
using Npgsql;

namespace GenericMcp.Delegation;

internal delegate Task VerifyCatalog(IHeaderDictionary? headers, CancellationToken ct);

internal static class ReadinessRegistration
{
    internal static void AddDelegationReadiness(this IServiceCollection services)
    {
        services.AddSingleton<DelegationReadiness>();
        services.AddHostedService(sp => sp.GetRequiredService<DelegationReadiness>());
    }

    internal static void UseDelegationReadiness(this WebApplication app) =>
        app.Use(app.Services.GetRequiredService<DelegationReadiness>().InvokeAsync);
}

internal sealed class IdentityResponseError(HttpResponseMessage response, TimeProvider clock)
    : HttpRequestException("Identity service unavailable.", null, response.StatusCode)
{
    internal TimeSpan? RetryAfter { get; } = response.Headers.RetryAfter?.Delta ??
        (response.Headers.RetryAfter?.Date - clock.GetUtcNow());
}

// One worker per host. Probe cancellation never cancels initialization or starts another synchronization.
internal sealed class DelegationReadiness(Settings cfg, VerifyCatalog catalog, State state, Vault vault,
    IIdentityGuard guard, TimeProvider clock, ILogger<DelegationReadiness> log, PersonalKeys? personal = null)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FastWindow = TimeSpan.FromSeconds(30);
    private static readonly System.Diagnostics.Metrics.Counter<long> Failures =
        Instrumentation.Metrics.CreateCounter<long>("mcp.delegation.reconciliation.failures");
    private static readonly System.Diagnostics.Metrics.Histogram<double> Duration =
        Instrumentation.Metrics.CreateHistogram<double>("mcp.delegation.initialization.duration", "ms");
    private readonly TaskCompletionSource firstWindow = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool initialized;
    private volatile bool stopping;
    private string Mode => cfg.Native ? "supabase" : "keycloak";

    private static bool Transient(Exception error)
    {
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
            if (cause is AuthenticationException) return false;
        return error switch
        {
            HttpRequestException { StatusCode: { } code } => code is HttpStatusCode.RequestTimeout or
                HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout ||
                code == HttpStatusCode.TooManyRequests && error is IdentityResponseError { RetryAfter: not null },
            HttpRequestException http => http.HttpRequestError is HttpRequestError.NameResolutionError or
                HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded,
            NpgsqlException db => db.IsTransient,
            TimeoutException or OperationCanceledException => true,
            _ => false
        };
    }

    internal static (bool Fast, TimeSpan Delay) Retry(Exception error, int attempt, TimeSpan elapsed, bool fast)
    {
        var minimum = error is IdentityResponseError { RetryAfter: { } retry } ? retry : TimeSpan.Zero;
        if (fast && elapsed < FastWindow && Transient(error))
        {
            var ms = attempt switch { 1 => 250, 2 => 500, 3 => 1000, _ => 2000 };
            var delay = TimeSpan.FromMilliseconds(ms + Random.Shared.Next(100));
            if (minimum > delay) delay = minimum;
            if (delay < FastWindow - elapsed) return (true, delay);
        }
        return (false, minimum > Interval ? minimum : Interval);
    }

    private static string Reason(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } code } => $"http_{(int)code}",
        HttpRequestException http => http.HttpRequestError.ToString(),
        NpgsqlException => "database",
        TimeoutException or OperationCanceledException => "timeout",
        _ => "validation"
    };

    private async Task Keys(Action<string> stage, CancellationToken ct)
    {
        stage("keys");
        await state.Check("keys", new { ids = vault.KeyIds }, ct, 503);
        if (!cfg.Personal) return;
        stage("pat_keys");
        await state.Check("pat_keys", new { ids = personal!.Ids }, ct, 503);
        if (!cfg.Portal) return;
        stage("portal_keys");
        await state.Check("portal_keys", new { ids = vault.KeyIds }, ct, 503);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var start = clock.GetTimestamp();
        using var deadline = new CancellationTokenSource(FastWindow, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);
        var fast = true;
        var attempt = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = Interval;
            var stage = "catalog";
            var ct = fast ? linked.Token : stoppingToken;
            try
            {
                attempt++;
                if (!initialized)
                {
                    await catalog(null, ct);
                    await Keys(s => stage = s, ct);
                }
                await guard.InitializeAsync(s => stage = s, ct);
                ct.ThrowIfCancellationRequested();
                if (!initialized)
                {
                    initialized = true;
                    firstWindow.TrySetResult();
                    var elapsed = clock.GetElapsedTime(start).TotalMilliseconds;
                    Duration.Record(elapsed, new KeyValuePair<string, object?>("mode", Mode));
                    log.LogInformation("Delegation initialized mode={Mode} attempts={Attempts} elapsedMs={Elapsed}",
                        Mode, attempt, (long)elapsed);
                    if (cfg.Native) return;
                    fast = false;
                }
                else if (attempt > 1)
                    log.LogInformation("Delegation reconciliation recovered attempts={Attempts}", attempt);
                attempt = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                var elapsed = clock.GetElapsedTime(start);
                (fast, delay) = Retry(error, attempt, elapsed, fast && !deadline.IsCancellationRequested);
                if (!fast) firstWindow.TrySetResult();
                Failures.Add(1, new("mode", Mode), new("stage", stage));
                log.LogWarning("Delegation {Phase} mode={Mode} stage={Stage} reason={Reason} attempt={Attempt} uptimeMs={Elapsed} retryMs={Delay}",
                    initialized ? "reconciliation" : "initialization", Mode, stage, Reason(error), attempt,
                    (long)elapsed.TotalMilliseconds, (long)delay.TotalMilliseconds);
            }
            // HTTP-date Retry-After can exceed the range of a single timer.
            while (delay > TimeSpan.FromDays(1))
            {
                await Task.Delay(TimeSpan.FromDays(1), clock, stoppingToken);
                delay -= TimeSpan.FromDays(1);
            }
            await Task.Delay(delay, clock, stoppingToken);
        }
    }

    internal async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var req = context.Request;
        if (context.Connection.LocalPort == 8080 || req.Method != "GET" || req.Path != "/healthz")
        {
            if (initialized && !stopping) await next(context);
            else context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var stage = "initialization";
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(2700), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, budget.Token);
        var ct = linked.Token;
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        try
        {
            if (!initialized) await firstWindow.Task.WaitAsync(TimeSpan.FromMilliseconds(1500), clock, ct);
            if (!initialized || stopping) return;
            stage = "catalog";
            await catalog(context.Response.Headers, ct);
            await guard.CheckReady(s => stage = s, ct);
            await Keys(s => stage = s, ct);
            if (!stopping && !ct.IsCancellationRequested) context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (Exception error)
        {
            if (!context.RequestAborted.IsCancellationRequested)
                log.LogWarning("Delegation unready mode={Mode} stage={Stage} reason={Reason}", Mode, stage, Reason(error));
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        stopping = true;
        firstWindow.TrySetResult();
        return base.StopAsync(cancellationToken);
    }
}
