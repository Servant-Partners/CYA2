using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Cya2.Application.Diagnostics;

public sealed class LoadTiming : IDisposable
{
    private readonly ILogger logger;
    private readonly string operation;
    private readonly long started = Stopwatch.GetTimestamp();
    private long previous;

    public LoadTiming(ILogger logger, string operation)
    {
        this.logger = logger;
        this.operation = operation;
        previous = started;
        Mark("started");
    }

    public void Mark(string phase)
    {
        var now = Stopwatch.GetTimestamp();
        logger.LogInformation("Load timing: operation={Operation}, phase={Phase}, phaseMs={PhaseMs:F1}, elapsedMs={ElapsedMs:F1}",
            operation, phase, Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds,
            Stopwatch.GetElapsedTime(started, now).TotalMilliseconds);
        previous = now;
    }

    public void Dispose() => Mark("finished");
}