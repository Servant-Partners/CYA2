using Cya2.Application.Services;

namespace cya2.Services.Diagnostics;

public sealed class CacheDiagnosticsMonitor(
    IConfiguration configuration,
    ICacheDiagnostics diagnostics,
    TimeProvider timeProvider,
    ILogger<CacheDiagnosticsMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var enabledSetting = configuration["CacheDiagnostics:Enabled"];
        if (enabledSetting is not null && !bool.TryParse(enabledSetting, out _))
        {
            logger.LogWarning("Periodic cache diagnostics disabled: Enabled must be true or false.");
            return;
        }
        if (enabledSetting is not null && !bool.Parse(enabledSetting)) return;

        var intervalSetting = configuration["CacheDiagnostics:IntervalMinutes"];
        var minutes = 30;
        if ((intervalSetting is not null && !int.TryParse(intervalSetting, out minutes)) || minutes is < 1 or > 1440)
        {
            logger.LogWarning("Periodic cache diagnostics disabled: interval must be between 1 and 1440 minutes.");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(minutes), timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                diagnostics.LogSnapshotSafely(CacheDiagnosticsEvent.Periodic, logger);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}