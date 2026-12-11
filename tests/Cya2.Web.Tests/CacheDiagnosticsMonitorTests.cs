using Cya2.Application.Services;
using Cya2.Application.Extensions;
using Cya2.Application.Interfaces;
using cya2.Services.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cya2.Web.Tests;

public sealed class CacheDiagnosticsMonitorTests
{
    [Fact]
    public void DiagnosticsSources_AreTheActualSingletonCacheInstances()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApplicationServices();
        using var provider = services.BuildServiceProvider();
        var sources = provider.GetServices<ICacheDiagnosticsSource>().ToArray();
        Assert.Equal(10, sources.Length);
        Assert.Contains(sources, source => ReferenceEquals(source, provider.GetRequiredService<IDonationDataCache>()));
        Assert.Contains(sources, source => ReferenceEquals(source, provider.GetRequiredService<IAccountingDataCache>()));
        Assert.Contains(sources, source => ReferenceEquals(source, provider.GetRequiredService<IHomeSummaryCache>()));
    }

    [Theory]
    [InlineData(null, 30)]
    [InlineData("15", 15)]
    public async Task PeriodicSnapshots_UseConfiguredInterval(string? setting, int expectedMinutes)
    {
        var clock = new ManualTimeProvider();
        var diagnostics = new RecordingDiagnostics();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CacheDiagnostics:IntervalMinutes"] = setting
        }).Build();
        using var monitor = new CacheDiagnosticsMonitor(config, diagnostics, clock, NullLogger<CacheDiagnosticsMonitor>.Instance);
        await monitor.StartAsync(default);
        await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), clock.Period);
        Assert.Empty(diagnostics.Events);
        clock.Tick();
        await diagnostics.Recorded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([CacheDiagnosticsEvent.Periodic], diagnostics.Events);
        await monitor.StopAsync(default);
    }

    [Theory]
    [InlineData("false", "30")]
    [InlineData("true", "0")]
    [InlineData("true", "invalid")]
    [InlineData("invalid", "30")]
    public async Task DisabledOrInvalidSettings_DoNotCreateTimer(string enabled, string interval)
    {
        var clock = new ManualTimeProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CacheDiagnostics:Enabled"] = enabled,
            ["CacheDiagnostics:IntervalMinutes"] = interval
        }).Build();
        using var monitor = new CacheDiagnosticsMonitor(config, new RecordingDiagnostics(), clock, NullLogger<CacheDiagnosticsMonitor>.Instance);
        await monitor.StartAsync(default);
        await monitor.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        await monitor.StopAsync(default);
        Assert.Null(clock.Period);
    }

    private sealed class RecordingDiagnostics : ICacheDiagnostics
    {
        public List<CacheDiagnosticsEvent> Events { get; } = [];
        public TaskCompletionSource Recorded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void LogSnapshot(CacheDiagnosticsEvent reason) { Events.Add(reason); Recorded.TrySetResult(); }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private TimerCallback? callback;
        private object? state;
        public TaskCompletionSource Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan? Period { get; private set; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            this.callback = callback;
            this.state = state;
            Period = period;
            Assert.Equal(period, dueTime);
            Created.TrySetResult();
            return new ManualTimer();
        }
        public void Tick() => callback!(state);
    }

    private sealed class ManualTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}