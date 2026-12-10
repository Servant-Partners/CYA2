using Microsoft.Extensions.Logging;
using Cya2.Application.DTOs;
using Cya2.Application.Interfaces;
using Cya2.Core.Interfaces;
using Cya2.Core.ReadModels;
using Cya2.Core.ValueObjects;
using Cya2.Core.Services;
using Cya2.Core.Utilities;
using Cya2.Application.Models;
using Cya2.Application.Diagnostics;

namespace Cya2.Application.Services;

/// <summary>
/// Expense management service implementation for clean architecture
/// </summary>
public class ExpenseService : IExpenseService, ICachedExpenseService
{
    private readonly ILogger<ExpenseService> _logger;
    private readonly IUserAccountContextService _userAccountContextService;
    private readonly IAccountFactDataService _accountFactDataService;
    private readonly IAccountingTransactionProcessor _accountingTransactionProcessor;
    private readonly IUserAuthorizationService _authorizationService;
    private readonly IUserOverflowWarmupService _overflowWarmup;

    public ExpenseService(
        ILogger<ExpenseService> logger,
        IUserAccountContextService userAccountContextService,
        IAccountFactDataService accountFactDataService,
        IAccountingTransactionProcessor accountingTransactionProcessor,
        IUserAuthorizationService authorizationService,
        IUserOverflowWarmupService overflowWarmup)
    {
        _logger = logger;
        _userAccountContextService = userAccountContextService;
        _accountFactDataService = accountFactDataService;
        _accountingTransactionProcessor = accountingTransactionProcessor;
        _authorizationService = authorizationService;
        _overflowWarmup = overflowWarmup;
    }

    public async Task<List<AccountOptionDto>> GetUserAccountsAsync(string userId, bool isAdminOrViewer = false)
    {
        try
        {
            var context = await _userAccountContextService.GetContextAsync(userId, isAdminOrViewer);
            var mapped = (context?.Accounts ?? new List<UserAccountContextAccount>())
                .Select(MapToAccountOptionDto)
                .ToList();
            return mapped;
        }
        catch (Exception ex)
        {
            _logger.LogError("Error getting user accounts. ExceptionType={ExceptionType}", ex.GetType().Name);
            return new List<AccountOptionDto>();
        }
    }

    public async Task<ExpenseDataDto> GetExpenseDataAsync(string accountName, DateRange dateRange, string userId, bool isAdminOrViewer = false)
        => await LoadAsync(accountName, dateRange, userId, isAdminOrViewer, cacheOnly: false)
            ?? throw new InvalidOperationException("A normal expense read must return a result.");

    public Task<ExpenseDataDto?> TryGetCachedExpenseDataAsync(string accountName, DateRange dateRange, string userId)
        => LoadAsync(accountName, dateRange, userId, false, cacheOnly: true);

