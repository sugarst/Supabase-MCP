using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace GenericMcp.Delegation;

internal static class Instrumentation
{
    internal const string Name = "GenericMcp.Delegation";
    internal static readonly ActivitySource Traces = new(Name);
    // Local, opt-in profiling. Phase names are constants, never client input.
    internal static bool Profile { get; set; }
    internal static readonly Meter Metrics = new(Name);
    private static readonly Histogram<double> Dependency = Metrics.CreateHistogram<double>(
        "mcp.delegation.dependency.duration", "ms");

    // Never attach URLs, subjects, headers or bodies to traces.
    internal sealed class Timing(string phase) : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly Activity? _span = Traces.StartActivity(phase, ActivityKind.Client);

        public void Dispose()
        {
            _span?.Dispose();
            var elapsed = Stopwatch.GetElapsedTime(_start);
            if (Profile) Console.WriteLine($"mcp_phase {phase} {elapsed.Ticks / 10}");
            Dependency.Record(elapsed.TotalMilliseconds,
                new KeyValuePair<string, object?>("phase", phase));
        }
    }
}
