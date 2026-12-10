using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using Cya2.Application.DTOs;
using Cya2.Application.Interfaces;
using Cya2.Application.Services;
using Cya2.Core.Entities;
using Cya2.Infrastructure.Services;
using Cya2.Shared.Utilities;
using cya2.Components.Pages;
using cya2.Components.Shared.LanguageResources;
using cya2.Services;
using cya2.Services.Diagnostics;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.Infrastructure;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Radzen;
using Xunit;
using DateRange = Cya2.Core.ValueObjects.DateRange;

namespace Cya2.Web.Tests;

public sealed class ReportingLoadErrorTests
{
    [Theory]
    [InlineData("en-US", "Retry")]
    [InlineData("es-US", "Reintentar")]
    public async Task Home_InitialFailureDoesNotClaimNoAccount_AndRetryShowsValidZeroTotals(string culture, string retryText)
    {
        await using var fixture = new Fixture();
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        fixture.Dashboard.FailDashboard = true;
        await fixture.RenderAsync<Home>();
        var html = await fixture.HtmlAsync();
        Assert.Contains(fixture.Text("DashboardLoadFailed"), html);
        Assert.Contains("role=\"alert\"", html);
        Assert.Contains(retryText, html);
        Assert.DoesNotContain(fixture.Text("NoAccountFound"), html);
        Assert.DoesNotContain("private diagnostic", html);
        Assert.DoesNotContain("$0.00", html);

        fixture.Dashboard.FailDashboard = false;
        await fixture.InvokeAsync("RetryHomeAsync");
        html = await fixture.HtmlAsync();
        Assert.DoesNotContain(fixture.Text("DashboardLoadFailed"), html);
        Assert.Contains("$0.00", CustomSummary(html));
        Assert.Equal(new[] { "A", "A" }, fixture.Dashboard.AccountRequests);
    }

    [Fact]
    public async Task Home_SummaryFailureHidesPreviousAmountsAndDoesNotFabricateZeros()
    {
        await using var fixture = new Fixture();
        fixture.Dashboard.Summary = (_, _, _) => Task.FromResult(new FinancialSummaryDto { TotalDonations = 1234.56m });
        await fixture.RenderAsync<Home>();
        Assert.Contains("$1,234.56", CustomSummary(await fixture.HtmlAsync()));

        fixture.Dashboard.Summary = (_, _, _) => Task.FromException<FinancialSummaryDto>(Failure());
        fixture.Set("customPendingStartDate", new DateTime(2024, 2, 1));
        fixture.Set("customPendingEndDate", new DateTime(2024, 2, 10));
        await fixture.InvokeAsync("ApplyCustomDateRangeAsync");
        var section = CustomSummary(await fixture.HtmlAsync());
        Assert.Contains(fixture.Text("SummaryLoadFailed"), section);
        Assert.DoesNotContain("$1,234.56", section);
        Assert.DoesNotContain("$0.00", section);
        Assert.DoesNotContain("private diagnostic", section);

        fixture.Dashboard.Summary = (_, _, _) => Task.FromResult(new FinancialSummaryDto());
        await fixture.InvokeAsync("LoadCustomSummaryAsync");
        Assert.Contains("$0.00", CustomSummary(await fixture.HtmlAsync()));
        Assert.Equal(("A", new DateTime(2024, 2, 1), new DateTime(2024, 2, 10)), fixture.Dashboard.SummaryRequests.Last());
    }