    private async Task<ExpenseDataDto?> LoadAsync(string accountName, DateRange dateRange, string userId, bool isAdminOrViewer, bool cacheOnly)
    {
        using var timing = new LoadTiming(_logger, cacheOnly ? "Expenses.CacheOnly" : "Expenses.Data");
        try
        {
            var authorization = cacheOnly || string.IsNullOrWhiteSpace(accountName)
                ? await _authorizationService.ValidateUserAsync(userId)
                : await _authorizationService.ValidateAccountAccessAsync(userId, accountName);
            timing.Mark(authorization.IsAuthorized ? "authorization-allowed" : "authorization-denied");
            if (!authorization.IsAuthorized)
                return cacheOnly ? null : new ExpenseDataDto();

            UserAccountContext? context;
            if (cacheOnly)
            {
                if (_userAccountContextService is not ICachedUserAccountContextService cachedContext
                    || !cachedContext.TryGetContext(userId, authorization, out var currentContext))
                {
                    timing.Mark("context-cache-miss");
                    return null;
                }
                context = currentContext;
            }
            else context = await _userAccountContextService.GetContextAsync(userId, isAdminOrViewer);
            timing.Mark("context-response");
            var contextAccounts = context?.Accounts ?? new List<UserAccountContextAccount>();

            if (context == null || !contextAccounts.Any())
            {
                if (cacheOnly) return null;
                _logger.LogWarning("No accounts found for user.");
                return new ExpenseDataDto
                {
                    UserAccounts = contextAccounts.Select(MapToAccountOptionDto).ToList(),
                    IsInternUser = context?.IsIntern == true,
                    CanSearchAccounts = context?.IsAdminOrViewer == true
                };
            }

            var selectedAccount = _userAccountContextService.ResolveSelectedAccount(context, accountName);
            if (selectedAccount == null)
            {
                if (cacheOnly) return null;
                return new ExpenseDataDto
                {
                    UserAccounts = contextAccounts.Select(MapToAccountOptionDto).ToList(),
                    IsInternUser = context.IsIntern,
                    CanSearchAccounts = context.IsAdminOrViewer
                };
            }

            if (cacheOnly)
            {
                var access = await _authorizationService.ValidateAccountAccessAsync(userId, selectedAccount.AccountId);
                timing.Mark("account-authorization-response");
                if (!access.IsAuthorized || access.UserId != authorization.UserId
                    || access.CanAccessAllAccounts != authorization.CanAccessAllAccounts) return null;
            }

            if (!string.IsNullOrWhiteSpace(selectedAccount.InternName))
                return new ExpenseDataDto
                {
                    UserAccounts = contextAccounts.Select(MapToAccountOptionDto).ToList(),
                    CanSearchAccounts = context.IsAdminOrViewer,
                    SelectedAccount = selectedAccount.InternName,
                    DateRangeStart = dateRange.StartDate,
                    DateRangeEnd = dateRange.EndDate
                };

            List<AccountingRecord> accountingData;
            if (cacheOnly)
            {
                if (_accountFactDataService is not ICachedAccountFactDataService cachedFacts
                    || !cachedFacts.TryGetAccountingData(selectedAccount, userId, dateRange.StartDate, dateRange.EndDate, out accountingData))
                {
                    timing.Mark("fact-cache-miss");
                    return null;
                }
            }
            else
            {
                var accountingTask = LoadAccountingDataAsync(selectedAccount, dateRange, userId);
                await Task.WhenAll(accountingTask, _overflowWarmup.WarmAsync(selectedAccount, userId, dateRange));
                accountingData = await accountingTask;
            }
            timing.Mark("facts-and-prefetch-response");

            var categorized = _accountingTransactionProcessor.Process(selectedAccount, accountingData);

            var expenseTransactions = categorized.ExpenseTransactions.Select(MapToExpenseTransactionDto).ToList();
            var transferTransactions = categorized.TransferTransactions.Select(MapToExpenseTransactionDto).ToList();

            var result = new ExpenseDataDto
            {
                UserAccounts = contextAccounts.Select(MapToAccountOptionDto).ToList(),
                IsInternUser = context.IsIntern,
                CanSearchAccounts = context.IsAdminOrViewer,
                SelectedAccount = selectedAccount.Fund ?? string.Empty,
                ExpenseTransactions = expenseTransactions,
                TransferTransactions = transferTransactions,
                ExpenseTotal = categorized.ExpenseTotal,
                TransferTotal = categorized.TransferTotal,
                DateRangeStart = dateRange.StartDate,
                DateRangeEnd = dateRange.EndDate
            };

            timing.Mark("projection-completed");
            return result;
        }
        catch (Exception ex)
        {
            timing.Mark("read-failed");
            _logger.LogError(
                "Error getting expense data. ExceptionType={ExceptionType}, range={Start:yyyy-MM-dd}..{End:yyyy-MM-dd}",
                ex.GetType().Name,
                dateRange.StartDate,
                dateRange.EndDate);
            if (cacheOnly) return null;
            var fallbackAccounts = await GetUserAccountsAsync(userId, isAdminOrViewer);
            return new ExpenseDataDto
            {
                UserAccounts = fallbackAccounts
            };
        }
    }

    private async Task<List<AccountingRecord>> LoadAccountingDataAsync(
        UserAccountContextAccount account,
        DateRange dateRange,
        string userId)
        => await _accountFactDataService.GetAccountingDataAsync(
            account,
            userId,
            dateRange.StartDate,
            dateRange.EndDate);

