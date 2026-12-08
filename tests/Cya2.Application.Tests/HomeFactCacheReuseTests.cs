using System.Reflection;
using Cya2.Application.DTOs;
using Cya2.Application.Interfaces;
using Cya2.Application.Models;
using Cya2.Application.Services;
using Cya2.Core.Entities;
using Cya2.Core.Interfaces;
using Cya2.Core.ReadModels;
using Cya2.Core.Services;
using Cya2.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cya2.Application.Tests;

public sealed class HomeFactCacheReuseTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SelectedRange_ReusesPreviouslyRequestedSharedAndOverflowFacts(bool historical, bool intern)
    {
        var fixture = new Fixture(historical, intern);
        await fixture.WarmSummaryAsync();
        Assert.False(fixture.HasDonationFacts());
        Assert.False(fixture.HasAccountingFacts());
        Assert.Equal(0, fixture.Reader.Calls);

        await fixture.Facts.GetDonationDataAsync(fixture.Account, "user", fixture.Start, fixture.End);
        var accountingEnd = historical ? new DateTime(DateTime.Now.Year - 1, 1, 1).AddDays(-1) : DateTime.UtcNow.Date;
        await fixture.Facts.GetAccountingDataAsync(fixture.Account, "user", fixture.Start, accountingEnd);
        var calls = fixture.Reader.Calls;

        var selected = await fixture.Service.GetCustomSummaryAsync(fixture.Account.Fund, fixture.Start, fixture.End, "user");

        Assert.Equal(100m, selected.TotalDonations);
        Assert.Equal(10m, selected.TotalOverhead);
        Assert.Equal(intern ? 0m : 10m, selected.TotalExpenses);
        Assert.Equal(intern ? 0m : -20m, selected.InternalTransfers);
        Assert.Equal(intern ? 0m : 1000m, selected.StartingBalance);
        Assert.Equal(intern ? 100m : 970m, selected.Balance);
        Assert.Equal(calls, fixture.Reader.Calls);
        Assert.Equal(!historical, fixture.HasDonationFacts());
        Assert.Equal(!intern && !historical, fixture.HasAccountingFacts());
        if (intern)
            Assert.All(fixture.Reader.DonationSources, source => Assert.Equal("Source-A", source));
    }

    [Fact]
    public async Task SelectedRange_MissingFactsLoadOnceAndFailuresPropagateForRetry()
    {
        var fixture = new Fixture(false, false);
        await fixture.WarmSummaryAsync();
        var failure = new InvalidOperationException("Synthetic financial read failure");
        fixture.Reader.Failure = failure;

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Service.GetCustomSummaryAsync(fixture.Account.Fund, fixture.Start, fixture.End, "user")));

        fixture.Reader.Failure = null;
        var selected = await fixture.Service.GetCustomSummaryAsync(fixture.Account.Fund, fixture.Start, fixture.End, "user");
        Assert.Equal(100m, selected.TotalDonations);
        Assert.Equal(970m, selected.Balance);
        var calls = fixture.Reader.Calls;
        Assert.True(calls > 0);
        await fixture.Service.GetCustomSummaryAsync(fixture.Account.Fund, fixture.Start, fixture.End, "user");
        Assert.Equal(calls, fixture.Reader.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultMonth_ReusesSummaryIncludingLastDayWithoutRetainingBulkFacts(bool intern)
    {
        var fixture = new Fixture(false, intern);
        var now = DateTime.Now;
        var monthEnd = new DateTime(now.Year, now.Month, DateTime.DaysInMonth(now.Year, now.Month));
        fixture.Reader.DonationRows =
        [
            new() { Id = 1, Fund = "Shared", InternName = "Source-A", Date = monthEnd.AddHours(23), Amount = 60 },
            new() { Id = 2, Fund = "Shared", InternName = "Source-A", Date = monthEnd.AddDays(1), Amount = 900 }
        ];
        await fixture.WarmSummaryAsync();
        var state = new DateRangeStateService().InitializeDateRange(new SessionUserStateService(null!));

        var selected = await fixture.Service.GetCustomSummaryAsync(fixture.Account.Fund, state.StartDate, state.EndDate, "user");

        Assert.Equal(monthEnd, selected.EndDate);
        Assert.Equal(60m, selected.TotalDonations);
        Assert.Equal(6m, selected.TotalOverhead);
        Assert.Equal(0, fixture.Reader.Calls);
        Assert.False(fixture.HasDonationFacts());
        Assert.False(fixture.HasAccountingFacts());
    }

    [Fact]
    public async Task InternFacts_KeepCaseSensitiveSourceAndAccountIsolationWithoutAccountingReads()
    {
        var fixture = new Fixture(false, true);
        fixture.Reader.DonationRows.Add(new() { Id = 2, Fund = "Shared", InternName = "source-a", Date = fixture.Start, Amount = 200 });
        var first = await fixture.Facts.GetDonationDataAsync(fixture.Account, "user", fixture.Start, fixture.End);
        fixture.Account.AccountId = 2;
        fixture.Account.InternName = "source-a";

        var second = await fixture.Facts.GetDonationDataAsync(fixture.Account, "user", fixture.Start, fixture.End);
        var accounting = await fixture.Facts.GetAccountingDataAsync(fixture.Account, "user", fixture.Start, fixture.End);

        Assert.Equal(100d, Assert.Single(first.Donations).Amount);
        Assert.Equal("Source-A", first.Donations[0].InternName);
        Assert.Equal(200d, Assert.Single(second.Donations).Amount);
        Assert.Equal("source-a", second.Donations[0].InternName);
        Assert.Equal(new[] { "Source-A", "source-a" }, fixture.Reader.DonationSources);
        Assert.True(fixture.HasDonationFacts(1));
        Assert.True(fixture.HasDonationFacts(2));
        Assert.Empty(accounting);
        Assert.False(fixture.HasAccountingFacts());
    }

    private sealed class Fixture
    {
        private readonly CacheInvalidationVersion _versions = new();
        public DateTime Start { get; }
        public DateTime End { get; }
        public UserAccountContextAccount Account { get; }
        public RecordingReader Reader { get; }
        public DonationDataCache Donations { get; } = new(NullLogger<DonationDataCache>.Instance);
        public AccountingDataCache Accounting { get; } = new(NullLogger<AccountingDataCache>.Instance);
        public AccountFactDataService Facts { get; }
        public FinancialDashboardService Service { get; }

        public Fixture(bool historical, bool intern)
        {
            var year = DateTime.Now.Year;
            Start = new DateTime(year - (historical ? 3 : 1), 2, 10);
            End = Start.AddDays(10);
            Account = new() { AccountId = 1, Fund = "Shared", AccountingClass = "Class", AccountNumber = "100", Overhead = 10m, InternName = intern ? "Source-A" : string.Empty };
            var donationRepository = DispatchProxy.Create<IDonationReadRepository, RecordingReader>();
            Reader = (RecordingReader)donationRepository;
            Reader.DonationRows = [new() { Id = 1, Fund = "Shared", InternName = "Source-A", Date = Start.AddDays(5), Amount = 100 }];
            Reader.AccountingRows =
            [
                new() { Id = 1, AccountingClass = "Class", AccountNumber = "100", Date = new DateTime(year - 4, 1, 1), Account = "Income", Amount = 1000 },
                new() { Id = 2, AccountingClass = "Class", AccountNumber = "100", Date = Start.AddDays(5), Type = "Expense", Amount = 10 },
                new() { Id = 3, AccountingClass = "Class", AccountNumber = "100", Date = End.AddHours(23), Account = "Transfer", Amount = -20 },
                new() { Id = 4, AccountingClass = "Class", AccountNumber = "100", Date = End.AddDays(1), Type = "Expense", Amount = 100 }
            ];
            var expenseRepository = DispatchProxy.Create<IExpenseReadRepository, RecordingReader>();
            ((RecordingReader)expenseRepository).Delegate = Reader;
            var donationLoader = new DonationDataCacheLoader(donationRepository, new AccountMetadataCache(), _versions);
            var accountingLoader = new AccountingDataCacheLoader(expenseRepository);
            Facts = new AccountFactDataService(Donations, donationLoader, Accounting, accountingLoader,
                new UserDonationDataCache(), new UserAccountingDataCache(), donationRepository, expenseRepository, new AccountMetadataCache(), _versions);
            var classification = new ExpenseClassificationService();
            var calculations = new AccountCalculationService(classification, new AccountingTransactionProcessor(classification), Facts);
            Service = new FinancialDashboardService(NullLogger<FinancialDashboardService>.Instance,
                calculations, new ReverseBalanceCalculationService(classification), Donations, donationLoader, Accounting, accountingLoader,
                new Context(Account), null!, new Authorized(), new AccountBalanceCache(), _versions,
                new HomeSummaryCache(NullLogger<HomeSummaryCache>.Instance), Facts);
        }

        public Task WarmSummaryAsync()
        {
            var isIntern = !string.IsNullOrWhiteSpace(Account.InternName);
            var source = new Account { AccountId = Account.AccountId, Fund = Account.Fund, AccountingClass = Account.AccountingClass,
                AccountNumber = Account.AccountNumber, Overhead = Account.Overhead, AccountKind = isIntern ? "Intern" : "Normal", InternSourceId = Account.InternName };
            var data = new CacheRebuildData
            {
                DonationsByAccountId = new Dictionary<int, List<DonationRecord>> { [Account.AccountId] = Reader.DonationRows },
                DonationsByInternName = new Dictionary<string, List<DonationRecord>>(StringComparer.Ordinal) { ["Source-A"] = Reader.DonationRows },
                AccountingByAccountId = new Dictionary<int, List<AccountingRecord>> { [Account.AccountId] = Reader.AccountingRows }
            };
            return isIntern ? Service.WarmInternSummaryFromDataAsync(source, data) : Service.WarmHomeSummaryFromDataAsync(source, data);
        }

        public bool HasDonationFacts(int? accountId = null)
        {
            var range = AccountFactCacheWindow.GetStandardWindow(DateTime.UtcNow);
            return Donations.TryGet(new DonationDataCacheKey(accountId ?? Account.AccountId, _versions.Donations, range.StartDate, range.EndDate).Normalize(), out _);
        }

        public bool HasAccountingFacts()
        {
            var range = AccountFactCacheWindow.GetStandardWindow(DateTime.UtcNow);
            return Accounting.TryGet(new AccountingDataCacheKey(Account.AccountId, Account.AccountingClass, Account.AccountNumber,
                _versions.Accounting, range.StartDate, range.EndDate).Normalize(), out _);
        }
    }

    public class RecordingReader : DispatchProxy
    {
        public RecordingReader? Delegate { get; set; }
        public int Calls { get; private set; }
        public Exception? Failure { get; set; }
        public List<DonationRecord> DonationRows { get; set; } = [];
        public List<AccountingRecord> AccountingRows { get; set; } = [];
        public List<string> DonationSources { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (Delegate is not null) return Delegate.Invoke(method, args);
            Calls++;
            if (Failure is not null) throw Failure;
            if (method!.Name == nameof(IDonationReadRepository.GetSubAccountsByAccountIdAsync))
                return Task.FromResult(new List<SubAccount>());
            if (method.Name == nameof(IDonationReadRepository.GetInternDonationsByInternNameAndDateRangeAsync))
            {
                var source = (string)args![0]!;
                DonationSources.Add(source);
                var start = (DateTime)args[1]!;
                var end = (DateTime)args[2]!;
                return Task.FromResult(DonationRows.Where(row => row.InternName == source && row.Date >= start && row.Date <= end).ToList());
            }
            if (method.Name == nameof(IDonationReadRepository.GetDonationsForAccountScopeAsync))
            {
                var start = (DateTime)args![2]!;
                var end = (DateTime)args[3]!;
                return Task.FromResult(DonationRows.Where(row => row.Date >= start && row.Date <= end).ToList());
            }
            if (method.Name == nameof(IExpenseReadRepository.GetAccountingDataForAccountAsync))
            {
                var start = (DateTime)args![2]!;
                var end = (DateTime)args[3]!;
                return Task.FromResult(AccountingRows.Where(row => row.Date >= start && row.Date <= end).ToList());
            }
            throw new InvalidOperationException($"Unexpected repository call: {method.Name}");
        }
    }

    private sealed class Context(UserAccountContextAccount account) : IUserAccountContextService
    {
        public Task<UserAccountContext?> GetContextAsync(string userId, bool isAdminOrViewerHint = false) =>
            Task.FromResult<UserAccountContext?>(new UserAccountContext { Accounts = [account] });
        public UserAccountContextAccount? ResolveSelectedAccount(UserAccountContext context, string? preferredIdentity) => account;
        public void Invalidate(string userId) { }
    }

    private sealed class Authorized : IUserAuthorizationService
    {
        public Task<UserAuthorizationResult> ValidateUserAsync(string userIdentifier) => Allowed();
        public Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, int accountId) => Allowed();
        public Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, string accountFund) => Allowed();
        private static Task<UserAuthorizationResult> Allowed() => Task.FromResult(new UserAuthorizationResult(true, true, false, false, 1, string.Empty));
    }
}