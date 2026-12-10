using Cya2.Application.Interfaces;
using Cya2.Application.Models;
using Cya2.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Cya2.Application.Services;

public sealed class UserOverflowWarmupService(
    IAccountFactDataService facts,
    IDonorContactHydrationService contacts,
    ILogger<UserOverflowWarmupService> logger) : IUserOverflowWarmupService
{
    public async Task WarmAsync(UserAccountContextAccount account, string userId, DateRange range, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        if (range.EndDate.Date < range.StartDate.Date)
            throw new ArgumentException("The overflow warmup end date must be on or after the start date.", nameof(range));

        var standard = AccountFactCacheWindow.GetStandardWindow(DateTime.UtcNow);
        foreach (var outside in AccountFactCacheWindow.GetMissingRanges(range.StartDate, range.EndDate, standard))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var donations = WarmDonationsAsync(account, userId, outside, cancellationToken);
            var accounting = string.IsNullOrWhiteSpace(account.InternName)
                ? WarmAccountingAsync(account, userId, outside, cancellationToken)
                : Task.CompletedTask;
            await Task.WhenAll(donations, accounting);
        }
    }

    private async Task WarmDonationsAsync(UserAccountContextAccount account, string userId, DateRange range, CancellationToken cancellationToken)
    {
        try
        {
            var data = await facts.GetDonationDataAsync(account, userId, range.StartDate, range.EndDate, cancellationToken);
            await contacts.HydrateAsync(data.Donations, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Donation overflow prefetch failed: range={Start:yyyy-MM-dd}..{End:yyyy-MM-dd}, ExceptionType={ExceptionType}",
                range.StartDate, range.EndDate, ex.GetType().Name);
        }
    }

    private async Task WarmAccountingAsync(UserAccountContextAccount account, string userId, DateRange range, CancellationToken cancellationToken)
    {
        try
        {
            await facts.GetAccountingDataAsync(account, userId, range.StartDate, range.EndDate, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Accounting overflow prefetch failed: range={Start:yyyy-MM-dd}..{End:yyyy-MM-dd}, ExceptionType={ExceptionType}",
                range.StartDate, range.EndDate, ex.GetType().Name);
        }
    }
}