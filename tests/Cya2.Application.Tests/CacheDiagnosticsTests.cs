using Cya2.Application.Models;
using Cya2.Application.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cya2.Application.Tests;

public sealed class CacheDiagnosticsTests
{
    [Fact]
    public async Task FactSnapshots_CountRetainedRowsAndResetAfterInvalidation()
    {
        var date = new DateTime(2026, 1, 1);
        var donationKey = new DonationDataCacheKey(1, 1, date, date);
        var donation = new DonationCacheRecord(1, 2, "private donor", date, 5, null, "private fund", "private account", null, null, false);
        var donationCache = new DonationDataCache(NullLogger<DonationDataCache>.Instance);
        await donationCache.GetOrCreateAsync(donationKey, _ => Task.FromResult(new DonationDataCacheEntry(donationKey, [donation, donation], [], date)));
        Assert.Equal(new CacheSizeSnapshot("shared-donations", 1, 2, 768), donationCache.GetSizeSnapshot());

        var accountingKey = new AccountingDataCacheKey(1, "private class", "private number", 1, date, date);
        var accounting = new AccountingCacheRecord(1, date, "private", 5, "private", "private", "private", "private");
        var accountingCache = new AccountingDataCache(NullLogger<AccountingDataCache>.Instance);
        await accountingCache.GetOrCreateAsync(accountingKey, _ => Task.FromResult(new AccountingDataCacheEntry(accountingKey, [accounting], date)));
        Assert.Equal(new CacheSizeSnapshot("shared-accounting", 1, 1, 384), accountingCache.GetSizeSnapshot());

        var overflow = new UserDonationDataCache();
        var overflowKey = new UserDonationDataCacheKey("private user", 1, 1);
        await overflow.AddCoverageAsync(overflowKey, date, date, _ => Task.FromResult(new UserDonationDataCacheEntry(overflowKey, [], [donation], [], date)));
        Assert.Equal(new CacheSizeSnapshot("overflow-donations", 1, 1), overflow.GetSizeSnapshot());
        var accountingOverflow = new UserAccountingDataCache();
        var accountingOverflowKey = new UserAccountingDataCacheKey("private user", 1, "private class", "private number", 1);
        await accountingOverflow.AddCoverageAsync(accountingOverflowKey, date, date, _ => Task.FromResult(new UserAccountingDataCacheEntry(accountingOverflowKey, [], [accounting], date)));
        Assert.Equal(new CacheSizeSnapshot("overflow-accounting", 1, 1), accountingOverflow.GetSizeSnapshot());
        overflow.RemoveUser("private user");
        accountingOverflow.InvalidateAll();
        donationCache.InvalidateAll();
        accountingCache.InvalidateAll();
        Assert.Equal(new CacheSizeSnapshot("overflow-donations", 0, 0), overflow.GetSizeSnapshot());
        Assert.Equal(new CacheSizeSnapshot("overflow-accounting", 0, 0), accountingOverflow.GetSizeSnapshot());
        Assert.Equal(new CacheSizeSnapshot("shared-donations", 0, 0, 0), donationCache.GetSizeSnapshot());
        Assert.Equal(new CacheSizeSnapshot("shared-accounting", 0, 0, 0), accountingCache.GetSizeSnapshot());
    }

    [Fact]
    public async Task Snapshot_LogsCountsNotCachedValues()
    {
        var cache = new DonationDataCache(NullLogger<DonationDataCache>.Instance);

        var date = new DateTime(2026, 1, 1);
        var key = new DonationDataCacheKey(1, 1, date, date);
        var row = new DonationCacheRecord(1, 2, "SECRET_DONOR", date, 5, null, "SECRET_FUND", "SECRET_ACCOUNT", null, null, false);
        await cache.GetOrCreateAsync(key, _ => Task.FromResult(new DonationDataCacheEntry(key, [row], [], date)));
        var logger = new RecordingLogger();
        new CacheDiagnostics([cache], new CacheInvalidationVersion(), logger).LogSnapshot(CacheDiagnosticsEvent.Periodic);

        Assert.Contains(logger.Messages, message => message.Contains("cache=shared-donations entries=1 rows=1 estimatedBytes=512"));
        Assert.Contains(logger.Messages, message => message.Contains("event=Periodic") && message.Contains("processWorkingSetBytes="));
        Assert.Contains(logger.Messages, message => message.Contains("generations") && message.Contains("donations="));
        Assert.DoesNotContain(logger.Messages, message => message.Contains("SECRET_"));
    }

    private sealed class RecordingLogger : ILogger<CacheDiagnostics>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}