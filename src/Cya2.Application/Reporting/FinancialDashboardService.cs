using Cya2.Application.DTOs;
using Cya2.Application.Interfaces;
using Cya2.Application.Models;
using Cya2.Core.Entities;
using Cya2.Core.Interfaces;
using Cya2.Core.ReadModels;
using Cya2.Core.Utilities;
using Microsoft.Extensions.Logging;

namespace Cya2.Application.Services;

public class FinancialDashboardService : IFinancialDashboardService
{
    private readonly DashboardSummaryBuilder _summaryBuilder;
    private readonly DashboardVisualizationBuilder _visualizationBuilder;
    private readonly ILogger<FinancialDashboardService> _logger;
    private readonly IAccountCalculationService _accountCalculationService;
    private readonly IReverseBalanceCalculationService _reverseBalanceCalculationService;
    private readonly IDonationDataCache _donationDataCache;
    private readonly IDonationDataCacheLoader _donationDataCacheLoader;
    private readonly IAccountingDataCache _accountingDataCache;
    private readonly IAccountingDataCacheLoader _accountingDataCacheLoader;
    private readonly IUserAccountContextService _userAccountContextService;
    private readonly IDonationService _donationService;
    private readonly IUserAuthorizationService _authorizationService;
    private readonly IAccountBalanceCache _accountBalanceCache;
    private readonly IHomeSummaryCache _homeSummaryCache;
    private readonly ICacheInvalidationVersion _cacheInvalidationVersion;
    private readonly IAccountFactDataService _accountFactDataService;

    public FinancialDashboardService(
        ILogger<FinancialDashboardService> logger,
        IAccountCalculationService accountCalculationService,
        IReverseBalanceCalculationService reverseBalanceCalculationService,
        IDonationDataCache donationDataCache,
        IDonationDataCacheLoader donationDataCacheLoader,
        IAccountingDataCache accountingDataCache,
        IAccountingDataCacheLoader accountingDataCacheLoader,
        IUserAccountContextService userAccountContextService,
        IDonationService donationService,
        IUserAuthorizationService authorizationService,
        IAccountBalanceCache accountBalanceCache,
        ICacheInvalidationVersion cacheInvalidationVersion,
        IHomeSummaryCache homeSummaryCache,
        IAccountFactDataService accountFactDataService)
    {
        _logger = logger;
        _summaryBuilder = new DashboardSummaryBuilder(accountCalculationService);
        _visualizationBuilder = new DashboardVisualizationBuilder(logger, userAccountContextService, accountCalculationService, CalculateCachedHomeBalanceAsync);
        _accountCalculationService = accountCalculationService;
        _reverseBalanceCalculationService = reverseBalanceCalculationService;
        _donationDataCache = donationDataCache;
        _donationDataCacheLoader = donationDataCacheLoader;
        _accountingDataCache = accountingDataCache;
        _accountingDataCacheLoader = accountingDataCacheLoader;
        _userAccountContextService = userAccountContextService;
        _donationService = donationService;
        _authorizationService = authorizationService;
        _accountBalanceCache = accountBalanceCache;
        _cacheInvalidationVersion = cacheInvalidationVersion;
        _homeSummaryCache = homeSummaryCache;
        _accountFactDataService = accountFactDataService;
    }

    public async Task<FinancialDashboardDto> GetDashboardDataAsync(string accountFund, string userId)
    {
        if (!await IsAuthorizedForDashboardLoadAsync(accountFund, userId))
            throw new UnauthorizedAccessException("Dashboard access was denied.");
        return await GetDashboardDataInternalAsync(accountFund, userId, useSessionAccountDataCache: true, includeEmbeddedPayload: false);
    }

    public async Task<FinancialDashboardDto> GetDashboardSummaryDataAsync(string accountFund, string userId)
    {
        if (!await IsAuthorizedForDashboardLoadAsync(accountFund, userId))
            throw new UnauthorizedAccessException("Dashboard access was denied.");
        return await GetDashboardDataInternalAsync(accountFund, userId, useSessionAccountDataCache: true, includeEmbeddedPayload: false);
    }

    public async Task WarmHomeSummaryFromDataAsync(Account account, CacheRebuildData data, CancellationToken cancellationToken = default)
    {
        var contextAccount = ToContextAccount(account);
        if (!data.DonationsByAccountId.TryGetValue(account.AccountId, out var donations))
        {
            donations = [];
        }

        var accounting = data.AccountingByAccountId.TryGetValue(account.AccountId, out var rows)
            ? rows
            : [];
        var cachedData = new DashboardAccountCacheData
        {
            Fund = contextAccount.Fund,
            WindowStart = GetHomeWindowStart(DateTime.Now),
            WindowEnd = GetHomeWindowEnd(DateTime.Now),
            DonationData = donations,
            SubAccounts = data.SubAccounts.Where(subAccount => subAccount.AccountId == account.AccountId).ToList(),
            AccountingData = accounting
        };
        var now = DateTime.Now;
        var key = GetHomeSummaryCacheKey(contextAccount, now);
        await _homeSummaryCache.GetOrCreateAsync(key, token => BuildHomeSummaryCacheEntryAsync(contextAccount, cachedData, now, token), cancellationToken);
    }

