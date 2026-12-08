using Cya2.Application.DTOs;
using Cya2.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Cya2.Application.Services;

internal sealed class DashboardVisualizationBuilder(
    ILogger<FinancialDashboardService> logger,
    IUserAccountContextService userAccountContextService,
    IAccountCalculationService accountCalculationService,
    Func<UserAccountContextAccount, DateTime, string, Task<decimal>> calculateBalance)
{
    private readonly ILogger<FinancialDashboardService> _logger = logger;
    private readonly IUserAccountContextService _userAccountContextService = userAccountContextService;
    private readonly IAccountCalculationService _accountCalculationService = accountCalculationService;
    private readonly Func<UserAccountContextAccount, DateTime, string, Task<decimal>> _calculateBalance = calculateBalance;

    public async Task<List<MonthlyAccountVisualizationDto>> BuildAsync(string accountFund, DateTime startDate, DateTime endDate, string userId)
    {
        var points = new List<MonthlyAccountVisualizationDto>();

        try
        {
            var userContext = await _userAccountContextService.GetContextAsync(userId);
            if (userContext == null)
            {
                throw new UnauthorizedAccessException("The visualization user could not be resolved.");
            }

            var selectedAccount = _userAccountContextService.ResolveSelectedAccount(userContext, accountFund);
            if (selectedAccount == null)
            {
                throw new UnauthorizedAccessException("The visualization account could not be resolved.");
            }

            if (!string.IsNullOrWhiteSpace(selectedAccount.InternName))
            {
                var monthlyDonationData = await _accountCalculationService.LoadDonationCalculationDataAsync(selectedAccount, userId, startDate, endDate);
                var internCursor = new DateTime(startDate.Year, startDate.Month, 1);
                var internEndMonth = new DateTime(endDate.Year, endDate.Month, 1);
                var internSingleYear = startDate.Year == endDate.Year;

                while (internCursor <= internEndMonth)
                {
                    var monthStart = internCursor;
                    var monthEnd = internCursor.AddMonths(1).AddDays(-1);
                    if (monthEnd > endDate)
                    {
                        monthEnd = endDate;
                    }

                    var donationTotal = _accountCalculationService.CalculateDonationTotalsFromData(
                        selectedAccount,
                        monthlyDonationData.Donations,
                        monthlyDonationData.SubAccounts,
                        monthStart,
                        monthEnd).TotalDonations;
                    points.Add(new MonthlyAccountVisualizationDto
                    {
                        MonthStart = monthStart,
                        MonthLabel = monthStart.ToString(internSingleYear ? "MMM" : "MMM yy"),
                        DonationTotal = donationTotal,
                        OverheadTotal = _accountCalculationService.CalculateOverheadAmount(selectedAccount, donationTotal),
                        ExpenseTotal = 0,
                        Balance = donationTotal
                    });

                    internCursor = internCursor.AddMonths(1);
                }

                return points;
            }

            var donationData = await _accountCalculationService.LoadDonationCalculationDataAsync(selectedAccount, userId, startDate, endDate);
            var cursor = new DateTime(startDate.Year, startDate.Month, 1);
            var endMonth = new DateTime(endDate.Year, endDate.Month, 1);
            var singleYear = startDate.Year == endDate.Year;

            while (cursor <= endMonth)
            {
                var monthStart = cursor;
                var monthEnd = cursor.AddMonths(1).AddDays(-1);
                if (monthEnd > endDate)
                {
                    monthEnd = endDate;
                }

                var donationTotal = _accountCalculationService.CalculateDonationTotalsFromData(
                    selectedAccount,
                    donationData.Donations,
                    donationData.SubAccounts,
                    monthStart,
                    monthEnd).TotalDonations;
                var expenseStart = monthStart < startDate.Date ? startDate.Date : monthStart;
                var expenseTask = _accountCalculationService.CalculateBalanceAsync(selectedAccount, userId, expenseStart, monthEnd);
                var balanceTask = _calculateBalance(selectedAccount, monthEnd, userId);

                await Task.WhenAll(expenseTask, balanceTask);

                points.Add(new MonthlyAccountVisualizationDto
                {
                    MonthStart = monthStart,
                    MonthLabel = monthStart.ToString(singleYear ? "MMM" : "MMM yy"),
                    DonationTotal = donationTotal,
                    OverheadTotal = _accountCalculationService.CalculateOverheadAmount(selectedAccount, donationTotal),
                    ExpenseTotal = expenseTask.Result.ExpenseTotal,
                    Balance = balanceTask.Result
                });

                cursor = cursor.AddMonths(1);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Error building monthly visualization. ExceptionType={ExceptionType}", ex.GetType().Name);
            throw;
        }

        return points;
    }
}
