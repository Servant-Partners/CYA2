using Cya2.Application.Diagnostics;
using Cya2.Application.DTOs;
using Cya2.Application.Interfaces;
using Cya2.Application.Models;
using Cya2.Core.Entities;
using Cya2.Core.Interfaces;
using Cya2.Core.Services;
using Cya2.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Cya2.Application.Services;

public sealed class CachedDonorPageService(
    IUserAuthorizationService authorization,
    IUserAccountContextService contexts,
    IAccountFactDataService facts,
    IAccountMetadataCache metadata,
    IDonorSummaryCache summaries,
    IDonorContactHydrationService contacts,
    ICacheInvalidationVersion versions,
    DonorFrequencyService frequency,
    DonorMissingGiftService missingGifts,
    DonorIdentityResolver identity,
    ILogger<CachedDonorPageService> logger) : ICachedDonorPageService
{
    public async Task<DonorPageDataDto?> TryGetAsync(string requestedAccount, string selectedSubAccount, DateRange? range, string userId)
    {
        using var timing = new LoadTiming(logger, "Donors.CacheOnly");
        var version = versions.Current;
        var user = await authorization.ValidateUserAsync(userId);
        timing.Mark("user-authorization-response");
        if (!user.IsAuthorized || contexts is not ICachedUserAccountContextService cachedContext
            || !cachedContext.TryGetContext(userId, user, out var context))
        {
            timing.Mark("context-unavailable");
            return null;
        }

        var selected = contexts.ResolveSelectedAccount(context, requestedAccount);
        if (selected is null) return null;
        var account = new AccountOptionDto
        {
            AccountId = selected.AccountId, Fund = selected.Fund, InternName = selected.InternName,
            DisplayName = selected.DisplayName, AccountingClass = selected.AccountingClass,
            AccountNumber = selected.AccountNumber, Overhead = selected.Overhead
        };
        if (!string.IsNullOrWhiteSpace(requestedAccount) && !string.Equals(requestedAccount, account.SelectionKey,
            string.IsNullOrWhiteSpace(account.InternName) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return null;
        var access = await authorization.ValidateAccountAccessAsync(userId, account.AccountId);
        timing.Mark("account-authorization-response");
        if (!access.IsAuthorized || access.UserId != user.UserId
            || access.CanAccessAllAccounts != user.CanAccessAllAccounts || access.IsViewer != user.IsViewer) return null;

        DonationCalculationData? data = null;
        List<SubAccount> subs;
        if (!string.IsNullOrWhiteSpace(selected.InternName)) subs = [];
        else if (metadata.TryGet(selected.AccountId, versions.GetGeneration(CacheDataDomains.AccountMetadata), out var cachedMetadata))
            subs = cachedMetadata.SubAccounts.ToList();
        else
        {
            var metadataRange = range ?? AccountFactCacheWindow.GetStandardWindow(DateTime.UtcNow);
            if (facts is not ICachedAccountFactDataService cachedFacts
                || !cachedFacts.TryGetDonationData(selected, userId, metadataRange.StartDate, metadataRange.EndDate, out data))
            {
                timing.Mark("metadata-cache-miss");
                return null;
            }
            subs = data.SubAccounts;
        }

        var funds = DonorSelectionScope.ResolveFunds(account, subs, selectedSubAccount);
        if (funds.Count == 0) return null;
        var signature = DonorSelectionScope.AccountSignature(account, funds);
        if (!summaries.TryGet(signature, range?.StartDate ?? DateTime.MinValue.Date, range?.EndDate ?? DateTime.MaxValue.Date,
            versions.Donations, versions.DonorContacts, versions.Authorization, out var rows))
        {
            if (range is null)
            {
                timing.Mark("all-dates-summary-cache-miss");
                return null;
            }
            if (data is null && (facts is not ICachedAccountFactDataService cachedFacts
                || !cachedFacts.TryGetDonationData(selected, userId, range.StartDate, range.EndDate, out data)))
            {
                timing.Mark("fact-cache-miss");
                return null;
            }
            var donations = data.Donations.Where(row => !string.IsNullOrWhiteSpace(account.InternName)
                || funds.Contains(row.Fund, StringComparer.OrdinalIgnoreCase)).GroupBy(row => row.Id).Select(group => group.First()).ToList();
            if (contacts is not ICachedDonorContactHydrationService cachedContacts || !cachedContacts.TryHydrate(donations))
            {
                timing.Mark("contact-cache-miss");
                return null;
            }
            rows = new DonorSummaryBuilder(frequency, missingGifts, identity).BuildDonorSummaries(donations)
                .OrderByDescending(row => row.Total).ThenBy(row => row.Name).ToList();
            timing.Mark("facts-projected");
        }
        else timing.Mark("summary-cache-hit");

        if (version != versions.Current) return null;
        return new()
        {
            SelectedAccount = account.SelectionKey,
            CanSearchAccounts = access.CanAccessAllAccounts,
            UserAccounts = context.Accounts.Select(item => new AccountOptionDto
            {
                AccountId = item.AccountId, Fund = item.Fund, InternName = item.InternName,
                DisplayName = string.IsNullOrWhiteSpace(item.InternName) ? item.DisplayName : item.DisplayName + " (Intern)",
                AccountingClass = item.AccountingClass, AccountNumber = item.AccountNumber, Overhead = item.Overhead
            }).GroupBy(item => item.AccountId).Select(group => group.First()).ToList(),
            SubAccounts = subs,
            Donors = rows
        };
    }
}