    public async Task WarmInternSummaryFromDataAsync(Account sourceAccount, CacheRebuildData data, CancellationToken cancellationToken = default)
    {
        if (sourceAccount.AccountKind != "Intern" || string.IsNullOrWhiteSpace(sourceAccount.InternSourceId))
        {
            return;
        }

        var account = ToContextAccount(sourceAccount);
        var internName = sourceAccount.InternSourceId;
        account.InternName = internName;
        var donations = data.DonationsByInternName.TryGetValue(internName, out var rows) ? rows : [];
        var donationData = new DonationCalculationData { Donations = donations };
        var now = DateTime.Now;
        var key = GetInternSummaryCacheKey(account, now);
        await _homeSummaryCache.GetOrCreateAsync(
            key,
            token => Task.FromResult(_summaryBuilder.BuildInternSummaryCacheEntry(account, donationData, now, token)),
            cancellationToken);
    }

    private async Task<bool> IsAuthorizedForDashboardLoadAsync(string accountFund, string userId)
    {
        if (string.IsNullOrWhiteSpace(accountFund))
        {
            return (await _authorizationService.ValidateUserAsync(userId)).IsAuthorized;
        }

        return (await _authorizationService.ValidateAccountAccessAsync(userId, accountFund)).IsAuthorized;
    }


    public async Task<FinancialSummaryDto> GetCustomSummaryAsync(
        string accountFund,
        DateTime startDate,
        DateTime endDate,
        string userId)
    {
        if (!(await _authorizationService.ValidateAccountAccessAsync(userId, accountFund)).IsAuthorized)
            throw new UnauthorizedAccessException("Summary access was denied.");
        if (endDate.Date < startDate.Date)
        {
            throw new ArgumentException("The custom summary end date must be on or after the start date.");
        }

        var userContext = await _userAccountContextService.GetContextAsync(userId);
        var selectedAccount = userContext is null
            ? null
            : _userAccountContextService.ResolveSelectedAccount(userContext, accountFund);

        if (userContext is null || selectedAccount is null)
        {
            throw new UnauthorizedAccessException("The summary account could not be resolved.");
        }

        var summaryKey = GetHomeSummaryCacheKey(selectedAccount, DateTime.Now);
        if (_homeSummaryCache.TryGet(summaryKey, out var summaries))
        {
            var matching = new[] { summaries.CurrentMonth, summaries.PriorMonth, summaries.CurrentYear, summaries.PriorYear }
                .FirstOrDefault(summary => summary.StartDate?.Date == startDate.Date && summary.EndDate?.Date == endDate.Date);
            if (matching is not null)
            {
                _logger.LogInformation("Selected-date summary reused dashboard totals: accountId={AccountId}, start={Start:yyyy-MM-dd}, end={End:yyyy-MM-dd}",
                    selectedAccount.AccountId, startDate, endDate);
                return DashboardSummaryBuilder.CopyForRange(matching, startDate, endDate);
            }
        }

        var cachedData = await GetOrLoadAccountDataAsync(
            selectedAccount,
            startDate.Date,
            endDate.Date,
            userId);

        if (!string.IsNullOrWhiteSpace(selectedAccount.InternName))
            return _summaryBuilder.BuildInternSummaryFromData(selectedAccount,
                new DonationCalculationData { Donations = cachedData.DonationData, SubAccounts = [] },
                startDate.Date, endDate.Date, $"{startDate:MM/dd/yyyy} - {endDate:MM/dd/yyyy}");

        var result = _summaryBuilder.BuildSummaryFromCache(
            selectedAccount,
            cachedData,
            startDate.Date,
            endDate.Date,
            $"{startDate:MM/dd/yyyy} - {endDate:MM/dd/yyyy}");

        var endingBalanceTask = CalculateCachedHomeBalanceAsync(selectedAccount, endDate.Date, userId);
        var startingBalanceTask = CalculateCachedHomeBalanceAsync(selectedAccount, startDate.Date.AddDays(-1), userId);
        await Task.WhenAll(endingBalanceTask, startingBalanceTask);

        result.Summary.StartingBalance = startingBalanceTask.Result;
        result.Summary.Balance = endingBalanceTask.Result;

        return result.Summary;
    }