    [Fact]
    public async Task Home_AccountChangeFailureHidesOldAccountAndRetriesTheRequestedAccount()
    {
        await using var fixture = new Fixture();
        fixture.Dashboard.Summary = (_, _, _) => Task.FromResult(new FinancialSummaryDto { TotalDonations = 1234.56m });
        await fixture.RenderAsync<Home>();
        fixture.Dashboard.FailDashboard = true;
        await fixture.InvokeAsync("OnAccountSelectionAsync", "B");
        var html = await fixture.HtmlAsync();
        Assert.Contains(fixture.Text("DashboardLoadFailed"), html);
        Assert.DoesNotContain("$1,234.56", html);
        Assert.DoesNotContain("class=\"home-fixed-summary-grid\"", html);

        fixture.Dashboard.FailDashboard = false;
        await fixture.InvokeAsync("RetryHomeAsync");
        Assert.Equal(new[] { "A", "B", "B" }, fixture.Dashboard.AccountRequests);
        Assert.DoesNotContain(fixture.Text("DashboardLoadFailed"), await fixture.HtmlAsync());
        Assert.Equal("B", fixture.Session.SelectedAccountFund);
    }

    [Fact]
    public async Task Home_OlderSummaryFailureCannotHideNewerSuccessfulRange()
    {
        await using var fixture = new Fixture();
        await fixture.RenderAsync<Home>();
        var pending = new TaskCompletionSource<FinancialSummaryDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Dashboard.Summary = (_, start, _) => start.Year == 2024
            ? pending.Task
            : Task.FromResult(new FinancialSummaryDto { TotalDonations = 987.65m });
        fixture.Set("customPendingStartDate", new DateTime(2024, 1, 1));
        fixture.Set("customPendingEndDate", new DateTime(2024, 1, 31));
        var oldLoad = fixture.InvokeAsync("ApplyCustomDateRangeAsync");
        Assert.DoesNotContain("$0.00", CustomSummary(await fixture.HtmlAsync()));
        fixture.Set("customPendingStartDate", new DateTime(2025, 1, 1));
        fixture.Set("customPendingEndDate", new DateTime(2025, 1, 31));
        await fixture.InvokeAsync("ApplyCustomDateRangeAsync");
        pending.SetException(Failure());
        await oldLoad;
        var html = await fixture.HtmlAsync();
        Assert.Contains("$987.65", CustomSummary(html));
        Assert.DoesNotContain(fixture.Text("SummaryLoadFailed"), html);
    }

