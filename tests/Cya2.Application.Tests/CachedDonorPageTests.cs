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

public sealed class CachedDonorPageTests
{
    [Fact]
    public async Task CoveredEmptyRangeIsAValidHitWithoutContactRows()
    {
        var fixture = new Fixture();
        fixture.Facts.Rows.Clear();
        fixture.Contacts.InvalidateAll();
        var page = Assert.IsType<DonorPageDataDto>(await fixture.ReadAsync());
        Assert.Empty(page.Donors);
        Assert.Equal("Primary", page.SelectedAccount);
        Assert.Single(page.UserAccounts);
    }

    [Theory]
    [InlineData("All", 60)]
    [InlineData("Primary", 30)]
    [InlineData("Sub_2", 30)]
    public async Task CachedFacts_ProjectCombinedOrSeparateDonorsAndContactsWithoutPopulatingCaches(string selection, decimal total)
    {
        var fixture = new Fixture();
        var page = Assert.IsType<DonorPageDataDto>(await fixture.ReadAsync(selection));
        var donor = Assert.Single(page.Donors);
        Assert.Equal(7, donor.DonorId);
        Assert.Equal(total, donor.Total);
        Assert.Equal("current@example.test", donor.Email);
        Assert.Equal("555-0100", donor.PhoneMobile);
        Assert.Equal("123 Example Street", donor.AddressSummary);
        Assert.Equal([42], fixture.Authorization.AccountIds);
        Assert.Equal("Primary", page.SelectedAccount);
        Assert.False(fixture.Summaries.TryGet(fixture.AllScope, fixture.Range.StartDate, fixture.Range.EndDate,
            fixture.Versions.Donations, fixture.Versions.DonorContacts, fixture.Versions.Authorization, out _));
        Assert.DoesNotContain(fixture.Logger.Messages, message => message.Contains("current@example.test", StringComparison.Ordinal)
            || message.Contains("Private giver", StringComparison.Ordinal) || message.Contains("Primary", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("context")]
    [InlineData("facts")]
    [InlineData("contacts")]
    [InlineData("authorization")]
    [InlineData("account")]
    [InlineData("Sub_1")]
    public async Task MissingOrUnauthorizedDataReturnsCacheMissWithoutAnyRepositoryRead(string missing)
    {
        var fixture = new Fixture();
        if (missing == "context") fixture.Context.Available = false;
        if (missing == "facts") fixture.Facts.Available = false;
        if (missing == "contacts") fixture.Contacts.InvalidateAll();
        if (missing == "authorization") fixture.Authorization.Allowed = false;
        Assert.Null(await fixture.ReadAsync(missing == "Sub_1" ? missing : "All", missing == "account" ? "Unlisted" : null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactCachedSummaryDoesNotRequireFactsOrContactReads(bool allDates)
    {
        var fixture = new Fixture();
        fixture.Facts.Available = false;
        fixture.Contacts.InvalidateAll();
        fixture.PutSummary(allDates);
        var result = Assert.IsType<DonorPageDataDto>(await fixture.ReadAsync(allDates: allDates));
        Assert.Equal("Cached giver", Assert.Single(result.Donors).Name);
        Assert.Equal("cached@example.test", result.Donors[0].Email);
        Assert.Equal(0, fixture.Facts.Probes);
    }

    [Fact]
    public async Task AllDatesReusesNormalSelectionCacheButNotAnotherAccountsOrGenericFundEntry()
    {
        var fixture = new Fixture();
        fixture.Summaries.Set("funds|Merged||Primary||Separate", DateTime.MinValue.Date, DateTime.MaxValue.Date,
            fixture.Versions.Donations, fixture.Versions.DonorContacts, fixture.Versions.Authorization,
            [new() { DonorId = 999, Name = "Unscoped giver" }]);
        Assert.Null(await fixture.ReadAsync(allDates: true));
        var normal = await fixture.NormalService.GetDonorSummariesForSelectionAsync(new AccountOptionDto
        {
            AccountId = 42, Fund = "Primary"
        }, "All", null, "user");
        fixture.Facts.Available = false;
        var cached = Assert.IsType<DonorPageDataDto>(await fixture.ReadAsync(allDates: true));
        Assert.Equal(60m, Assert.Single(cached.Donors).Total);
        Assert.Equal(Assert.Single(normal).Name, cached.Donors[0].Name);
        fixture.Account.AccountId = 43;
        fixture.Metadata.Set(43, fixture.Versions.GetGeneration(CacheDataDomains.AccountMetadata),
            new AccountMetadataSnapshot(new Account { AccountId = 43 }, fixture.Facts.Subs));
        Assert.Null(await fixture.ReadAsync(allDates: true));
    }

    [Fact]
    public async Task AllDatesWithoutExactSummaryDoesNotUsePartialDateFacts()
    {
        var fixture = new Fixture();
        Assert.Null(await fixture.ReadAsync(allDates: true));
        Assert.Equal(0, fixture.Facts.Probes);
    }

    [Theory]
    [InlineData(CacheDataDomains.Donations)]
    [InlineData(CacheDataDomains.DonorContacts)]
    [InlineData(CacheDataDomains.Authorization)]
    public async Task InvalidationRejectsSavedSummaryAndUncoveredFacts(CacheDataDomains domain)
    {
        var fixture = new Fixture();
        fixture.PutSummary(false);
        fixture.Facts.Available = false;
        fixture.Versions.Invalidate(domain);
        Assert.Null(await fixture.ReadAsync());
    }

    [Fact]
    public async Task GenerationChangeDuringAuthorizationRejectsTheResult()
    {
        var fixture = new Fixture();
        fixture.Authorization.OnAccountCheck = () => fixture.Versions.Invalidate(CacheDataDomains.Accounting);
        Assert.Null(await fixture.ReadAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InternIdentityIsCaseSensitiveAndIgnoresDonationDisplayFunds(bool allDates)
    {
        var fixture = new Fixture();
        fixture.Account.InternName = "Source-A";
        fixture.Facts.Rows[0].Fund = "Unrelated display";
        fixture.Facts.Rows.RemoveRange(1, 2);
        if (allDates)
        {
            fixture.Summaries.Set("account:42|intern:8:Source-A|funds|" + Cya2.Core.Utilities.InternAccountUtility.BuildInternFund("Source-A"),
                DateTime.MinValue.Date, DateTime.MaxValue.Date, fixture.Versions.Donations, fixture.Versions.DonorContacts,
                fixture.Versions.Authorization, [new() { DonorId = 7, Name = "Intern cached giver", Total = 10 }]);
        }
        var result = Assert.IsType<DonorPageDataDto>(await fixture.ReadAsync(account: "Source-A", allDates: allDates));
        Assert.Equal("Source-A", result.SelectedAccount);
        Assert.Equal(10m, Assert.Single(result.Donors).Total);
        Assert.EndsWith(" (Intern)", Assert.Single(result.UserAccounts).DisplayName);
        Assert.Null(await fixture.ReadAsync(account: "source-a", allDates: allDates));
    }

    [Fact]
    public void SummaryCacheIsolatesMutablePageFormattingAndMissingMonths()
    {
        var fixture = new Fixture();
        var input = new DonorSummaryDto { Name = "Stored", MissingMonths = ["January 2026"] };
        fixture.Summaries.Set("scope", fixture.Range.StartDate, fixture.Range.EndDate, 1, 1, 1, [input]);
        input.Name = "Mutated input";
        input.MissingMonths.Clear();
        Assert.True(fixture.Summaries.TryGet("scope", fixture.Range.StartDate, fixture.Range.EndDate, 1, 1, 1, out var first));
        first[0].DisplayName = "Page-only format";
        first[0].MissingMonths.Clear();
        Assert.True(fixture.Summaries.TryGet("scope", fixture.Range.StartDate, fixture.Range.EndDate, 1, 1, 1, out var second));
        Assert.Equal("Stored", second[0].Name);
        Assert.Empty(second[0].DisplayName);
        Assert.Equal(["January 2026"], second[0].MissingMonths);
    }

    private sealed class Fixture
    {
        public UserAccountContextAccount Account { get; } = new() { AccountId = 42, Fund = "Primary", DisplayName = "Synthetic account" };
        public DateRange Range { get; } = new(new DateTime(2026, 1, 1), new DateTime(2026, 1, 31));
        public CacheInvalidationVersion Versions { get; } = new();
        public DonorSummaryCache Summaries { get; } = new();
        public DonorContactCache Contacts { get; } = new();
        public Facts Facts { get; }
        public Context Context { get; }
        public Authorization Authorization { get; } = new();
        public RecordingLogger Logger { get; } = new();
        public AccountMetadataCache Metadata { get; } = new();
        public DonorService NormalService { get; }
        public string AllScope => "account:42|intern:0:|funds|Merged||Primary||Separate";
        private readonly CachedDonorPageService service;

        public Fixture()
        {
            Facts = new(Range);
            Context = new(Account);
            var metadata = Metadata;
            metadata.Set(42, Versions.GetGeneration(CacheDataDomains.AccountMetadata), new AccountMetadataSnapshot(new Account { AccountId = 42 }, Facts.Subs));
            Contacts.Set(7, Versions.DonorContacts,
            [
                new() { DonorId = 7, ContactType = "Email", ContactValue = "current@example.test" },
                new() { DonorId = 7, ContactType = "MobilePhone", ContactValue = "555-0100" },
                new() { DonorId = 7, ContactType = "AddressLine1", ContactValue = "123 Example Street" }
            ]);
            var hydration = new DonorContactHydrationService(DispatchProxy.Create<IDonorContactReadRepository, NoRepository>(), Contacts, Versions, new DonorIdentityResolver());
            var repository = DispatchProxy.Create<IDonationReadRepository, NormalRepository>();
            ((NormalRepository)repository).SubAccounts = Facts.Subs;
            ((NormalRepository)repository).Donations = Facts.Rows;
            NormalService = new(repository, hydration, Facts, NullLogger<DonorService>.Instance, Summaries,
                new MissingGiftCache(), Versions, new DonorFrequencyService(), new DonorMissingGiftService(), new DonorIdentityResolver());
            service = new(Authorization, Context, Facts, metadata, Summaries, hydration, Versions,
                new DonorFrequencyService(), new DonorMissingGiftService(), new DonorIdentityResolver(), Logger);
        }
    public class NormalRepository : DispatchProxy
    {
        public List<SubAccount> SubAccounts { get; set; } = [];
        public List<DonationRecord> Donations { get; set; } = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IDonationReadRepository.GetSubAccountsByAccountIdAsync) => Task.FromResult(SubAccounts),
            nameof(IDonationReadRepository.GetDonationsByFundsAsync) => Task.FromResult(Donations),
            _ => throw new InvalidOperationException("Unexpected normal All Dates repository read: " + method.Name)
        };
    }
        public Task<DonorPageDataDto?> ReadAsync(string selection = "All", string? account = null, bool allDates = false)
            => service.TryGetAsync(account ?? (string.IsNullOrWhiteSpace(Account.InternName) ? Account.Fund : Account.InternName), selection,
                allDates ? null : Range, "user");
        public void PutSummary(bool allDates)
            => Summaries.Set(AllScope,
                allDates ? DateTime.MinValue.Date : Range.StartDate, allDates ? DateTime.MaxValue.Date : Range.EndDate,
                Versions.Donations, Versions.DonorContacts, Versions.Authorization,
                [new() { DonorId = 7, Name = "Cached giver", Email = "cached@example.test" }]);
    }

    private sealed class Facts(DateRange range) : IAccountFactDataService, ICachedAccountFactDataService
    {
        public bool Available { get; set; } = true;
        public int Probes { get; private set; }
        public List<SubAccount> Subs { get; } = [new() { Id = 1, AccountId = 42, SubFund = "Merged", Kind = "Merged" }, new() { Id = 2, AccountId = 42, SubFund = "Separate", Kind = "Separate" }];
        public List<DonationRecord> Rows { get; } = Enumerable.Range(1, 3).Select(id => new DonationRecord
        {
            Id = id, DonorId = 7, DonorDisplayName = "Private giver", Fund = id == 1 ? "Primary" : id == 2 ? "Merged" : "Separate",
            Date = range.StartDate.AddDays(id), Amount = id * 10
        }).ToList();
        public bool TryGetDonationData(UserAccountContextAccount account, string userId, DateTime startDate, DateTime endDate, out DonationCalculationData data)
        {
            Probes++;
            data = new() { Donations = Rows.Where(row => row.Date >= startDate && row.Date <= endDate).ToList(), SubAccounts = Subs };
            return Available;
        }
        public bool TryGetAccountingData(UserAccountContextAccount account, string userId, DateTime startDate, DateTime endDate, out List<AccountingRecord> data) => throw new InvalidOperationException("No accounting cache probe is allowed.");
        public Task<DonationCalculationData> GetDonationDataAsync(UserAccountContextAccount account, string userId, DateTime startDate, DateTime endDate, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No donation load is allowed.");
        public Task<List<AccountingRecord>> GetAccountingDataAsync(UserAccountContextAccount account, string userId, DateTime startDate, DateTime endDate, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No accounting load is allowed.");
    }
    private sealed class Context(UserAccountContextAccount account) : IUserAccountContextService, ICachedUserAccountContextService
    {
        public bool Available { get; set; } = true;
        public bool TryGetContext(string userId, UserAuthorizationResult authorization, out UserAccountContext context)
        {
            context = new() { UserId = 1, Accounts = [account] };
            return Available;
        }
        public UserAccountContextAccount? ResolveSelectedAccount(UserAccountContext context, string? preferredIdentity) => account;
        public Task<UserAccountContext?> GetContextAsync(string userId, bool isAdminOrViewerHint = false) => throw new InvalidOperationException("No context load is allowed.");
        public void Invalidate(string userId) { }
    }
    private sealed class Authorization : IUserAuthorizationService
    {
        public bool Allowed { get; set; } = true;
        public Action? OnAccountCheck { get; set; }
        public List<int> AccountIds { get; } = [];
        public Task<UserAuthorizationResult> ValidateUserAsync(string userIdentifier) => Task.FromResult(new UserAuthorizationResult(Allowed, true, false, false, 1, string.Empty));
        public Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, int accountId)
        {
            AccountIds.Add(accountId);
            OnAccountCheck?.Invoke();
            return ValidateUserAsync(userIdentifier);
        }
        public Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, string accountFund) => throw new InvalidOperationException("Access must use AccountId.");
    }
    public class NoRepository : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new InvalidOperationException("No repository read is allowed.");
    }
    private sealed class RecordingLogger : ILogger<CachedDonorPageService>
    {
        public List<string> Messages { get; } = [];
        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}