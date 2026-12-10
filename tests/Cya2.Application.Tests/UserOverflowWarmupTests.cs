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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cya2.Application.Tests;

public sealed class UserOverflowWarmupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedDonorsReuseBroadSharedOrUserOverflowFactsAndCurrentContacts(bool overflow)
    {
        var standard = AccountFactCacheWindow.GetStandardWindow(DateTime.UtcNow);
        var fixture = overflow ? new Fixture() : new Fixture(range: new DateRange(standard.StartDate.AddDays(1), standard.StartDate.AddDays(3)));
        Assert.Null(await fixture.CachedDonorsAsync());
        Assert.Empty(fixture.Reader.DonationRanges);
        await fixture.ReadDonationsAsync();
        var reads = fixture.Reader.DonationRanges.Count;
        var page = Assert.IsType<DonorPageDataDto>(await fixture.CachedDonorsAsync());
        Assert.Equal(100m, Assert.Single(page.Donors).Total);
        Assert.Equal("contact@example.test", page.Donors[0].Email);
        Assert.Equal(reads, fixture.Reader.DonationRanges.Count);
        Assert.Equal(1, fixture.Reader.ContactReads);
        if (overflow)
        {
            Assert.Null(await fixture.CachedDonorsAsync("other"));
            fixture.UserDonations.RemoveUser("user");
            Assert.Null(await fixture.CachedDonorsAsync());
        }
        fixture.Versions.Invalidate(CacheDataDomains.Donations);
        Assert.Null(await fixture.CachedDonorsAsync());
    }

    [Fact]
    public async Task CachedDonorsDoNotPopulateMissingContactsOrUncoveredFutureDates()
    {
        var standard = AccountFactCacheWindow.GetStandardWindow(DateTime.UtcNow);
        var fixture = new Fixture(range: new DateRange(standard.EndDate.AddDays(-2), standard.EndDate));
        await fixture.Facts.GetDonationDataAsync(fixture.Account, "user", fixture.Range.StartDate, fixture.Range.EndDate);
        Assert.Null(await fixture.CachedDonorsAsync());
        Assert.Equal(0, fixture.Reader.ContactReads);
        await fixture.ReadDonationsAsync();
        Assert.Null(await fixture.CachedDonors.TryGetAsync(fixture.Account.Fund, "All", new DateRange(fixture.Range.StartDate, standard.EndDate.AddDays(1)), "user"));
        Assert.Single(fixture.Reader.DonationRanges);
    }

    [Fact]
    public async Task CachedReportingReads_ColdCacheDoesNotLoadFactsOrContacts()
    {
        var fixture = new Fixture();
        Assert.Null(await fixture.CachedDonationsAsync());
        Assert.Null(await fixture.CachedExpensesAsync());
        Assert.Empty(fixture.Reader.DonationRanges);
        Assert.Empty(fixture.Reader.AccountingRanges);
        Assert.Equal(0, fixture.Reader.ContactReads);
    }

    [Fact]
    public async Task CachedInternReporting_UsesSourceIdentityWithoutFundMatchingOrAccounting()
    {
        var fixture = new Fixture();
        fixture.Account.InternName = "Opaque-Source-A";
        fixture.Reader.DonationRows[0].InternName = fixture.Account.InternName;
        fixture.Reader.DonationRows[0].Fund = "Unrelated donation display value";
        await fixture.Warmup.WarmAsync(fixture.Account, "user", fixture.Range);

        var data = Assert.IsType<DonationDataDto>(await fixture.CachedDonationsAsync());

        Assert.Equal("Opaque-Source-A", data.SelectedAccount);
        Assert.Equal(100d, Assert.Single(data.Donations).Amount);
        Assert.Equal(["Opaque-Source-A"], fixture.Reader.InternSources);
        Assert.Empty(fixture.Reader.AccountingRanges);
        Assert.Equal(1, fixture.Reader.ContactReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedReportingReads_ReuseCompleteSharedOrOverflowCoverage(bool overflow)
    {
        var standard = AccountFactCacheWindow.GetStandardWindow(DateTime.UtcNow);
        var fixture = overflow ? new Fixture() : new Fixture(range: new DateRange(standard.StartDate.AddDays(1), standard.StartDate.AddDays(3)));
        await fixture.ReadDonationsAsync();
        await fixture.ReadExpensesAsync();
        var donationReads = fixture.Reader.DonationRanges.Count;
        var accountingReads = fixture.Reader.AccountingRanges.Count;

        var donations = await fixture.CachedDonationsAsync();
        var expenses = await fixture.CachedExpensesAsync();

        Assert.Equal(100d, Assert.Single(Assert.IsType<DonationDataDto>(donations).Donations).Amount);
        Assert.Equal("contact@example.test", donations!.DonorContacts[7].Email);
        Assert.Equal(10m, Assert.IsType<ExpenseDataDto>(expenses).ExpenseTotal);
        Assert.Equal(donationReads, fixture.Reader.DonationRanges.Count);
        Assert.Equal(accountingReads, fixture.Reader.AccountingRanges.Count);
        Assert.Equal(1, fixture.Reader.ContactReads);
    }

    [Fact]
    public async Task CachedReportingReads_MissingContactsDoNotPopulateTheContactCache()
    {
        var fixture = new Fixture();
        await fixture.Facts.GetDonationDataAsync(fixture.Account, "user", fixture.Range.StartDate, fixture.Range.EndDate);

        Assert.Null(await fixture.CachedDonationsAsync());
        Assert.Single(fixture.Reader.DonationRanges);
        Assert.Empty(fixture.Reader.AccountingRanges);
        Assert.Equal(0, fixture.Reader.ContactReads);
    }

    [Fact]
    public async Task CachedReportingReads_RejectRevokedAccessAndStaleGenerations()
    {
        var fixture = new Fixture();
        await fixture.ReadDonationsAsync();
        fixture.Authorization.Allowed = false;
        Assert.Null(await fixture.CachedDonationsAsync());
        Assert.Null(await fixture.CachedExpensesAsync());

        fixture.Authorization.Allowed = true;
        fixture.Versions.Invalidate(CacheDataDomains.Donations | CacheDataDomains.Accounting);
        Assert.Null(await fixture.CachedDonationsAsync());
        Assert.Null(await fixture.CachedExpensesAsync());
        Assert.Single(fixture.Reader.DonationRanges);
        Assert.Single(fixture.Reader.AccountingRanges);
    }

    [Fact]
    public async Task CachedFactReads_RejectPartialCoverageAndOtherUsersWithoutQueries()
    {
        var fixture = new Fixture();
        await fixture.ReadDonationsAsync();
        Assert.False(fixture.Facts.TryGetDonationData(fixture.Account, "user", fixture.Range.StartDate.AddDays(-1), fixture.Range.EndDate, out _));
        Assert.False(fixture.Facts.TryGetAccountingData(fixture.Account, "user", fixture.Range.StartDate, fixture.Range.EndDate.AddDays(1), out _));
        Assert.False(fixture.Facts.TryGetDonationData(fixture.Account, "other", fixture.Range.StartDate, fixture.Range.EndDate, out _));
        Assert.False(fixture.Facts.TryGetAccountingData(fixture.Account, "other", fixture.Range.StartDate, fixture.Range.EndDate, out _));
        Assert.Single(fixture.Reader.DonationRanges);
        Assert.Single(fixture.Reader.AccountingRanges);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task OutOfWindowPageRead_WarmsBothDomainsAndContactsForNavigation(bool donationsFirst, bool future)
    {
        var fixture = new Fixture(future);
        if (donationsFirst) await fixture.ReadDonationsAsync();
        else await fixture.ReadExpensesAsync();

        fixture.AssertOverflowCoverage();
        fixture.AssertSharedCachesEmpty();
        Assert.Equal(new DateRange(fixture.Range.StartDate, DateRange.EndOfDay(fixture.Range.EndDate)), Assert.Single(fixture.Reader.DonationRanges));
        Assert.Equal(fixture.Reader.DonationRanges[0], Assert.Single(fixture.Reader.AccountingRanges));
        Assert.Equal([fixture.Account.AccountId], fixture.Reader.DonationAccountIds);
        Assert.Equal(1, fixture.Reader.ContactReads);

        var donations = await fixture.ReadDonationsAsync();
        var expenses = await fixture.ReadExpensesAsync();

        Assert.Equal(100d, Assert.Single(donations.Donations).Amount);
        Assert.Equal("contact@example.test", donations.DonorContacts[7].Email);
        Assert.Equal(10m, expenses.ExpenseTotal);
        Assert.Single(fixture.Reader.DonationRanges);
        Assert.Single(fixture.Reader.AccountingRanges);
        Assert.Equal(1, fixture.Reader.ContactReads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StandardWindowPageRead_DoesNotPrefetchTheOtherDomain(bool donationsFirst)
    {
        var standard = AccountFactCacheWindow.GetStandardWindow(DateTime.UtcNow);
        var fixture = new Fixture(range: new DateRange(standard.StartDate.AddDays(1), standard.StartDate.AddDays(3)));
        if (donationsFirst) await fixture.ReadDonationsAsync();
        else await fixture.ReadExpensesAsync();

        Assert.Equal(donationsFirst ? 1 : 0, fixture.Reader.DonationRanges.Count);
        Assert.Equal(donationsFirst ? 0 : 1, fixture.Reader.AccountingRanges.Count);
        Assert.False(fixture.UserDonations.TryGet(fixture.DonationKey(), out _));
        Assert.False(fixture.UserAccounting.TryGet(fixture.AccountingKey(), out _));
    }

    [Fact]
    public async Task OverlappingSelection_PrefetchesOnlyTheOutsideSegmentAndReusesPartialCoverage()
    {
        var standard = AccountFactCacheWindow.GetStandardWindow(DateTime.UtcNow);
        var fixture = new Fixture(range: new DateRange(standard.StartDate.AddDays(-4), standard.StartDate.AddDays(2)));
        await fixture.Facts.GetDonationDataAsync(fixture.Account, "user", standard.StartDate, standard.EndDate);
        await fixture.Facts.GetAccountingDataAsync(fixture.Account, "user", standard.StartDate, standard.EndDate);
        await fixture.Warmup.WarmAsync(fixture.Account, "user", new DateRange(fixture.Range.StartDate, standard.StartDate.AddDays(-3)));
        fixture.Reader.DonationRanges.Clear();
        fixture.Reader.AccountingRanges.Clear();

        await fixture.ReadExpensesAsync();

        var expected = new DateRange(standard.StartDate.AddDays(-2), DateRange.EndOfDay(standard.StartDate.AddDays(-1)));
        Assert.Equal(expected, Assert.Single(fixture.Reader.DonationRanges));
        Assert.Equal(expected, Assert.Single(fixture.Reader.AccountingRanges));
        Assert.True(fixture.UserDonations.TryGet(fixture.DonationKey(), fixture.Range.StartDate, standard.StartDate.AddDays(-1), out _));
        Assert.True(fixture.UserAccounting.TryGet(fixture.AccountingKey(), fixture.Range.StartDate, standard.StartDate.AddDays(-1), out _));
        Assert.False(fixture.UserDonations.TryGet(fixture.DonationKey(), fixture.Range.StartDate, fixture.Range.EndDate, out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CounterpartFailure_DoesNotHideRequestedDataAndCanBeRetried(bool donationsFirst)
    {
        var fixture = new Fixture();
        fixture.Reader.FailAccounting = donationsFirst;
        fixture.Reader.FailDonations = !donationsFirst;
        if (donationsFirst) Assert.Single((await fixture.ReadDonationsAsync()).Donations);
        else Assert.Equal(10m, (await fixture.ReadExpensesAsync()).ExpenseTotal);

        Assert.Single(fixture.Logger.Messages);
        Assert.Contains("overflow prefetch failed", fixture.Logger.Messages[0]);
        Assert.DoesNotContain(fixture.Account.Fund, fixture.Logger.Messages[0]);
        fixture.Reader.FailAccounting = false;
        fixture.Reader.FailDonations = false;
        await fixture.Warmup.WarmAsync(fixture.Account, "user", fixture.Range);

        fixture.AssertOverflowCoverage();
        Assert.Equal(donationsFirst ? 1 : 2, fixture.Reader.DonationRanges.Count);
        Assert.Equal(donationsFirst ? 2 : 1, fixture.Reader.AccountingRanges.Count);
    }

    [Fact]
    public async Task ContactPrefetchFailure_DoesNotFailExpensesAndContactLoadRemainsRetryable()
    {
        var fixture = new Fixture();
        fixture.Reader.FailContacts = true;

        Assert.Equal(10m, (await fixture.ReadExpensesAsync()).ExpenseTotal);
        Assert.Single(fixture.Logger.Messages);
        fixture.AssertOverflowCoverage();
        fixture.Reader.FailContacts = false;
        var donations = await fixture.ReadDonationsAsync();

        Assert.Equal("contact@example.test", donations.DonorContacts[7].Email);
        Assert.Equal(2, fixture.Reader.ContactReads);
        Assert.Single(fixture.Reader.DonationRanges);
        Assert.Single(fixture.Reader.AccountingRanges);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnauthorizedPageRead_DoesNotStartEitherDomain(bool donationsFirst)
    {
        var fixture = new Fixture();
        fixture.Authorization.Allowed = false;
        if (donationsFirst) Assert.Empty((await fixture.ReadDonationsAsync()).Donations);
        else Assert.Empty((await fixture.ReadExpensesAsync()).ExpenseTransactions);

        Assert.Empty(fixture.Reader.DonationRanges);
        Assert.Empty(fixture.Reader.AccountingRanges);
        Assert.Equal(0, fixture.Reader.ContactReads);
    }

    [Fact]
    public async Task InternWarmup_UsesExactSourceIdWithoutAccounting()
    {
        var fixture = new Fixture();
        fixture.Account.InternName = "Opaque-Source-A";
        fixture.Reader.DonationRows[0].InternName = fixture.Account.InternName;

        await fixture.Warmup.WarmAsync(fixture.Account, "user", fixture.Range);
        var rows = await fixture.Facts.GetDonationDataAsync(fixture.Account, "user", fixture.Range.StartDate, fixture.Range.EndDate);

        Assert.Equal("Opaque-Source-A", Assert.Single(rows.Donations).InternName);
        Assert.Equal(["Opaque-Source-A"], fixture.Reader.InternSources);
        Assert.Empty(fixture.Reader.DonationAccountIds);
        Assert.Empty(fixture.Reader.AccountingRanges);
        Assert.False(fixture.UserAccounting.TryGet(fixture.AccountingKey(), out _));
    }

    [Fact]
    public async Task ConcurrentOppositePageReads_ShareTheSameFinancialLoads()
    {
        var fixture = new Fixture();
        fixture.Reader.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var donations = fixture.ReadDonationsAsync();
        var expenses = fixture.ReadExpensesAsync();

        Assert.Single(fixture.Reader.DonationRanges);
        Assert.Single(fixture.Reader.AccountingRanges);
        fixture.Reader.Pending.SetResult();
        await Task.WhenAll(donations, expenses);

        Assert.Single((await donations).Donations);
        Assert.Equal(10m, (await expenses).ExpenseTotal);
        Assert.Single(fixture.Reader.DonationRanges);
        Assert.Single(fixture.Reader.AccountingRanges);
    }

    [Fact]
    public async Task UserIsolationAndLogout_ApplyToBothPrefetchedDomains()
    {
        var fixture = new Fixture();
        await fixture.ReadDonationsAsync();
        Assert.False(fixture.UserDonations.TryGet(fixture.DonationKey("other"), out _));
        Assert.False(fixture.UserAccounting.TryGet(fixture.AccountingKey("other"), out _));
        await fixture.Warmup.WarmAsync(fixture.Account, "other", fixture.Range);
        new UserScopedCacheInvalidator(fixture.UserDonations, fixture.UserAccounting).RemoveUser("user");

        Assert.False(fixture.UserDonations.TryGet(fixture.DonationKey(), out _));
        Assert.False(fixture.UserAccounting.TryGet(fixture.AccountingKey(), out _));
        fixture.AssertOverflowCoverage("other");
        await fixture.ReadExpensesAsync();
        fixture.AssertOverflowCoverage();
        Assert.Equal(3, fixture.Reader.DonationRanges.Count);
        Assert.Equal(3, fixture.Reader.AccountingRanges.Count);
    }

    [Fact]
    public async Task DonationInvalidation_RefetchesOnlyDonationCoverage()
    {
        var fixture = new Fixture();
        await fixture.ReadExpensesAsync();
        fixture.Versions.Invalidate(CacheDataDomains.Donations);
        fixture.UserDonations.RemoveStaleGenerations(fixture.Versions.Donations);
        fixture.Reader.DonationRows[0].Amount = 250;

        var donations = await fixture.ReadDonationsAsync();

        Assert.Equal(250d, Assert.Single(donations.Donations).Amount);
        Assert.Equal(2, fixture.Reader.DonationRanges.Count);
        Assert.Single(fixture.Reader.AccountingRanges);
        fixture.AssertOverflowCoverage();
    }

    [Fact]
    public async Task LogoutDuringWarmup_PreventsEitherMonetaryCacheFromRepopulating()
    {
        var fixture = new Fixture();
        fixture.Reader.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var warmup = fixture.Warmup.WarmAsync(fixture.Account, "user", fixture.Range);
        Assert.Single(fixture.Reader.DonationRanges);
        Assert.Single(fixture.Reader.AccountingRanges);
        new UserScopedCacheInvalidator(fixture.UserDonations, fixture.UserAccounting).RemoveUser("user");
        fixture.Reader.Pending.SetResult();
        await warmup;

        Assert.False(fixture.UserDonations.TryGet(fixture.DonationKey(), out _));
        Assert.False(fixture.UserAccounting.TryGet(fixture.AccountingKey(), out _));
        fixture.AssertSharedCachesEmpty();
    }

    [Fact]
    public async Task LowLevelAccountingRead_DoesNotSpeculativelyLoadDonationHistory()
    {
        var fixture = new Fixture();
        await fixture.Facts.GetAccountingDataAsync(fixture.Account, "user", fixture.Range.StartDate, fixture.Range.EndDate);
        Assert.Single(fixture.Reader.AccountingRanges);
        Assert.Empty(fixture.Reader.DonationRanges);
    }

    private sealed class Fixture
    {
        public UserAccountContextAccount Account { get; } = new() { AccountId = 42, Fund = "Primary A", AccountingClass = "Class A", AccountNumber = "100" };
        public DateRange Range { get; }
        public CacheInvalidationVersion Versions { get; } = new();
        public UserDonationDataCache UserDonations { get; } = new();
        public UserAccountingDataCache UserAccounting { get; } = new();
        private DonationDataCache SharedDonations { get; } = new(NullLogger<DonationDataCache>.Instance);
        private AccountingDataCache SharedAccounting { get; } = new(NullLogger<AccountingDataCache>.Instance);
        public AccountFactDataService Facts { get; }
        public UserOverflowWarmupService Warmup { get; }
        public ReaderProxy Reader { get; }
        public Authorization Authorization { get; } = new();
        public RecordingLogger Logger { get; } = new();
        private DonationService Donations { get; }
        private ExpenseService Expenses { get; }
        public CachedDonorPageService CachedDonors { get; }

        public Fixture(bool future = false, DateRange? range = null)
        {
            var start = new DateTime(DateTime.UtcNow.Year + (future ? 2 : -3), 2, 1);
            Range = range ?? new DateRange(start, start.AddDays(5));
            var donationRepository = DispatchProxy.Create<IDonationReadRepository, ReaderProxy>();
            Reader = (ReaderProxy)donationRepository;
            Reader.DonationRows = [new() { Id = 1, DonorId = 7, Fund = Account.Fund, DonorDisplayName = "Example", Date = Range.EndDate.AddHours(23), Amount = 100 }];
            Reader.AccountingRows = [new() { Id = 1, AccountingClass = Account.AccountingClass!, AccountNumber = Account.AccountNumber, Type = "Expense", Date = Range.EndDate.AddHours(23), Amount = 10 }];
            var expenses = DispatchProxy.Create<IExpenseReadRepository, ReaderProxy>();
            ((ReaderProxy)expenses).Owner = Reader;
            var contactRepository = DispatchProxy.Create<IDonorContactReadRepository, ReaderProxy>();
            ((ReaderProxy)contactRepository).Owner = Reader;
            var metadata = new AccountMetadataCache();
            metadata.Set(Account.AccountId, Versions.GetGeneration(CacheDataDomains.AccountMetadata), new AccountMetadataSnapshot(new Account { AccountId = Account.AccountId, Fund = Account.Fund }, []));
            Facts = new(SharedDonations, new DonationDataCacheLoader(donationRepository, metadata, Versions),
                SharedAccounting, new AccountingDataCacheLoader(expenses), UserDonations, UserAccounting,
                donationRepository, expenses, metadata, Versions);
            var contacts = new DonorContactHydrationService(contactRepository, new DonorContactCache(), Versions, new DonorIdentityResolver());
            Warmup = new(Facts, contacts, Logger);
            var context = new Context(Account);
            CachedDonors = new(Authorization, context, Facts, metadata, new DonorSummaryCache(), contacts, Versions,
                new DonorFrequencyService(), new DonorMissingGiftService(), new DonorIdentityResolver(), NullLogger<CachedDonorPageService>.Instance);
            Donations = new(context, Facts, contacts, NullLogger<DonationService>.Instance, Authorization, Warmup);
            Expenses = new(NullLogger<ExpenseService>.Instance, context, Facts,
                new AccountingTransactionProcessor(new ExpenseClassificationService()), Authorization, Warmup);
        }

        public Task<DonationDataDto> ReadDonationsAsync() => Donations.GetDonationDataAsync(Account.Fund, "All", Range, "user");
        public Task<ExpenseDataDto> ReadExpensesAsync() => Expenses.GetExpenseDataAsync(Account.Fund, Range, "user");
        public Task<DonationDataDto?> CachedDonationsAsync() => Donations.TryGetCachedDonationDataAsync(
            string.IsNullOrWhiteSpace(Account.InternName) ? Account.Fund : Account.InternName, "All", Range, "user");
        public Task<ExpenseDataDto?> CachedExpensesAsync() => Expenses.TryGetCachedExpenseDataAsync(Account.Fund, Range, "user");
        public Task<DonorPageDataDto?> CachedDonorsAsync(string user = "user") => CachedDonors.TryGetAsync(
            string.IsNullOrWhiteSpace(Account.InternName) ? Account.Fund : Account.InternName, "All", Range, user);
        public UserDonationDataCacheKey DonationKey(string user = "user") => new(user, Account.AccountId, Versions.Donations);
        public UserAccountingDataCacheKey AccountingKey(string user = "user") => new(user, Account.AccountId, Account.AccountingClass, Account.AccountNumber, Versions.Accounting);
        public void AssertOverflowCoverage(string user = "user")
        {
            Assert.True(UserDonations.TryGet(DonationKey(user), Range.StartDate, Range.EndDate, out _));
            Assert.True(UserAccounting.TryGet(AccountingKey(user), Range.StartDate, Range.EndDate, out _));
        }
        public void AssertSharedCachesEmpty()
        {
            var standard = AccountFactCacheWindow.GetStandardWindow(DateTime.UtcNow);
            Assert.False(SharedDonations.TryGet(new(Account.AccountId, Versions.Donations, standard.StartDate, standard.EndDate), out _));
            Assert.False(SharedAccounting.TryGet(new(Account.AccountId, Account.AccountingClass, Account.AccountNumber, Versions.Accounting, standard.StartDate, standard.EndDate), out _));
        }
    }

    public class ReaderProxy : DispatchProxy
    {
        public ReaderProxy? Owner { get; set; }
        public List<DateRange> DonationRanges { get; } = [];
        public List<DateRange> AccountingRanges { get; } = [];
        public List<int> DonationAccountIds { get; } = [];
        public List<string> InternSources { get; } = [];
        public List<DonationRecord> DonationRows { get; set; } = [];
        public List<AccountingRecord> AccountingRows { get; set; } = [];
        public int ContactReads { get; private set; }
        public bool FailDonations { get; set; }
        public bool FailAccounting { get; set; }
        public bool FailContacts { get; set; }
        public TaskCompletionSource? Pending { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (Owner is not null) return Owner.Invoke(method, args);
            switch (method!.Name)
            {
                case nameof(IDonationReadRepository.GetDonationsForAccountScopeAsync):
                    DonationAccountIds.Add((int)args![0]!);
                    return ReadDonationsAsync((DateTime)args[2]!, (DateTime)args[3]!);
                case nameof(IDonationReadRepository.GetInternDonationsByInternNameAndDateRangeAsync):
                    InternSources.Add((string)args![0]!);
                    return ReadDonationsAsync((DateTime)args[1]!, (DateTime)args[2]!, (string)args[0]!);
                case nameof(IExpenseReadRepository.GetAccountingDataForAccountAsync):
                    return ReadAccountingAsync((DateTime)args![2]!, (DateTime)args[3]!);
                case nameof(IDonorContactReadRepository.GetByDonorIdsAsync):
                    ContactReads++;
                    if (FailContacts) throw new InvalidOperationException("Synthetic contact read failure.");
                    return Task.FromResult(((IEnumerable<long>)args![0]!).Select(id => new DonorContactRecord { DonorId = id, ContactType = "Email", ContactValue = "contact@example.test" }).ToList());
                default: throw new InvalidOperationException($"Unexpected repository call: {method.Name}");
            }
        }
        private async Task<List<DonationRecord>> ReadDonationsAsync(DateTime start, DateTime end, string? source = null)
        {
            DonationRanges.Add(new(start, end));
            if (Pending is not null) await Pending.Task;
            if (FailDonations) throw new InvalidOperationException("Synthetic donation read failure.");
            return DonationRows.Where(row => row.Date >= start && row.Date <= end && (source is null || string.Equals(row.InternName, source, StringComparison.Ordinal))).ToList();
        }
        private async Task<List<AccountingRecord>> ReadAccountingAsync(DateTime start, DateTime end)
        {
            AccountingRanges.Add(new(start, end));
            if (Pending is not null) await Pending.Task;
            if (FailAccounting) throw new InvalidOperationException("Synthetic accounting read failure.");
            return AccountingRows.Where(row => row.Date >= start && row.Date <= end).ToList();
        }
    }

    private sealed class Context(UserAccountContextAccount account) : IUserAccountContextService, ICachedUserAccountContextService
    {
        public bool TryGetContext(string userId, UserAuthorizationResult authorization, out UserAccountContext context)
        {
            context = new() { UserId = authorization.UserId, Accounts = [account] };
            return authorization.IsAuthorized;
        }
        public Task<UserAccountContext?> GetContextAsync(string userId, bool isAdminOrViewerHint = false) =>
            Task.FromResult<UserAccountContext?>(new() { Accounts = [account] });
        public UserAccountContextAccount? ResolveSelectedAccount(UserAccountContext context, string? preferredIdentity) => account;
        public void Invalidate(string userId) { }
    }

    private sealed class Authorization : IUserAuthorizationService
    {
        public bool Allowed { get; set; } = true;
        public Task<UserAuthorizationResult> ValidateUserAsync(string userIdentifier) => Task.FromResult(new UserAuthorizationResult(Allowed, true, false, false, 1, ""));
        public Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, int accountId) => ValidateUserAsync(userIdentifier);
        public Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, string accountFund) => ValidateUserAsync(userIdentifier);
    }

    private sealed class RecordingLogger : ILogger<UserOverflowWarmupService>
    {
        public List<string> Messages { get; } = [];
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Messages) Messages.Add(formatter(state, exception));
        }
    }
}