    [Fact]
    public async Task Home_VisualizationAndMissingGiftFailuresHaveIndependentRetries()
    {
        await using var fixture = new Fixture();
        await fixture.RenderAsync<Home>();
        fixture.Donors.FailMissingGifts = true;
        await fixture.InvokeAsync("ComputeMissingGiftAlertsAsync");
        Assert.Contains(fixture.Text("MissingGiftsLoadFailed"), await fixture.HtmlAsync());
        fixture.Donors.FailMissingGifts = false;
        await fixture.InvokeAsync("ComputeMissingGiftAlertsAsync");
        Assert.DoesNotContain(fixture.Text("MissingGiftsLoadFailed"), await fixture.HtmlAsync());

        fixture.Dashboard.FailVisualization = true;
        await fixture.InvokeAsync("OnVisualizationButtonClicked");
        var html = await fixture.HtmlAsync();
        Assert.Contains(fixture.Text("VisualizationLoadFailed"), html);
        Assert.DoesNotContain(fixture.Text("NoVisualizationData"), html);
        fixture.Dashboard.FailVisualization = false;
        await fixture.InvokeAsync("LoadVisualizationDataAsync");
        html = await fixture.HtmlAsync();
        Assert.DoesNotContain(fixture.Text("VisualizationLoadFailed"), html);
        Assert.Contains(fixture.Text("NoVisualizationData"), html);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Home_NoAccountOrDeniedAccessDoesNotBecomeALoadError(bool denied)
    {
        await using var fixture = new Fixture();
        fixture.Authorization.Deny = denied;
        fixture.Dashboard.NoAccounts = !denied;
        await fixture.RenderAsync<Home>();
        var html = await fixture.HtmlAsync();
        Assert.Contains(fixture.Text(denied ? "NotAuthorized" : "NoAccountFound"), html);
        Assert.DoesNotContain(fixture.Text("DashboardLoadFailed"), html);
        Assert.DoesNotContain("$0.00", html);
    }

    [Fact]
    public async Task Donors_InitializationFailureHasSafeErrorAndCanRetry()
    {
        await using var fixture = new Fixture();
        fixture.Context.Fail = true;
        await fixture.RenderAsync<Donors>();
        var html = await fixture.HtmlAsync();
        Assert.Contains(fixture.Text("DonorsLoadFailed"), html);
        Assert.Contains("role=\"alert\"", html);
        Assert.DoesNotContain(fixture.Text("NoAccountMessage"), html);
        Assert.DoesNotContain("private diagnostic", html);
        fixture.Context.Fail = false;
        await fixture.InvokeAsync("RetryDonorsAsync");
        html = await fixture.HtmlAsync();
        Assert.Contains("Example giver", html);
        Assert.DoesNotContain(fixture.Text("DonorsLoadFailed"), html);
        Assert.Equal(2, fixture.Context.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Donors_FailedReloadClearsRowsAndSearchAndRetriesWithoutDuplicateSkipping(bool accountChange)
    {
        await using var fixture = new Fixture();
        await fixture.RenderAsync<Donors>();
        Assert.Contains("Example giver", await fixture.HtmlAsync());
        fixture.Set("selectedDonor", "Example giver");
        fixture.Set("donorEmail", "old@example.invalid");
        fixture.Donors.Summaries = _ => Task.FromException<List<DonorSummaryDto>>(Failure());
        await fixture.InvokeAsync(accountChange ? "accountSelection" : "selectDateRange", accountChange ? ["B"] : []);
        var html = await fixture.HtmlAsync();
        Assert.Contains(fixture.Text("DonorsLoadFailed"), html);
        Assert.DoesNotContain("Example giver", html);
        Assert.DoesNotContain("old@example.invalid", html);
        Assert.DoesNotContain("donors-grid-scroll", html);
        Assert.DoesNotContain(fixture.Text("DownloadExcel"), html);
        Assert.DoesNotContain(fixture.Text("NoDonorsInRange"), html);

        fixture.Donors.Summaries = _ => Task.FromResult(new List<DonorSummaryDto>());
        await fixture.InvokeAsync("RetryDonorsAsync");
        html = await fixture.HtmlAsync();
        Assert.Contains(fixture.Text("NoDonorsInRange"), html);
        Assert.DoesNotContain(fixture.Text("DonorsLoadFailed"), html);
        Assert.Equal(new[] { 1, accountChange ? 2 : 1, accountChange ? 2 : 1 }, fixture.Donors.AccountRequests);
    }

    [Fact]
    public async Task Donors_CoordinatorFailureRetriesTheAccountThatWasRequested()
    {
        await using var fixture = new Fixture();
        await fixture.RenderAsync<Donors>();
        fixture.Coordinator.Fail = true;
        await fixture.InvokeAsync("accountSelection", "B");
        Assert.Contains(fixture.Text("DonorsLoadFailed"), await fixture.HtmlAsync());
        fixture.Coordinator.Fail = false;
        await fixture.InvokeAsync("RetryDonorsAsync");
        Assert.Equal(2, fixture.Donors.AccountRequests.Last());
        Assert.DoesNotContain(fixture.Text("DonorsLoadFailed"), await fixture.HtmlAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Donors_OlderCompletionCannotReplaceNewerAccountResults(bool oldFails)
    {
        await using var fixture = new Fixture();
        await fixture.RenderAsync<Donors>();
        var pending = new TaskCompletionSource<List<DonorSummaryDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Donors.Summaries = account => account.AccountId == 2
            ? pending.Task
            : Task.FromResult(new List<DonorSummaryDto> { new() { DonorId = 3, Name = "Current giver" } });
        var oldLoad = fixture.InvokeAsync("accountSelection", "B");
        Assert.DoesNotContain("Example giver", await fixture.HtmlAsync());
        await fixture.InvokeAsync("accountSelection", "A");
        if (oldFails) pending.SetException(Failure());
        else pending.SetResult([new() { DonorId = 2, Name = "Stale giver" }]);
        await oldLoad;
        var html = await fixture.HtmlAsync();
        Assert.Contains("Current giver", html);
        Assert.DoesNotContain("Stale giver", html);
        Assert.DoesNotContain(fixture.Text("DonorsLoadFailed"), html);
    }

    private static InvalidOperationException Failure() => new("private diagnostic");
    private static string CustomSummary(string html) => html[html.IndexOf("class=\"home-custom-summary-results\"", StringComparison.Ordinal)..html.IndexOf("class=\"home-fixed-summary-grid\"", StringComparison.Ordinal)];

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider provider;
        private readonly TestRenderer renderer;
        private ComponentBase? component;
        private readonly CultureInfo previousCulture = CultureInfo.CurrentCulture;
        private readonly CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
        private HtmlRootComponent root;
        public Dashboard Dashboard { get; } = new();
        public Context Context { get; } = new();
        public Coordinator Coordinator { get; } = new();
        public Authorization Authorization { get; } = new();
        public DonorBackend Donors { get; }
        public ISessionUserStateService Session => provider.GetRequiredService<ISessionUserStateService>();

        public Fixture()
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            var donorService = DispatchProxy.Create<IDonorService, DonorBackend>();
            Donors = (DonorBackend)donorService;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<ComponentStatePersistenceManager>();
            services.AddSingleton(p => p.GetRequiredService<ComponentStatePersistenceManager>().State);
            services.AddSingleton<ICacheInvalidationVersion, CacheInvalidationVersion>();
            services.AddLocalization();
            services.AddMemoryCache();
            services.AddRadzenComponents();
            services.AddSingleton<IJSRuntime, UnusedJs>();
            services.AddSingleton<NavigationManager, TestNavigation>();
            services.AddSingleton<AuthenticationStateProvider, TestAuthentication>();
            services.AddSingleton<IUserIdResolver, UserIdResolver>();
            services.AddSingleton<IUserSelectionService, MemoryUserSelectionService>();
            services.AddSingleton<IUserDateRangeSelectionService, MemoryUserDateRangeSelectionService>();
            services.AddSingleton<IUserScopedCacheInvalidator, EmptyInvalidator>();
            services.AddSingleton<ISessionUserStateService, SessionUserStateService>();
            services.AddSingleton<IDateRangeStateService, DateRangeStateService>();
            services.AddSingleton<UserSessionHydrationService>();
            services.AddSingleton<PageLoadCorrelationContext>();
            services.AddSingleton<IHomeAuthorizationService>(Authorization);
            services.AddSingleton<IUserAuthorizationService>(Authorization);
            services.AddSingleton<ICachedDonorPageService, UnusedCachedDonors>();
            services.AddSingleton<IUserOverflowWarmupService, UnusedOverflow>();
            services.AddSingleton<IFinancialDashboardService>(Dashboard);
            services.AddSingleton<IUserAccountContextService>(Context);
            services.AddSingleton<IAccountSelectionCoordinator>(Coordinator);
            services.AddSingleton<IAccountSnapshotWarmupService, EmptyWarmup>();
            services.AddSingleton(donorService);
            provider = services.BuildServiceProvider();
            Session.CurrentUserId = "1";
            Session.SelectedAccountFund = "A";
            renderer = new TestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        }

        private ComponentBase Component => component ?? throw new InvalidOperationException("Render a page first.");
        public async Task RenderAsync<T>() where T : ComponentBase, new()
        {
            renderer.Interactive = typeof(T) == typeof(Donors);
            component = new T();
            foreach (var property in typeof(T).GetProperties(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                         .Where(property => property.IsDefined(typeof(InjectAttribute), true)))
                property.SetValue(component, provider.GetRequiredService(property.PropertyType));
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                root = renderer.BeginRenderingComponent(component, ParameterView.FromDictionary(typeof(T) == typeof(Home)
                    ? new Dictionary<string, object?> { [nameof(Home.EmbedMode)] = true, [nameof(Home.ShowWelcomeHeader)] = false } : new()));
                await root.QuiescenceTask;
            });
        }
        public Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(() => WebUtility.HtmlDecode(root.ToHtmlString()));
        public string Text(string key) => provider.GetRequiredService<IStringLocalizer<Resource>>()[key].Value;
        public void Set(string name, object value) => Component.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Component, value);
        public Task InvokeAsync(string method, params object[] arguments) => renderer.Dispatcher.InvokeAsync(() => ((IHandleEvent)Component).HandleEventAsync(
            new EventCallbackWorkItem((Func<Task>)(() => (Task)Component.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Component, arguments)!)), null));
        public async ValueTask DisposeAsync()
        {
            await renderer.DisposeAsync();
            await provider.DisposeAsync();
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private sealed class Dashboard : IFinancialDashboardService
    {
        public bool FailDashboard { get; set; }
        public bool FailVisualization { get; set; }
        public bool NoAccounts { get; set; }
        public List<string> AccountRequests { get; } = [];
        public List<(string, DateTime, DateTime)> SummaryRequests { get; } = [];
        public Func<string, DateTime, DateTime, Task<FinancialSummaryDto>> Summary { get; set; } = (_, _, _) => Task.FromResult(new FinancialSummaryDto());
        public Task<FinancialDashboardDto> GetDashboardDataAsync(string accountFund, string userId)
        {
            AccountRequests.Add(accountFund);
            return FailDashboard ? Task.FromException<FinancialDashboardDto>(Failure()) : Task.FromResult(new FinancialDashboardDto
            {
                SelectedAccount = accountFund,
                HasAccountData = !NoAccounts,
                UserAccounts = NoAccounts ? [] : [new() { AccountId = 1, Fund = "A", DisplayName = "Account A" }, new() { AccountId = 2, Fund = "B", DisplayName = "Account B" }]
            });
        }
        public Task<FinancialDashboardDto> GetDashboardSummaryDataAsync(string accountFund, string userId) => GetDashboardDataAsync(accountFund, userId);
        public Task<FinancialSummaryDto> GetCustomSummaryAsync(string accountFund, DateTime startDate, DateTime endDate, string userId)
        {
            SummaryRequests.Add((accountFund, startDate, endDate));
            return Summary(accountFund, startDate, endDate);
        }
        public Task<List<MonthlyAccountVisualizationDto>> GetMonthlyVisualizationAsync(string accountFund, DateTime startDate, DateTime endDate, string userId) => FailVisualization
            ? Task.FromException<List<MonthlyAccountVisualizationDto>>(Failure()) : Task.FromResult(new List<MonthlyAccountVisualizationDto>());
        public Task<List<UserAccountDto>> GetUserAccountsAsync(string userId) => throw new NotImplementedException();
        public Task<bool> ValidateAccountAccessAsync(string accountFund, string userId) => throw new NotImplementedException();
    }

    public class DonorBackend : DispatchProxy
    {
        public bool FailMissingGifts { get; set; }
        public List<int> AccountRequests { get; } = [];
        public Func<AccountOptionDto, Task<List<DonorSummaryDto>>> Summaries { get; set; } = _ => Task.FromResult(new List<DonorSummaryDto> { new() { DonorId = 1, Name = "Example giver" } });
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case nameof(IDonorService.GetSubAccountsForAccountAsync): return Task.FromResult(new List<SubAccount>());
                case nameof(IDonorService.GetMissingGiftDonorsAsync): return FailMissingGifts ? Task.FromException<List<DonorSummaryDto>>(Failure()) : Task.FromResult(new List<DonorSummaryDto>());
                case nameof(IDonorService.GetDonorSummariesForSelectionAsync):
                    var account = (AccountOptionDto)args![0]!;
                    AccountRequests.Add(account.AccountId);
                    return Summaries(account);
                default: throw new NotImplementedException(method?.Name);
            }
        }
    }

