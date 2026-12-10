using System.Diagnostics;

namespace cya2.Middleware;

public sealed class ReportingResponseTimingMiddleware(RequestDelegate next, ILogger<ReportingResponseTimingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.Equals("/donations", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.Equals("/expenses", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.Equals("/donors", StringComparison.OrdinalIgnoreCase))
        {
            var started = Stopwatch.GetTimestamp();
            var path = context.Request.Path.Value;
            context.Response.OnCompleted(() =>
            {
                logger.LogInformation("Reporting HTTP response completed: path={Path}, status={StatusCode}, elapsedMs={ElapsedMs:F1}",
                    path, context.Response.StatusCode, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return Task.CompletedTask;
            });
        }
        await next(context);
    }
}