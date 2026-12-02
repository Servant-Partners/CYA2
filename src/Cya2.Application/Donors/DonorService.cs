using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Cya2.Application.DTOs;
using Cya2.Application.Interfaces;
using Cya2.Core.Enums;
using Cya2.Core.Entities;
using Cya2.Core.Interfaces;
using Cya2.Core.ReadModels;
using Cya2.Core.Services;
using Cya2.Core.Utilities;
using Cya2.Core.ValueObjects;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Cya2.Application.Services
{
    /// <summary>
    /// Donor management service implementation backed by donation read repository.
    /// </summary>
    public class DonorService : IDonorService
    {
        private readonly IDonationReadRepository _donationReadRepository;
        private readonly IDonorContactHydrationService _donorContactHydrationService;
        private readonly ILogger<DonorService> _logger;
        private readonly IDonorSummaryCache _donorSummaryCache;
        private readonly IMissingGiftCache _missingGiftCache;
        private readonly IAccountFactDataService _accountFactDataService;
        private readonly ICacheInvalidationVersion _cacheInvalidationVersion;
        private readonly DonorSummaryBuilder _summaryBuilder;
        private string? _lastQuery;
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _queryLocks = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, List<string>> _accountFundsCache = new(StringComparer.OrdinalIgnoreCase);

        private long CurrentDonationsGeneration => _cacheInvalidationVersion.Donations;
        private long CurrentDonorContactsGeneration => _cacheInvalidationVersion.DonorContacts;
        private long CurrentAuthorizationGeneration => _cacheInvalidationVersion.Authorization;

        public DonorService(
            IDonationReadRepository donationReadRepository,
            IDonorContactHydrationService donorContactHydrationService,
            IAccountFactDataService accountFactDataService,
            ILogger<DonorService> logger,
            IDonorSummaryCache donorSummaryCache,
            IMissingGiftCache missingGiftCache,
            ICacheInvalidationVersion cacheInvalidationVersion,
            DonorFrequencyService frequencyService,
            DonorMissingGiftService missingGiftService,
            DonorIdentityResolver identityResolver)
        {
            _donationReadRepository = donationReadRepository;
            _donorContactHydrationService = donorContactHydrationService;
            _logger = logger;
            _donorSummaryCache = donorSummaryCache;
            _missingGiftCache = missingGiftCache;
            _accountFactDataService = accountFactDataService;
            _cacheInvalidationVersion = cacheInvalidationVersion;
            _summaryBuilder = new DonorSummaryBuilder(frequencyService, missingGiftService, identityResolver);
        }

        public async Task<List<DonorSummaryDto>> GetDonorSummariesForSelectionAsync(
            AccountOptionDto account,
            string selectedSubAccount,
            DateRange? dateRange,
            string userId = "")
        {
            if (!string.IsNullOrWhiteSpace(account.InternName))
            {
                if (!string.Equals(selectedSubAccount, "Primary", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(selectedSubAccount, "All", StringComparison.OrdinalIgnoreCase))
                {
                    return new List<DonorSummaryDto>();
                }

                var internFunds = new[] { InternAccountUtility.BuildInternFund(account.InternName) };
                return dateRange is null
                    ? await GetAllDonorSummariesAsync(internFunds)
                    : await GetDonorSummariesForAccountFactsAsync(account, internFunds, dateRange, userId);
            }

            var subAccounts = await GetSubAccountsForAccountAsync(account.AccountId);
            var separateFunds = subAccounts
                .Where(subAccount => subAccount.IsSeparate())
                .Select(subAccount => subAccount.SubFund)
                .Where(fund => !string.IsNullOrWhiteSpace(fund))
                .ToList();
            var primaryFunds = new[] { account.Fund }.Concat(subAccounts
                .Where(subAccount => subAccount.IsMerged())
                .Select(subAccount => subAccount.SubFund));

            if (string.Equals(selectedSubAccount, "Primary", StringComparison.OrdinalIgnoreCase))
            {
                return dateRange is null
                    ? await GetAllDonorSummariesAsync(primaryFunds)
                    : await GetDonorSummariesForAccountFactsAsync(account, primaryFunds, dateRange!, userId);
            }

            if (string.Equals(selectedSubAccount, "All", StringComparison.OrdinalIgnoreCase))
            {
                var funds = primaryFunds.Concat(separateFunds);
                return dateRange is null
                    ? await GetAllDonorSummariesAsync(funds)
                    : await GetDonorSummariesForAccountFactsAsync(account, funds, dateRange!, userId);
            }

            if (selectedSubAccount.StartsWith("Sub_", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(selectedSubAccount[4..], out var subAccountId))
            {
                var selectedFund = subAccounts
                    .Where(subAccount => subAccount.IsSeparate() && subAccount.Id == subAccountId)
                    .Select(subAccount => subAccount.SubFund)
                    .FirstOrDefault();

                if (!string.IsNullOrWhiteSpace(selectedFund))
                {
                    return dateRange is null
                        ? await GetAllDonorSummariesAsync(new[] { selectedFund })
                        : await GetDonorSummariesForAccountFactsAsync(account, new[] { selectedFund }, dateRange!, userId);
                }
            }

            return new List<DonorSummaryDto>();
        }

        public async Task<List<DonorSummaryDto>> GetMissingGiftDonorsAsync(AccountOptionDto account, DateRange dateRange)
        {
            if (account == null || string.IsNullOrWhiteSpace(account.Fund))
            {
                return new List<DonorSummaryDto>();
            }

            if (_missingGiftCache.TryGet(
                    account.AccountId,
                    account.Fund,
                    dateRange.StartDate,
                    dateRange.EndDate,
                    _cacheInvalidationVersion.Donations,
                    _cacheInvalidationVersion.DonorContacts,
                    _cacheInvalidationVersion.Authorization,
                    out var cached))
            {
                return cached;
            }

            var summaries = await GetDonorSummariesForAccountAsync(account, dateRange);

            var missingGiftDonors = summaries
                .Where(summary => summary.HasMissingGiftAlert)
                .Select(summary => new DonorSummaryDto
                {
                    DonorId = summary.DonorId,
                    Name = summary.Name,
                    Frequency = summary.Frequency,
                    HasMissingGiftAlert = true,
                    MissingMonths = summary.MissingMonths.ToList()
                })
                .Where(summary => summary.MissingMonths.Count > 0)
                .ToList();

            _missingGiftCache.Set(
                account.AccountId,
                account.Fund,
                dateRange.StartDate,
                dateRange.EndDate,
                _cacheInvalidationVersion.Donations,
                _cacheInvalidationVersion.DonorContacts,
                _cacheInvalidationVersion.Authorization,
                missingGiftDonors);

            return missingGiftDonors;
        }

        public async Task WarmMissingGiftDonorsFromDataAsync(
            AccountOptionDto account,
            IReadOnlyList<DonationRecord> donations,
            DateRange dateRange,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(account);
            ArgumentNullException.ThrowIfNull(donations);
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(account.Fund))
            {
                return;
            }

            if (_missingGiftCache.TryGet(
                    account.AccountId,
                    account.Fund,
                    dateRange.StartDate,
                    dateRange.EndDate,
                    CurrentDonationsGeneration,
                    CurrentDonorContactsGeneration,
                    CurrentAuthorizationGeneration,
                    out _))
            {
                return;
            }

            var rangedDonations = donations
                .Where(d => d.Date.Date >= dateRange.StartDate.Date && d.Date.Date <= dateRange.EndDate.Date)
                .ToList();

            var missingGiftDonors = _summaryBuilder.BuildDonorSummaries(DeduplicateDonations(rangedDonations))
                .Where(summary => summary.HasMissingGiftAlert && summary.MissingMonths.Count > 0)
                .Select(summary => new DonorSummaryDto
                {
                    DonorId = summary.DonorId,
                    Name = summary.Name,
                    Frequency = summary.Frequency,
                    HasMissingGiftAlert = true,
                    MissingMonths = summary.MissingMonths.ToList()
                })
                .ToList();

            // Classify against the complete date scope before loading contacts for warning donors only.
            var missingGiftDonorIds = missingGiftDonors
                .Where(donor => donor.DonorId > 0)
                .Select(donor => donor.DonorId)
                .ToHashSet();
            if (missingGiftDonorIds.Count > 0)
            {
                await HydrateDonorContactsAsync(
                    rangedDonations.Where(donation => missingGiftDonorIds.Contains(donation.DonorId)),
                    cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();

            _missingGiftCache.Set(
                account.AccountId,
                account.Fund,
                dateRange.StartDate,
                dateRange.EndDate,
                CurrentDonationsGeneration,
                CurrentDonorContactsGeneration,
                CurrentAuthorizationGeneration,
                missingGiftDonors);
        }

        public async Task<List<string>> GetDonorNamesAsync(string accountFund)
        {
            var donations = await GetDonationsForFundAsync(accountFund);
            _lastQuery = "GetDonationsByFunds";

            return donations
                .Select(_summaryBuilder.ResolveDonorDisplayName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n)
                .ToList()!;
        }

        public Task<List<SubAccount>> GetSubAccountsForAccountAsync(int accountId)
            => _donationReadRepository.GetSubAccountsByAccountIdAsync(accountId);

        public Task<List<DonorSummaryDto>> GetDonorSummariesAsync(string accountFund, DateRange dateRange)
        {
            return GetDonorSummariesAsync(new[] { accountFund }, dateRange);
        }

        public async Task<List<DonorSummaryDto>> GetDonorSummariesAsync(IEnumerable<string> fundNames, DateRange dateRange)
        {
            // var sw = Stopwatch.StartNew();
            var funds = NormalizeFunds(fundNames);
            if (!funds.Any()) return new List<DonorSummaryDto>();

            var signature = BuildFundsSignature(funds);
            if (_donorSummaryCache.TryGet(signature, dateRange.StartDate, dateRange.EndDate, CurrentDonationsGeneration, CurrentDonorContactsGeneration, CurrentAuthorizationGeneration, out var cached))
            {
                return cached;
            }

            var lockKey = $"range|{signature}|{dateRange.StartDate:yyyyMMdd}|{dateRange.EndDate:yyyyMMdd}";
            var gate = _queryLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                if (_donorSummaryCache.TryGet(signature, dateRange.StartDate, dateRange.EndDate, CurrentDonationsGeneration, CurrentDonorContactsGeneration, CurrentAuthorizationGeneration, out cached))
                {
                    return cached;
                }

                var donations = await _donationReadRepository.GetDonationsByFundsAndDateRangeAsync(funds, dateRange.StartDate, dateRange.EndDate);
                if (TryGetSingleInternFund(funds, out var internFund))
                {
                    // Do not use the normal fund query: a shared fund may contain donations for several interns.
                    donations = await GetInternDonationsByRangeAsync(internFund, dateRange.StartDate, dateRange.EndDate);
                }
                donations = DeduplicateDonations(donations);
                await HydrateDonorContactsAsync(donations);
                _lastQuery = "GetDonationsByFundsAndDateRange";

                var result = _summaryBuilder.BuildDonorSummaries(donations)
                    .OrderByDescending(d => d.Total)
                    .ThenBy(d => d.Name)
                    .ToList();

                _donorSummaryCache.Set(signature, dateRange.StartDate, dateRange.EndDate, CurrentDonationsGeneration, CurrentDonorContactsGeneration, CurrentAuthorizationGeneration, result);
                return result;
            }
            finally
            {
                gate.Release();
                if (gate.CurrentCount == 1)
                {
                    _queryLocks.TryRemove(lockKey, out _);
                }
            }
        }

        public async Task<List<DonorSummaryDto>> GetDonorSummariesForAccountAsync(int accountId, string accountFund, DateRange dateRange)
        {
            var funds = await GetExpandedFundsForAccountAsync(accountId, accountFund);
            return await GetDonorSummariesAsync(funds, dateRange);
        }

        public Task<List<DonorSummaryDto>> GetDonorSummariesForAccountAsync(AccountOptionDto account, DateRange dateRange, string userId = "")
            => GetDonorSummariesForAccountFactsAsync(account, [account.Fund], dateRange, userId, includeSubAccounts: true);

        private async Task<List<DonorSummaryDto>> GetDonorSummariesForAccountFactsAsync(
            AccountOptionDto account,
            IEnumerable<string> selectedFunds,
            DateRange dateRange,
            string userId,
            bool includeSubAccounts = false)
        {
            var accountFacts = await _accountFactDataService.GetDonationDataAsync(
                new UserAccountContextAccount
                {
                    AccountId = account.AccountId,
                    Fund = account.Fund,
                    InternName = account.InternName,
                    AccountingClass = account.AccountingClass,
                    AccountNumber = account.AccountNumber,
                    Overhead = account.Overhead
                },
                userId,
                dateRange.StartDate,
                dateRange.EndDate);

            var funds = NormalizeFunds(selectedFunds);
            if (includeSubAccounts)
            {
                funds = NormalizeFunds(funds.Concat(accountFacts.SubAccounts.Select(subAccount => subAccount.SubFund)));
            }

            var signature = $"account:{account.AccountId}|intern:{account.InternName?.Length ?? 0}:{account.InternName}|{BuildFundsSignature(funds)}";
            if (_donorSummaryCache.TryGet(signature, dateRange.StartDate, dateRange.EndDate, CurrentDonationsGeneration, CurrentDonorContactsGeneration, CurrentAuthorizationGeneration, out var cached))
            {
                return cached;
            }

            var lockKey = $"facts|{signature}|{dateRange.StartDate:yyyyMMdd}|{dateRange.EndDate:yyyyMMdd}";
            var gate = _queryLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                if (_donorSummaryCache.TryGet(signature, dateRange.StartDate, dateRange.EndDate, CurrentDonationsGeneration, CurrentDonorContactsGeneration, CurrentAuthorizationGeneration, out cached))
                {
                    return cached;
                }

                var donations = string.IsNullOrWhiteSpace(account.InternName)
                    ? accountFacts.Donations.Where(donation => funds.Contains(donation.Fund, StringComparer.OrdinalIgnoreCase)).ToList()
                    : accountFacts.Donations;
                await HydrateDonorContactsAsync(donations);
                var result = _summaryBuilder.BuildDonorSummaries(DeduplicateDonations(donations))
                    .OrderByDescending(donor => donor.Total)
                    .ThenBy(donor => donor.Name)
                    .ToList();
                _donorSummaryCache.Set(signature, dateRange.StartDate, dateRange.EndDate, CurrentDonationsGeneration, CurrentDonorContactsGeneration, CurrentAuthorizationGeneration, result);
                return result;
            }
            finally
            {
                gate.Release();
                if (gate.CurrentCount == 1)
                {
                    _queryLocks.TryRemove(lockKey, out _);
                }
            }
        }


        public async Task<List<DonorSummaryDto>> GetAllDonorSummariesAsync(IEnumerable<string> fundNames)
        {
        // var sw = Stopwatch.StartNew();
            var funds = NormalizeFunds(fundNames);
            if (!funds.Any()) return new List<DonorSummaryDto>();

        var signature = BuildFundsSignature(funds);
        var allDatesStart = DateTime.MinValue.Date;
        var allDatesEnd = DateTime.MaxValue.Date;
        if (_donorSummaryCache.TryGet(signature, allDatesStart, allDatesEnd, CurrentDonationsGeneration, CurrentDonorContactsGeneration, CurrentAuthorizationGeneration, out var cached))
        {
            return cached;
        }

        var allDatesLockKey = $"all|{signature}";
        var allDatesGate = _queryLocks.GetOrAdd(allDatesLockKey, _ => new SemaphoreSlim(1, 1));
        await allDatesGate.WaitAsync();
        try
        {
            if (_donorSummaryCache.TryGet(signature, allDatesStart, allDatesEnd, CurrentDonationsGeneration, CurrentDonorContactsGeneration, CurrentAuthorizationGeneration, out cached))
            {
                return cached;
            }

            List<DonationRecord> donations;
            if (TryGetSingleInternFund(funds, out var internFund))
            {
                donations = await GetInternDonationsByRangeAsync(internFund, DateTime.MinValue.Date, DateTime.MaxValue.Date);
            }
            else
            {
                donations = await _donationReadRepository.GetDonationsByFundsAsync(funds);
            }
            donations = DeduplicateDonations(donations);
            await HydrateDonorContactsAsync(donations);
            _lastQuery = "GetDonationsByFunds (all donors)";

            var result = _summaryBuilder.BuildDonorSummaries(donations).OrderByDescending(d => d.Total).ThenBy(d => d.Name).ToList();
            _donorSummaryCache.Set(signature, allDatesStart, allDatesEnd, CurrentDonationsGeneration, CurrentDonorContactsGeneration, CurrentAuthorizationGeneration, result);

            return result;
        }
        finally
        {
            allDatesGate.Release();
            if (allDatesGate.CurrentCount == 1)
            {
                _queryLocks.TryRemove(allDatesLockKey, out _);
            }
        }
        }

        public async Task<List<DonorSummaryDto>> GetAllDonorSummariesAsync(int accountId, string accountFund)
        {
            var funds = await GetExpandedFundsForAccountAsync(accountId, accountFund);

            return await GetAllDonorSummariesAsync(funds);
        }

        private async Task<List<string>> GetExpandedFundsForAccountAsync(int accountId, string accountFund)
        {
            var normalizedFund = string.IsNullOrWhiteSpace(accountFund) ? string.Empty : accountFund.Trim();
            var key = $"{accountId}|{normalizedFund}";
            if (_accountFundsCache.TryGetValue(key, out var cachedFunds) && cachedFunds.Count > 0)
            {
                return cachedFunds;
            }

            var subAccounts = await _donationReadRepository.GetSubAccountsByAccountIdAsync(accountId);
            var funds = new List<string> { normalizedFund };
            funds.AddRange(subAccounts.Select(s => s.SubFund));
            funds = NormalizeFunds(funds);

            _accountFundsCache[key] = funds;

            return funds;
        }

        public async Task<DonorDetailDto?> GetDonorDetailForAccountAsync(string donorName, AccountOptionDto account)
        {
            var funds = await GetExpandedFundsForAccountAsync(account.AccountId, account.Fund);

            foreach (var fund in funds)
            {
                if (string.IsNullOrWhiteSpace(fund))
                {
                    continue;
                }

                var donorNames = await GetDonorNamesAsync(fund);
                if (!donorNames.Any(name => string.Equals(name, donorName, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var detail = await GetDonorDetailAsync(donorName, fund);
                if (detail != null)
                {
                    return detail;
                }
            }

            return null;
        }

        public async Task<DonorDetailDto?> GetDonorDetailAsync(string donorName, string accountFund)
        {
            var donations = await GetDonationsForFundAsync(accountFund);
            _lastQuery = "GetDonationsByFunds (filtered by donor display name)";

            var normalizedLookupName = DonorSummaryBuilder.NormalizeDonorLookupName(donorName);

            var matchingDonations = donations
                .Where(d => string.Equals(_summaryBuilder.ResolveDonorDisplayName(d), normalizedLookupName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matchingDonations.Select(d => d.DonorId).Distinct().Count() > 1)
                return null;

            await HydrateDonorContactsAsync(matchingDonations);

            var r = matchingDonations
                .OrderByDescending(d => d.Date)
                .FirstOrDefault();

            if (r == null) return null;

            var mostRecentWithAddress = matchingDonations
                .Where(d => !string.IsNullOrWhiteSpace(d.Address))
                .OrderByDescending(d => d.Date)
                .FirstOrDefault();

            return new DonorDetailDto
            {
                Name = _summaryBuilder.ResolveDonorDisplayName(r),
                Email = DonorSummaryBuilder.JoinContactValues(matchingDonations.Select(d => d.Email)),
                PhoneMobile = DonorSummaryBuilder.JoinContactValues(matchingDonations.Select(d => d.PhoneMobile)),
                PhoneFixed = DonorSummaryBuilder.JoinContactValues(matchingDonations.Select(d => d.PhoneFixed)),
                Address = mostRecentWithAddress?.Address ?? string.Empty,
                City = mostRecentWithAddress?.City ?? string.Empty,
                State = mostRecentWithAddress?.State ?? string.Empty,
                PostalCode = mostRecentWithAddress?.PostalCode ?? string.Empty,
                Country = mostRecentWithAddress?.Country ?? string.Empty
            };
        }

        public Task<string> FormatDonorContactForCopyAsync(string donorName, string accountFund)
        {
            return Task.Run(async () =>
            {
                var d = await GetDonorDetailAsync(donorName, accountFund);
                if (d == null) return string.Empty;

                var parts = new List<string> { d.Name };
                if (!string.IsNullOrWhiteSpace(d.Email)) parts.Add(d.Email);

                var phones = new List<string>();
                if (!string.IsNullOrWhiteSpace(d.PhoneMobile)) phones.Add(d.PhoneMobile);
                if (!string.IsNullOrWhiteSpace(d.PhoneFixed)) phones.Add(d.PhoneFixed);
                if (phones.Any()) parts.Add(string.Join("; ", phones));
                if (!string.IsNullOrWhiteSpace(d.Address)) parts.Add(d.Address);

                return string.Join("\n", parts);
            });
        }

        public async Task<List<DonorSummaryDto>> SearchDonorsAsync(string searchTerm, string accountFund)
        {
            var donations = await GetDonationsForFundAsync(accountFund);
            _lastQuery = "GetDonationsByFunds (search by donor display name)";

            if (!string.IsNullOrWhiteSpace(searchTerm))
            {
                donations = donations
                    .Where(d => _summaryBuilder.ResolveDonorDisplayName(d).Contains(searchTerm, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            return _summaryBuilder.BuildDonorSummaries(donations)
                .OrderByDescending(d => d.Total)
                .ThenBy(d => d.Name)
                .Take(100)
                .ToList();
        }

        public Task UpdateDonorContactInfoAsync(string donorName, string email, string phoneMobile, string phoneFixed, string address, string city, string state, string postal, string country)
        {
            _logger.LogWarning("UpdateDonorContactInfoAsync called but not implemented");
            return Task.CompletedTask;
        }

        public string? GetLastQuery() => _lastQuery;

        private static List<string> NormalizeFunds(IEnumerable<string> fundNames)
        {
            return (fundNames ?? Enumerable.Empty<string>())
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(f => f.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()!;
        }

        private static bool TryGetSingleInternFund(IReadOnlyCollection<string> funds, out string internFund)
        {
            internFund = string.Empty;
            if (funds.Count != 1)
            {
                return false;
            }

            var candidate = funds.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(candidate) || !InternAccountUtility.IsInternFund(candidate))
            {
                return false;
            }

            internFund = candidate;
            return true;
        }

        private async Task<List<DonationRecord>> GetDonationsForFundAsync(string accountFund)
        {
            if (InternAccountUtility.IsInternFund(accountFund))
            {
                return await GetInternDonationsByRangeAsync(accountFund, DateTime.MinValue.Date, DateTime.MaxValue.Date);
            }

            return await _donationReadRepository.GetDonationsByFundsAsync(new[] { accountFund });
        }

        private Task HydrateDonorContactsAsync(IEnumerable<DonationRecord> donations, CancellationToken cancellationToken = default)
            => _donorContactHydrationService.HydrateAsync(donations, cancellationToken);

        private async Task<List<DonationRecord>> GetInternDonationsByRangeAsync(string internFund, DateTime startDate, DateTime endDate)
        {
            if (!InternAccountUtility.TryGetInternDesignationName(internFund, out var internDesignationName))
            {
                return new List<DonationRecord>();
            }

            var donations = await _donationReadRepository.GetInternDonationsByInternNameAndDateRangeAsync(
                internDesignationName,
                startDate,
                endDate);

            return donations ?? new List<DonationRecord>();
        }

        private static string BuildFundsSignature(IEnumerable<string> funds)
        {
            return "funds|" + string.Join("||", funds.OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
        }

        private static List<DonationRecord> DeduplicateDonations(List<DonationRecord> donations)
        {
            if (donations == null || donations.Count == 0)
            {
                return new List<DonationRecord>();
            }

            return donations
                .GroupBy(d => d.Id)
                .Select(g => g.First())
                .ToList();
        }











    }
}