    private sealed class Context : IUserAccountContextService
    {
        public bool Fail { get; set; }
        public int Calls { get; private set; }
        public Task<UserAccountContext?> GetContextAsync(string userId, bool isAdminOrViewerHint = false)
        {
            Calls++;
            return Fail ? Task.FromException<UserAccountContext?>(Failure()) : Task.FromResult<UserAccountContext?>(new()
            {
                UserId = 1,
                Accounts = [new() { AccountId = 1, Fund = "A", DisplayName = "Account A" }, new() { AccountId = 2, Fund = "B", DisplayName = "Account B" }]
            });
        }
        public UserAccountContextAccount? ResolveSelectedAccount(UserAccountContext context, string? preferredIdentity) => throw new NotImplementedException();
        public void Invalidate(string userId) { }
    }
    private sealed class Coordinator : IAccountSelectionCoordinator
    {
        public bool Fail { get; set; }
        public Task SelectAsync(UserAccountContextAccount account, string userId, bool isAdminOrViewer, bool persistSelection, DateRange? donorSummaryRange = null) => Fail ? Task.FromException(Failure()) : Task.CompletedTask;
    }
    private sealed class Authorization : IHomeAuthorizationService, IUserAuthorizationService
    {
        public bool Deny { get; set; }
        public Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, int accountId)
            => Task.FromResult(new UserAuthorizationResult(!Deny, true, false, false, 1, string.Empty));
        public Task<UserAuthorizationResult> ValidateUserAsync(string userIdentifier) => throw new NotSupportedException();
        public Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, string accountFund) => throw new NotSupportedException();
        public Task<HomeAuthorizationResult> AuthorizeAsync(string userIdentifier, string? preferredFund, CancellationToken cancellationToken = default) => Task.FromResult(new HomeAuthorizationResult(
            !Deny, false, 1, new UserAccountContext(), Deny ? null : new UserAccountContextAccount { AccountId = preferredFund == "B" ? 2 : 1, Fund = preferredFund ?? "A" }, "", IsRequestedAccountAccessDenied: Deny));
    }
    private sealed class TestRenderer(IServiceProvider services, ILoggerFactory loggerFactory) : StaticHtmlRenderer(services, loggerFactory)
    {
        public bool Interactive { get; set; }
        protected override RendererInfo RendererInfo => new("LoadErrorTest", Interactive);
    }
    private sealed class UnusedCachedDonors : ICachedDonorPageService
    {
        public Task<DonorPageDataDto?> TryGetAsync(string requestedAccount, string selectedSubAccount, DateRange? range, string userId)
            => throw new InvalidOperationException("Interactive error tests must use the normal donor read.");
    }
    private sealed class UnusedOverflow : IUserOverflowWarmupService
    {
        public Task WarmAsync(UserAccountContextAccount account, string userId, DateRange range, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Donors must not start paired accounting prefetch.");
    }
    private sealed class EmptyWarmup : IAccountSnapshotWarmupService
    {
        public void WarmDefaultAccount(Account account) { }
        public Task WarmInitialAccountsAsync(IEnumerable<UserAccountContextAccount> accounts, int? defaultAccountId, string userId = "", bool isAdminOrViewer = false, DateRange? donorSummaryRange = null, bool isAdminUser = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void RecordSelection(Account account) { }
        public void RecordSelection(UserAccountContextAccount account) { }
        public void RecordSelection(UserAccountContextAccount account, string userId, bool isAdminOrViewer = false) { }
        public Task WarmSelectedAccountAsync(UserAccountContextAccount account, string userId, bool isAdminOrViewer = false, DateRange? donorSummaryRange = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Invalidate() { }
    }
    private sealed class TestAuthentication : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", "1")], "test"))));
    }
    private sealed class EmptyInvalidator : IUserScopedCacheInvalidator { public void RemoveUser(string userId) { } }
    private sealed class TestNavigation : NavigationManager { public TestNavigation() => Initialize("https://localhost/", "https://localhost/"); }
    private sealed class UnusedJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new NotImplementedException();
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new NotImplementedException();
    }
}