    private async Task<decimal> CalculateCachedHomeBalanceAsync(
        UserAccountContextAccount account,
        DateTime asOfDate,
        string userId = "")
    {
        var generation = _cacheInvalidationVersion.Current;
        if (_accountBalanceCache.TryGet(
                account.AccountId,
                account.AccountingClass,
                account.AccountNumber,
                account.BalanceAdjustment,
                generation,
                asOfDate,
                userId,
                out var cachedBalance))
        {
            return cachedBalance;
        }

        if (TryGetCachedBalanceAnchor(account, out var anchorDate, out var anchorBalance))
        {
            if (asOfDate.Date == anchorDate.Date)
                return anchorBalance;

            // End-of-day anchors already include the lower endpoint's transactions.
            var dataStart = new[] { anchorDate, asOfDate.Date }.Min().AddDays(1);
            var dataEnd = new[] { anchorDate, asOfDate.Date }.Max();
            var accountingData = await _accountFactDataService.GetAccountingDataAsync(account, userId, dataStart, dataEnd);
            var anchored = _reverseBalanceCalculationService.CalculateFromEndOfDayAnchor(
                account,
                accountingData,
                anchorDate,
                anchorBalance,
                asOfDate);

            _accountBalanceCache.Set(
                account.AccountId,
                account.AccountingClass,
                account.AccountNumber,
                account.BalanceAdjustment,
                generation,
                asOfDate,
                userId,
                anchored.TotalBalance);
            return anchored.TotalBalance;
        }

        var calculated = await _accountCalculationService.CalculateBalanceAsync(account, userId, null, asOfDate);
        _accountBalanceCache.Set(
            account.AccountId,
            account.AccountingClass,
            account.AccountNumber,
            account.BalanceAdjustment,
            generation,
            asOfDate,
            userId,
            calculated.TotalBalance);
        return calculated.TotalBalance;
    }

    private bool TryGetCachedBalanceAnchor(
        UserAccountContextAccount account,
        out DateTime anchorDate,
        out decimal anchorBalance)
    {
        var now = DateTime.Now;
        var key = GetHomeSummaryCacheKey(account, now);
        if (_homeSummaryCache.TryGet(key, out var summaries))
        {
            anchorDate = new DateTime(now.Year - 1, 1, 1).AddDays(-1);
            anchorBalance = summaries.PriorYear.StartingBalance;
            return true;
        }

        anchorDate = default;
        anchorBalance = default;
        return false;
    }

    private HomeSummaryCacheKey GetHomeSummaryCacheKey(UserAccountContextAccount account, DateTime now)
    {
        if (!string.IsNullOrWhiteSpace(account.InternName))
            return GetInternSummaryCacheKey(account, now);

        var generation = _cacheInvalidationVersion.GetGeneration(CacheDataDomains.Donations | CacheDataDomains.Accounting | CacheDataDomains.AccountMetadata);
        return new HomeSummaryCacheKey(account.AccountId, account.Fund, string.Empty, generation, now.Year, now.Month).Normalize();
    }

