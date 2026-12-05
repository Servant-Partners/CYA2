using Cya2.Application.DTOs;
using Cya2.Application.Interfaces;
using Cya2.Application.Models;

namespace Cya2.Application.Services;

internal sealed class DashboardSummaryBuilder(IAccountCalculationService accountCalculationService)
{
    private readonly IAccountCalculationService _accountCalculationService = accountCalculationService;

    public HomeSummaryCacheEntry BuildInternSummaryCacheEntry(
        UserAccountContextAccount account,
        DonationCalculationData donationData,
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
        return new HomeSummaryCacheEntry
        {
            CurrentMonth = BuildInternSummaryFromData(account, donationData, currentMonthStart, currentMonthEnd, now.ToString("MMMM yyyy")),
            PriorMonth = BuildInternSummaryFromData(account, donationData, priorMonthStart, priorMonthEnd, now.AddMonths(-1).ToString("MMMM yyyy")),
            CurrentYear = BuildInternSummaryFromData(account, donationData, currentYearStart, currentYearEnd, now.ToString("yyyy")),
            PriorYear = BuildInternSummaryFromData(account, donationData, priorYearStart, priorYearEnd, (now.Year - 1).ToString())
        };
    }

    public FinancialSummaryDto BuildInternSummaryFromData(UserAccountContextAccount account, DonationCalculationData donationData, DateTime startDate, DateTime endDate, string period)
    {
        var donationTotal = _accountCalculationService.CalculateDonationTotalsFromData(
            account,
            donationData.Donations,
            donationData.SubAccounts,
            startDate,
            endDate).TotalDonations;

        return new FinancialSummaryDto
        {
            StartDate = startDate.Date,
            EndDate = endDate.Date,
            Period = period,
            TotalDonations = donationTotal,
            PrimaryDonations = donationTotal,
            TotalOverhead = _accountCalculationService.CalculateOverheadAmount(account, donationTotal),
            TotalExpenses = 0,
            InternalTransfers = 0,
            Balance = donationTotal
        };
    }

    public HomeSummaryResult BuildSummaryFromCache(UserAccountContextAccount account, DashboardAccountCacheData cachedData, DateTime startDate, DateTime endDate, string period)
    {
        var summary = new FinancialSummaryDto { StartDate = startDate.Date, EndDate = endDate.Date, Period = period };

        var donationTotals = _accountCalculationService.CalculateDonationTotalsFromData(
            account,
            cachedData.DonationData,
            cachedData.SubAccounts,
            startDate,
            endDate);

        var periodBalance = _accountCalculationService.CalculateBalanceFromData(
            account,
            cachedData.AccountingData,
            startDate,
            endDate);

        var expenseTotal = periodBalance.ExpenseTotal;
        summary.TotalDonations = donationTotals.TotalDonations;
        summary.PrimaryDonations = donationTotals.PrimaryDonations;
        summary.TotalOverhead = donationTotals.OverheadTotal;
        summary.SeparateSubfundTotals = new Dictionary<string, decimal>(donationTotals.SeparateSubfundTotals, StringComparer.OrdinalIgnoreCase);
        summary.TotalExpenses = expenseTotal;
        summary.InternalTransfers = periodBalance.TransferTotal;
        return new HomeSummaryResult
        {
            Summary = summary,
            OtherAccounts = periodBalance.OtherTransactions
                .Select(transaction => transaction.Account ?? string.Empty)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
        };
    }

    public async Task PopulateAsOfBalancesAsync(
        UserAccountContextAccount account,
        DashboardAccountCacheData cachedData,
        params (FinancialSummaryDto Summary, DateTime Start, DateTime End)[] periods)
    {
        var tasks = periods.Select(async period =>
        {
            var startingBalance = _accountCalculationService.CalculateBalanceFromData(
                account,
                cachedData.AccountingData,
                null,
                period.Start.AddDays(-1)).TotalBalance;
            var endingBalance = _accountCalculationService.CalculateBalanceFromData(
                account,
                cachedData.AccountingData,
                null,
                period.End).TotalBalance;
            period.Summary.StartingBalance = startingBalance;
            period.Summary.Balance = endingBalance;
            await Task.CompletedTask;
        });

        await Task.WhenAll(tasks);
    }

    public static FinancialSummaryDto CopyForRange(FinancialSummaryDto summary, DateTime startDate, DateTime endDate) => new()
    {
        StartDate = startDate.Date,
        EndDate = endDate.Date,
        Period = $"{startDate:MM/dd/yyyy} - {endDate:MM/dd/yyyy}",
        StartingBalance = summary.StartingBalance,
        Balance = summary.Balance,
        TotalDonations = summary.TotalDonations,
        PrimaryDonations = summary.PrimaryDonations,
        SeparateSubfundTotals = new Dictionary<string, decimal>(summary.SeparateSubfundTotals, StringComparer.OrdinalIgnoreCase),
        TotalExpenses = summary.TotalExpenses,
        TotalOverhead = summary.TotalOverhead,
        InternalTransfers = summary.InternalTransfers,
        AvgMonthlyDonations = summary.AvgMonthlyDonations,
        AvgMonthlyExpenses = summary.AvgMonthlyExpenses
    };

    public static void SetYearAverages(FinancialDashboardDto dashboard, DateTime now)
    {
        var monthsElapsed = Math.Max(1, now.Month);
        dashboard.CurrentYear.AvgMonthlyDonations = Math.Round(dashboard.CurrentYear.TotalDonations / monthsElapsed, 2);
        dashboard.CurrentYear.AvgMonthlyExpenses = Math.Round(dashboard.CurrentYear.TotalExpenses / monthsElapsed, 2);
        dashboard.PriorYear.AvgMonthlyDonations = Math.Round(dashboard.PriorYear.TotalDonations / 12m, 2);
        dashboard.PriorYear.AvgMonthlyExpenses = Math.Round(dashboard.PriorYear.TotalExpenses / 12m, 2);
    }
}

internal sealed class HomeSummaryResult
{
    public FinancialSummaryDto Summary { get; init; } = new();
    public List<string> OtherAccounts { get; init; } = new();
}