    public async Task<List<ExpenseTransactionDto>> GetExpenseTransactionsAsync(string accountName, DateRange dateRange, string userId, bool isAdminOrViewer = false)
    {
        try
        {
            var context = await _userAccountContextService.GetContextAsync(userId, isAdminOrViewer);
            var selectedAccount = context == null ? null : _userAccountContextService.ResolveSelectedAccount(context, accountName);
            if (selectedAccount == null) return new List<ExpenseTransactionDto>();

            var accountingData = await LoadAccountingDataAsync(selectedAccount, dateRange, userId);
            var categorized = _accountingTransactionProcessor.Process(selectedAccount, accountingData);

            return categorized.ExpenseTransactions.Select(MapToExpenseTransactionDto).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError("Error getting expense transactions. ExceptionType={ExceptionType}", ex.GetType().Name);
            return new List<ExpenseTransactionDto>();
        }
    }

    public async Task<List<ExpenseTransactionDto>> GetTransferTransactionsAsync(string accountName, DateRange dateRange, string userId, bool isAdminOrViewer = false)
    {
        try
        {
            var context = await _userAccountContextService.GetContextAsync(userId, isAdminOrViewer);
            var selectedAccount = context == null ? null : _userAccountContextService.ResolveSelectedAccount(context, accountName);
            if (selectedAccount == null) return new List<ExpenseTransactionDto>();

            var accountingData = await LoadAccountingDataAsync(selectedAccount, dateRange, userId);
            var categorized = _accountingTransactionProcessor.Process(selectedAccount, accountingData);

            return categorized.TransferTransactions.Select(MapToExpenseTransactionDto).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError("Error getting transfer transactions. ExceptionType={ExceptionType}", ex.GetType().Name);
            return new List<ExpenseTransactionDto>();
        }
    }

    public async Task<ExpenseSummaryDto> GetExpenseSummaryAsync(string accountName, DateRange dateRange, string userId, bool isAdminOrViewer = false)
    {
        try
        {
            var context = await _userAccountContextService.GetContextAsync(userId, isAdminOrViewer);
            var selectedAccount = context == null ? null : _userAccountContextService.ResolveSelectedAccount(context, accountName);
            if (selectedAccount == null)
            {
                return new ExpenseSummaryDto
                {
                    AccountName = accountName,
                    PeriodStart = dateRange.StartDate,
                    PeriodEnd = dateRange.EndDate
                };
            }

            var accountingData = await LoadAccountingDataAsync(selectedAccount, dateRange, userId);
            var categorized = _accountingTransactionProcessor.Process(selectedAccount, accountingData);

            return new ExpenseSummaryDto
            {
                TotalExpenses = categorized.ExpenseTotal,
                TotalTransfers = categorized.TransferTotal,
                ExpenseTransactionCount = categorized.ExpenseTransactions.Count,
                TransferTransactionCount = categorized.TransferTransactions.Count,
                PeriodStart = dateRange.StartDate,
                PeriodEnd = dateRange.EndDate,
                AccountName = selectedAccount.Fund
            };
        }
        catch (Exception ex)
        {
            _logger.LogError("Error getting expense summary. ExceptionType={ExceptionType}", ex.GetType().Name);
            return new ExpenseSummaryDto
            {
                AccountName = accountName,
                PeriodStart = dateRange.StartDate,
                PeriodEnd = dateRange.EndDate
            };
        }
    }

    private static ExpenseTransactionDto MapToExpenseTransactionDto(AccountingRecord model)
    {
        return new ExpenseTransactionDto
        {
            Id = model.Id,
            Date = model.Date,
            Num = model.Num,
            Amount = Convert.ToDecimal(model.Amount),
            Account = model.Account,
            Type = model.Type,
            AccountingClass = model.AccountingClass,
            AccountNumber = model.AccountNumber
        };
    }

    private static AccountOptionDto MapToAccountOptionDto(UserAccountContextAccount account)
    {
        return new AccountOptionDto
        {
            AccountId = account.AccountId,
            Fund = account.Fund ?? string.Empty,
            InternName = account.InternName ?? (InternAccountUtility.TryGetInternDesignationName(account.Fund, out var internName)
                ? internName
                : string.Empty),
            DisplayName = string.IsNullOrWhiteSpace(account.InternName) ? InternAccountUtility.GetAccountSelectorDisplayName(account.Fund) : account.DisplayName + " (Intern)",
            AccountingClass = account.AccountingClass ?? string.Empty,
            AccountNumber = account.AccountNumber ?? string.Empty,
            Overhead = Convert.ToDecimal(account.Overhead)
        };
    }
}