    private async Task<FinancialDashboardDto> GetDashboardDataInternalAsync(
        string accountFund,
        string userId,
        bool useSessionAccountDataCache,
        bool includeEmbeddedPayload)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogInformation("Dashboard load started: mode={Mode}", useSessionAccountDataCache ? "complete-cache" : "summary-direct");
        try
        {
            var dashboard = new FinancialDashboardDto();
            _logger.LogInformation(
                "Dashboard load phase=context-start elapsedMs={ElapsedMs}",
                stopwatch.ElapsedMilliseconds);
            var userContext = await _userAccountContextService.GetContextAsync(userId);
            _logger.LogInformation(
                "Dashboard load phase=context-complete elapsedMs={ElapsedMs} accountCount={AccountCount}",
                stopwatch.ElapsedMilliseconds,
                userContext?.Accounts?.Count ?? 0);
            if (userContext == null)
            {
                _logger.LogWarning("Dashboard user context could not be resolved");
                throw new UnauthorizedAccessException("The dashboard user could not be resolved.");
            }

            dashboard.IsInternUser = userContext.IsIntern;
            dashboard.CanSearchAccounts = userContext.IsAdminOrViewer;

            var accounts = userContext.Accounts;
            dashboard.UserAccounts = accounts
                .Select(a => new UserAccountDto
                {
                    AccountId = a.AccountId,
                    Fund = a.Fund ?? string.Empty,
                    // The dashboard preserves InternName as the value used to load intern-specific donation data.
                    InternName = userContext.IsIntern ? userContext.InternName : a.InternName ?? string.Empty,
                    DisplayName = userContext.IsIntern
                        ? userContext.InternName
                        : string.IsNullOrWhiteSpace(a.InternName)
                        ? InternAccountUtility.GetDisplayFundName(a.Fund)
                        : a.DisplayName + " (Intern)",
                    AccountingClass = a.AccountingClass ?? string.Empty,
                    AccountNumber = a.AccountNumber ?? string.Empty,
                    Overhead = Convert.ToDecimal(a.Overhead),
                    IsDefault = userContext.DefaultAccountId.HasValue && a.AccountId == userContext.DefaultAccountId.Value
                })
                .GroupBy(a => a.AccountId)
                .Select(group => group.First())
                .ToList();

            if (!dashboard.UserAccounts.Any())
            {
                _logger.LogWarning("No dashboard accounts found");
                return dashboard;
            }

            var selectedContextAccount = _userAccountContextService.ResolveSelectedAccount(userContext, accountFund);
            _logger.LogInformation(
                "Dashboard load phase=account-resolved elapsedMs={ElapsedMs} accountCount={AccountCount}",
                stopwatch.ElapsedMilliseconds,
                dashboard.UserAccounts.Count);
            if (selectedContextAccount == null)
            {
                throw new UnauthorizedAccessException("The dashboard account could not be resolved.");
            }

            var isInternAccount = userContext.IsIntern || !string.IsNullOrWhiteSpace(selectedContextAccount.InternName);
            // Home selection is InternName for intern data, but remains Fund for normal accounting-backed accounts.
            dashboard.SelectedAccount = isInternAccount
                ? string.IsNullOrWhiteSpace(selectedContextAccount.InternName)
                    ? userContext.InternName
                    : selectedContextAccount.InternName
                : selectedContextAccount.Fund ?? string.Empty;
            dashboard.HasAccountData = true;

            // Full-range donation payloads are only needed by complete dashboard loads.
            // Summary loads keep the initial Home request small while snapshot warmup prepares
            // the data for Donations, Expenses, and Donors in the background.
            if (includeEmbeddedPayload)
            {
                try
                {
                    var now = DateTime.UtcNow;
                    var start = new DateTime(now.Year - 2, 1, 1);
                    var end = new DateTime(now.Year, 12, 31);

                    if (!string.IsNullOrWhiteSpace(dashboard.SelectedAccount))
                    {
                        try
                        {
                            var selDto = await _donationService.GetDonationDataAsync(
                                dashboard.SelectedAccount,
                                "All",
                                new Core.ValueObjects.DateRange(start, end),
                                userId);
                            dashboard.SelectedAccountDonations = selDto;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning("Failed to preload donations for the selected account. ExceptionType={ExceptionType}", ex.GetType().Name);
                        }
        finally
        {
            _logger.LogInformation("Dashboard load completed: mode={Mode}, elapsedMs={ElapsedMs}", useSessionAccountDataCache ? "complete-cache" : "summary-direct", stopwatch.ElapsedMilliseconds);
        }
                    }

                    var defaultAcc = dashboard.UserAccounts.FirstOrDefault(a => a.IsDefault)?.Fund;
                    if (!string.IsNullOrWhiteSpace(defaultAcc) && !string.Equals(defaultAcc, dashboard.SelectedAccount, StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var defDto = await _donationService.GetDonationDataAsync(defaultAcc, "All", new Core.ValueObjects.DateRange(start, end), userId);
                            dashboard.DefaultAccountDonations = defDto;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning("Failed to preload donations for the default account. ExceptionType={ExceptionType}", ex.GetType().Name);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Error preloading embedded donation payloads for dashboard. ExceptionType={ExceptionType}", ex.GetType().Name);
                }
            }

            if (isInternAccount)
            {
                await PopulateInternSummariesAsync(dashboard, selectedContextAccount, userId);
            }
            else if (useSessionAccountDataCache)
            {
                await PopulateSummariesFromSnapshotAsync(dashboard, selectedContextAccount, userId);
            }
            else
            {
                await PopulateSummariesDirectAsync(dashboard, selectedContextAccount, userId);
            }

            _logger.LogInformation(
                "Dashboard load phase=complete elapsedMs={ElapsedMs} summaryCacheMode={SummaryCacheMode}",
                stopwatch.ElapsedMilliseconds,
                useSessionAccountDataCache ? "shared" : "direct");

            return dashboard;
        }
        catch (Exception ex)
        {
            _logger.LogError("Error getting dashboard data. ExceptionType={ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    public async Task<List<UserAccountDto>> GetUserAccountsAsync(string userId)
    {
        try
        {
            var userContext = await _userAccountContextService.GetContextAsync(userId);
            if (userContext == null)
            {
                return new List<UserAccountDto>();
            }

            return userContext.Accounts.Select(a => new UserAccountDto
            {
                AccountId = a.AccountId,
                Fund = a.Fund ?? string.Empty,
                InternName = userContext.IsIntern ? userContext.InternName : a.InternName ?? string.Empty,
                DisplayName = userContext.IsIntern
                    ? userContext.InternName
                    : string.IsNullOrWhiteSpace(a.InternName)
                    ? InternAccountUtility.GetDisplayFundName(a.Fund)
                    : a.DisplayName + " (Intern)",
                AccountingClass = a.AccountingClass ?? string.Empty,
                AccountNumber = a.AccountNumber ?? string.Empty,
                Overhead = Convert.ToDecimal(a.Overhead),
                IsDefault = userContext.DefaultAccountId.HasValue && a.AccountId == userContext.DefaultAccountId.Value
            }).GroupBy(a => a.AccountId)
              .Select(group => group.First())
              .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError("Error getting user accounts. ExceptionType={ExceptionType}", ex.GetType().Name);
            return new List<UserAccountDto>();
        }
    }

    public async Task<bool> ValidateAccountAccessAsync(string accountFund, string userId)
    {
        var userAccounts = await GetUserAccountsAsync(userId);
        return userAccounts.Any(a =>
            a.SelectionKey.Equals(accountFund, StringComparison.OrdinalIgnoreCase) ||
            a.Fund.Equals(accountFund, StringComparison.OrdinalIgnoreCase));
    }

    public Task<List<MonthlyAccountVisualizationDto>> GetMonthlyVisualizationAsync(string accountFund, DateTime startDate, DateTime endDate, string userId)
        => _visualizationBuilder.BuildAsync(accountFund, startDate, endDate, userId);

    private async Task PopulateInternSummariesAsync(FinancialDashboardDto dashboard, UserAccountContextAccount selectedAccount, string userId)
    {
        if (string.IsNullOrWhiteSpace(selectedAccount.InternName))
        {
            return;
        }

        var now = DateTime.Now;
        var summaries = await GetOrCreateInternSummaryAsync(selectedAccount, userId, now, CancellationToken.None);

        dashboard.CurrentMonth = summaries.CurrentMonth;
        dashboard.PriorMonth = summaries.PriorMonth;
        dashboard.CurrentYear = summaries.CurrentYear;
        dashboard.PriorYear = summaries.PriorYear;

        DashboardSummaryBuilder.SetYearAverages(dashboard, now);
    }

    private Task<HomeSummaryCacheEntry> GetOrCreateInternSummaryAsync(
        UserAccountContextAccount account,
        string userId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var cacheKey = GetInternSummaryCacheKey(account, now);
        return _homeSummaryCache.GetOrCreateAsync(
            cacheKey,
            token => BuildInternSummaryCacheEntryAsync(account, userId, now, token),
            cancellationToken);
    }

    private HomeSummaryCacheKey GetInternSummaryCacheKey(UserAccountContextAccount account, DateTime now)
    {
        var generation = _cacheInvalidationVersion.GetGeneration(CacheDataDomains.Donations | CacheDataDomains.AccountMetadata);
        return new HomeSummaryCacheKey(account.AccountId, string.Empty, account.InternName, generation, now.Year, now.Month).Normalize();
    }

    private async Task<HomeSummaryCacheEntry> BuildInternSummaryCacheEntryAsync(
        UserAccountContextAccount account,
        string userId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var currentMonthStart = new DateTime(now.Year, now.Month, 1);
        var currentMonthEnd = currentMonthStart.AddMonths(1).AddDays(-1);
        var priorMonthStart = currentMonthStart.AddMonths(-1);
        var priorMonthEnd = currentMonthStart.AddDays(-1);
        var currentYearStart = new DateTime(now.Year, 1, 1);
        var currentYearEnd = new DateTime(now.Year, now.Month, DateTime.DaysInMonth(now.Year, now.Month));
        var priorYearStart = new DateTime(now.Year - 1, 1, 1);
        var priorYearEnd = new DateTime(now.Year - 1, 12, 31);
        var donationData = await _accountCalculationService.LoadDonationCalculationDataAsync(
            account,
            userId,
            priorYearStart,
            currentYearEnd);

        return new HomeSummaryCacheEntry
        {
            CurrentMonth = _summaryBuilder.BuildInternSummaryFromData(account, donationData, currentMonthStart, currentMonthEnd, now.ToString("MMMM yyyy")),
            PriorMonth = _summaryBuilder.BuildInternSummaryFromData(account, donationData, priorMonthStart, priorMonthEnd, now.AddMonths(-1).ToString("MMMM yyyy")),
            CurrentYear = _summaryBuilder.BuildInternSummaryFromData(account, donationData, currentYearStart, currentYearEnd, now.ToString("yyyy")),
            PriorYear = _summaryBuilder.BuildInternSummaryFromData(account, donationData, priorYearStart, priorYearEnd, (now.Year - 1).ToString())
        };
    }


    private async Task PopulateSummariesFromSnapshotAsync(FinancialDashboardDto dashboard, UserAccountContextAccount selectedAccount, string userId)
    {
        var now = DateTime.Now;
        var currentMonthStart = new DateTime(now.Year, now.Month, 1);
        var currentMonthEnd = currentMonthStart.AddMonths(1).AddDays(-1);
        var priorMonthStart = currentMonthStart.AddMonths(-1);
        var priorMonthEnd = currentMonthStart.AddDays(-1);
        var currentYearStart = new DateTime(now.Year, 1, 1);
        var currentYearEnd = new DateTime(now.Year, now.Month, DateTime.DaysInMonth(now.Year, now.Month));
        var priorYearStart = new DateTime(now.Year - 1, 1, 1);
        var priorYearEnd = new DateTime(now.Year - 1, 12, 31);

        var windowStart = new DateTime(now.Year - 1, 1, 1);
        var windowEnd = new DateTime(now.Year, 12, 31);

        var isInternAccount = !string.IsNullOrWhiteSpace(selectedAccount.InternName);
        var cacheKey = GetHomeSummaryCacheKey(selectedAccount, now);
        var generation = cacheKey.Generation;

        HomeSummaryCacheEntry cachedSummaries;
        if (_homeSummaryCache.TryGet(cacheKey, out var existingSummaries))
        {
            _logger.LogInformation(
                "Home summary cache hit: accountId={AccountId}, intern={IsIntern}, generation={Generation}, year={Year}, month={Month}",
                selectedAccount.AccountId,
                isInternAccount,
                generation,
                now.Year,
                now.Month);
            cachedSummaries = existingSummaries;
        }
        else
        {
            _logger.LogInformation(
                "Home summary cache miss: accountId={AccountId}, intern={IsIntern}, generation={Generation}, year={Year}, month={Month}",
                selectedAccount.AccountId,
                isInternAccount,
                generation,
                now.Year,
                now.Month);
            cachedSummaries = await _homeSummaryCache.GetOrCreateAsync(
                cacheKey,
                async cancellationToken =>
                {
                    var cachedData = await GetOrLoadAccountDataAsync(selectedAccount, windowStart, windowEnd, includeAccountingHistory: true);
                    return await BuildHomeSummaryCacheEntryAsync(selectedAccount, cachedData, now, cancellationToken);
                });
        }

        dashboard.CurrentMonth = cachedSummaries.CurrentMonth;
        dashboard.PriorMonth = cachedSummaries.PriorMonth;
        dashboard.CurrentYear = cachedSummaries.CurrentYear;
        dashboard.PriorYear = cachedSummaries.PriorYear;

        DashboardSummaryBuilder.SetYearAverages(dashboard, now);
    }

    private async Task<HomeSummaryCacheEntry> BuildHomeSummaryCacheEntryAsync(
        UserAccountContextAccount account,
        DashboardAccountCacheData cachedData,
        DateTime now,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var currentMonthStart = new DateTime(now.Year, now.Month, 1);
        var currentMonthEnd = currentMonthStart.AddMonths(1).AddDays(-1);
        var priorMonthStart = currentMonthStart.AddMonths(-1);
        var priorMonthEnd = currentMonthStart.AddDays(-1);
        var currentYearStart = new DateTime(now.Year, 1, 1);
        var currentYearEnd = new DateTime(now.Year, now.Month, DateTime.DaysInMonth(now.Year, now.Month));
        var priorYearStart = new DateTime(now.Year - 1, 1, 1);
        var priorYearEnd = new DateTime(now.Year - 1, 12, 31);

        var currentMonth = _summaryBuilder.BuildSummaryFromCache(account, cachedData, currentMonthStart, currentMonthEnd, now.ToString("MMMM yyyy"));
        var priorMonth = _summaryBuilder.BuildSummaryFromCache(account, cachedData, priorMonthStart, priorMonthEnd, now.AddMonths(-1).ToString("MMMM yyyy"));
        var currentYear = _summaryBuilder.BuildSummaryFromCache(account, cachedData, currentYearStart, currentYearEnd, now.ToString("yyyy"));
        var priorYear = _summaryBuilder.BuildSummaryFromCache(account, cachedData, priorYearStart, priorYearEnd, (now.Year - 1).ToString());

        await _summaryBuilder.PopulateAsOfBalancesAsync(
            account,
            cachedData,
            (currentMonth.Summary, currentMonthStart, currentMonthEnd),
            (priorMonth.Summary, priorMonthStart, priorMonthEnd),
            (currentYear.Summary, currentYearStart, currentYearEnd),
            (priorYear.Summary, priorYearStart, priorYearEnd));

        return new HomeSummaryCacheEntry
        {
            CurrentMonth = currentMonth.Summary,
            PriorMonth = priorMonth.Summary,
            CurrentYear = currentYear.Summary,
            PriorYear = priorYear.Summary
        };
    }

    private async Task<DashboardAccountCacheData> GetOrLoadAccountDataAsync(
        UserAccountContextAccount account,
        DateTime windowStart,
        DateTime windowEnd,
        string userId = "",
        bool includeAccountingHistory = false)
    {
        if (!string.IsNullOrWhiteSpace(userId))
        {
            var donationData = await _accountFactDataService.GetDonationDataAsync(account, userId, windowStart, windowEnd);
            var accountingData = await _accountFactDataService.GetAccountingDataAsync(account, userId, windowStart, windowEnd);
            return new DashboardAccountCacheData
            {
                Fund = account.Fund,
                WindowStart = windowStart,
                WindowEnd = windowEnd,
                DonationData = donationData.Donations,
                SubAccounts = donationData.SubAccounts,
                AccountingData = accountingData
            };
        }

        var range = new Cya2.Core.ValueObjects.DateRange(windowStart, windowEnd);
        var donationKey = new DonationDataCacheKey(account.AccountId, _cacheInvalidationVersion.Donations, windowStart, windowEnd).Normalize();
        var donationEntry = await _donationDataCache.GetOrCreateAsync(
            donationKey,
            cancellationToken => _donationDataCacheLoader.LoadAsync(account, range, donationKey, cancellationToken));
        var accountingRange = includeAccountingHistory
            ? new Cya2.Core.ValueObjects.DateRange(DateTime.MinValue, windowEnd)
            : range;
        var accountingKey = new AccountingDataCacheKey(account.AccountId, account.AccountingClass, account.AccountNumber, _cacheInvalidationVersion.Accounting, accountingRange.StartDate, accountingRange.EndDate).Normalize();
        // Cumulative balances need history, but lifetime rows must not replace the bounded shared facts.
        var accountingEntry = includeAccountingHistory
            ? await _accountingDataCacheLoader.LoadAsync(account, accountingRange, accountingKey)
            : await _accountingDataCache.GetOrCreateAsync(
                accountingKey,
                cancellationToken => _accountingDataCacheLoader.LoadAsync(account, accountingRange, accountingKey, cancellationToken));

        return new DashboardAccountCacheData
        {
            Fund = account.Fund,
            WindowStart = windowStart,
            WindowEnd = windowEnd,
            AccountingData = accountingEntry.Transactions.Select(record => new AccountingRecord
            {
                Id = record.Id,
                AccountingClass = record.AccountingClass,
                Date = record.Date,
                Num = record.Number,
                Amount = record.Amount,
                AccountNumber = record.AccountNumber,
                Account = record.Account,
                Type = record.Type,
                DateCreated = DateTime.MinValue
            }).ToList(),
            DonationData = donationEntry.Donations.Select(record => new DonationRecord
            {
                Id = record.Id,
                DonorId = record.DonorId,
                DonorDisplayName = record.DonorDisplayName,
                Date = record.Date,
                Frequency = record.Frequency,
                AccountName = record.AccountName,
                Amount = record.Amount,
                Fund = record.Fund,
                Addressee = record.Addressee,
                SoftCreditName = record.SoftCreditName,
                IsAnonymous = record.IsAnonymous,
                IsSoftCredit = record.IsSoftCredit
            }).ToList(),
            SubAccounts = donationEntry.SubAccounts.Select(record => new SubAccount
            {
                Id = record.Id,
                AccountId = record.AccountId,
                SubFund = record.SubFund,
                Kind = record.Kind
            }).ToList()
        };
    }


    private async Task PopulateSummariesDirectAsync(FinancialDashboardDto dashboard, UserAccountContextAccount selectedAccount, string userId)
    {
        var now = DateTime.Now;
        var currentMonthStart = new DateTime(now.Year, now.Month, 1);
        var currentMonthEnd = currentMonthStart.AddMonths(1).AddDays(-1);
        var priorMonthStart = currentMonthStart.AddMonths(-1);
        var priorMonthEnd = currentMonthStart.AddDays(-1);
        var currentYearStart = new DateTime(now.Year, 1, 1);
        var currentYearEnd = new DateTime(now.Year, now.Month, DateTime.DaysInMonth(now.Year, now.Month));
        var priorYearStart = new DateTime(now.Year - 1, 1, 1);
        var priorYearEnd = new DateTime(now.Year - 1, 12, 31);
        var donationData = await _accountCalculationService.LoadDonationCalculationDataAsync(
            selectedAccount,
            userId,
            priorYearStart,
            currentYearEnd);

        var currentMonthTask = BuildSummaryFromAggregatesAsync(selectedAccount, userId, donationData, currentMonthStart, currentMonthEnd, now.ToString("MMMM yyyy"));
        var priorMonthTask = BuildSummaryFromAggregatesAsync(selectedAccount, userId, donationData, priorMonthStart, priorMonthEnd, now.AddMonths(-1).ToString("MMMM yyyy"));
        var currentYearTask = BuildSummaryFromAggregatesAsync(selectedAccount, userId, donationData, currentYearStart, currentYearEnd, now.ToString("yyyy"));
        var priorYearTask = BuildSummaryFromAggregatesAsync(selectedAccount, userId, donationData, priorYearStart, priorYearEnd, (now.Year - 1).ToString());

        await Task.WhenAll(currentMonthTask, priorMonthTask, currentYearTask, priorYearTask);

        var currentMonth = await currentMonthTask;
        var priorMonth = await priorMonthTask;
        var currentYear = await currentYearTask;
        var priorYear = await priorYearTask;

        dashboard.CurrentMonth = currentMonth.Summary;
        dashboard.PriorMonth = priorMonth.Summary;
        dashboard.CurrentYear = currentYear.Summary;
        dashboard.PriorYear = priorYear.Summary;
        LogHomeOtherAccounts(selectedAccount, currentMonth.OtherAccounts
            .Concat(priorMonth.OtherAccounts)
            .Concat(currentYear.OtherAccounts)
            .Concat(priorYear.OtherAccounts));

        DashboardSummaryBuilder.SetYearAverages(dashboard, now);
    }

    private async Task<HomeSummaryResult> BuildSummaryFromAggregatesAsync(UserAccountContextAccount account, string userId, DonationCalculationData donationData, DateTime startDate, DateTime endDate, string period)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var donationTotals = _accountCalculationService.CalculateDonationTotalsFromData(
            account,
            donationData.Donations,
            donationData.SubAccounts,
            startDate,
            endDate);
        var expenseTask = _accountCalculationService.CalculateBalanceAsync(account, userId, startDate, endDate);
        var balanceTask = CalculateCachedHomeBalanceAsync(account, endDate, userId);
        var startingBalanceTask = CalculateCachedHomeBalanceAsync(account, startDate.AddDays(-1), userId);
        await Task.WhenAll(expenseTask, balanceTask, startingBalanceTask);

        var balanceCalculation = expenseTask.Result;
        var expenseTotal = balanceCalculation.ExpenseTotal;
        var transferTotal = balanceCalculation.TransferTotal;
        var balance = balanceTask.Result;

        return new HomeSummaryResult
        {
            Summary = new FinancialSummaryDto
            {
                StartDate = startDate.Date,
                EndDate = endDate.Date,
                Period = period,
                TotalDonations = donationTotals.TotalDonations,
                PrimaryDonations = donationTotals.PrimaryDonations,
                TotalOverhead = donationTotals.OverheadTotal,
                TotalExpenses = expenseTotal,
                InternalTransfers = transferTotal,
                SeparateSubfundTotals = new Dictionary<string, decimal>(donationTotals.SeparateSubfundTotals, StringComparer.OrdinalIgnoreCase),
                StartingBalance = startingBalanceTask.Result,
                Balance = balance
            },
            OtherAccounts = balanceCalculation.OtherTransactions
                .Select(transaction => transaction.Account ?? string.Empty)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
        };
    }


    private void LogHomeOtherAccounts(UserAccountContextAccount account, IEnumerable<string> otherAccounts)
    {
        var distinctAccounts = otherAccounts
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value)
            .ToList();

        _logger.LogInformation(
            "Home balance account values: accountId={AccountId}, otherAccountCount={OtherAccountCount}",
            account.AccountId,
            distinctAccounts.Count);
    }

    private static DateTime GetHomeWindowStart(DateTime now) => new(now.Year - 1, 1, 1);

    private static DateTime GetHomeWindowEnd(DateTime now) => now.Date;

    private static UserAccountContextAccount ToContextAccount(Account account) => new()
    {
        AccountId = account.AccountId,
        InternName = account.AccountKind == "Intern" ? account.InternSourceId ?? string.Empty : string.Empty,
        DisplayName = account.DisplayName ?? account.Fund,
        Fund = account.Fund ?? string.Empty,
        AccountingClass = account.AccountingClass ?? string.Empty,
        AccountNumber = account.AccountNumber ?? string.Empty,
        CreatedAt = account.CreatedAt,
        Overhead = account.Overhead,
        SoftCredit = account.SoftCredit ?? string.Empty,
        BalanceAdjustment = account.BalanceAdjustment
    };



}