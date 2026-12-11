using System.Net;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Cya2.Application.DTOs;
using Cya2.Application.Interfaces;
using Cya2.Application.Services;
using Cya2.Core.Interfaces;
using Cya2.Infrastructure.Services;
using cya2.Components.Pages;
using cya2.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.Infrastructure;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Radzen;
using Xunit;
using DateRange = Cya2.Core.ValueObjects.DateRange;

namespace Cya2.Web.Tests;

public sealed class ReportingPrerenderingTests
{
    private static string ExpectedAmount(bool donations) => 123.45m.ToString(donations ? "C0" : "C2");
    private static string PageRoot(string html) => Regex.Match(html, "<div class=\"reporting-page\"[^>]*>").Value;

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task PendingHandoff_DoesNotRenderAnIntermediateLoadingState(bool donations, bool pendingPrefetch)
    {
        var backend = new Backend();
        await using var prerender = new Fixture(donations, backend);
        await prerender.RenderAsync();
        var store = await prerender.PersistAsync();
        await using var interactive = new Fixture(donations, backend, interactive: true);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (pendingPrefetch) interactive.Warmup.Pending = pending;
        else interactive.Authorization.Pending = pending;
        await interactive.RestoreAsync(store);
        await interactive.BeginRenderAsync();
        await (pendingPrefetch ? interactive.Warmup.Entered.Task : interactive.Authorization.Entered.Task).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(interactive.RenderedLoadingStates);
        Assert.Equal(0, backend.Loads);
        pending.SetResult();
        await interactive.WaitForRenderAsync();

        Assert.NotEmpty(interactive.RenderedLoadingStates);
        Assert.All(interactive.RenderedLoadingStates, loading => Assert.False(loading));
        Assert.Contains(ExpectedAmount(donations), await interactive.HtmlAsync());
        Assert.Equal(2, backend.Probes);
        Assert.Equal(0, backend.Loads);
        Assert.Equal([42], interactive.Authorization.Accounts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutHandoff_PendingNormalReadStillRendersALoadingShell(bool donations)
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new Backend { PendingLoad = pending };
        await using var fixture = new Fixture(donations, backend, interactive: true);
        await fixture.BeginRenderAsync();
        await backend.LoadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(true, fixture.RenderedLoadingStates);
        Assert.Contains("section-loading-boundary", await fixture.HtmlAsync());
        pending.SetResult();
        await fixture.WaitForRenderAsync();
        Assert.Contains(ExpectedAmount(donations), await fixture.HtmlAsync());
        Assert.Equal(1, backend.Loads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposedDuringHandoff_DoesNotRenderOrRegisterLatePersistence(bool donations)
    {
        var backend = new Backend();
        await using var prerender = new Fixture(donations, backend);
        await prerender.RenderAsync();
        var store = await prerender.PersistAsync();
        await using var interactive = new Fixture(donations, backend, interactive: true);
        interactive.Authorization.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await interactive.RestoreAsync(store);
        await interactive.BeginRenderAsync();
        await interactive.Authorization.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        interactive.DisposePage();
        interactive.Authorization.Pending.SetResult();
        await interactive.WaitForRenderAsync();

        Assert.Empty(interactive.RenderedLoadingStates);
        Assert.Empty((await interactive.PersistAsync()).State);
        Assert.Equal(0, backend.Loads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CachedPrerender_ShowsDataWithInactiveControlsAndNoNormalLoad(bool donations)
    {
        await using var fixture = new Fixture(donations);
        await fixture.RenderAsync();
        var html = await fixture.HtmlAsync();

        Assert.Contains(ExpectedAmount(donations), html);
        Assert.Contains("inert", PageRoot(html));
        Assert.Contains("disabled", html);
        Assert.DoesNotContain("section-loading-boundary", html);
        Assert.Equal(1, fixture.Backend.Probes);
        Assert.Equal(0, fixture.Backend.Loads);
        Assert.Equal(0, fixture.Warmup.Calls);
        var state = Assert.Single((await fixture.PersistAsync()).State);
        Assert.DoesNotContain("\"Data\":", Encoding.UTF8.GetString(state.Value));
        Assert.DoesNotContain("Example donor", Encoding.UTF8.GetString(state.Value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CacheMiss_PrerendersOnlyAShellThenLoadsInteractively(bool donations)
    {
        var backend = new Backend { CacheHit = false };
        await using var prerender = new Fixture(donations, backend);
        await prerender.RenderAsync();
        var html = await prerender.HtmlAsync();
        Assert.Contains("section-loading-boundary", html);
        Assert.DoesNotContain(ExpectedAmount(donations), html);
        Assert.DoesNotContain("$0.00", html);
        Assert.Equal(0, backend.Loads);
        var store = await prerender.PersistAsync();
        Assert.Empty(store.State);

        await using var interactive = new Fixture(donations, backend, interactive: true);
        await interactive.RestoreAsync(store);
        await interactive.RenderAsync();
        Assert.Contains(ExpectedAmount(donations), await interactive.HtmlAsync());
        Assert.Equal(1, backend.Probes);
        Assert.Equal(1, backend.Loads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handoff_ReauthorizesByAccountIdAndReprobesCachedData(bool donations)
    {
        var backend = new Backend();
        await using var prerender = new Fixture(donations, backend);
        await prerender.RenderAsync();
        var store = await prerender.PersistAsync();
        await using var interactive = new Fixture(donations, backend, interactive: true);
        await interactive.RestoreAsync(store);
        await interactive.RenderAsync();

        var html = await interactive.HtmlAsync();
        Assert.Contains(ExpectedAmount(donations), html);
        Assert.NotEmpty(PageRoot(html));
        Assert.DoesNotContain("inert", PageRoot(html));
        Assert.DoesNotContain("section-loading-boundary", html);
        Assert.Equal([42], interactive.Authorization.Accounts);
        Assert.Equal(1, interactive.Warmup.Calls);
        Assert.Equal(42, interactive.Warmup.AccountId);
        Assert.Contains(interactive.Logs.Messages, message => message.Contains("source=handoff", StringComparison.Ordinal));
        Assert.DoesNotContain(interactive.Logs.Messages, message => message.Contains("Example donor", StringComparison.Ordinal));
        Assert.Equal(2, backend.Probes);
        Assert.Equal(0, backend.Loads);
    }

    [Theory]
    [InlineData(true, "hit")]
    [InlineData(false, "hit")]
    [InlineData(true, "evicted")]
    [InlineData(false, "evicted")]
    [InlineData(true, "invalidated")]
    [InlineData(false, "invalidated")]
    public async Task Handoff_WaitsForCurrentCacheDataAndFallsBackIfUnavailable(bool donations, string result)
    {
        var backend = new Backend();
        await using var prerender = new Fixture(donations, backend);
        await prerender.RenderAsync();
        var store = await prerender.PersistAsync();
        backend.PendingProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var interactive = new Fixture(donations, backend, interactive: true);
        await interactive.RestoreAsync(store);
        await interactive.BeginRenderAsync();

        Assert.Equal(2, backend.Probes);
        Assert.Empty(interactive.RenderedLoadingStates);
        Assert.Equal(0, backend.Loads);
        if (result == "evicted") backend.CacheHit = false;
        if (result == "invalidated") interactive.Versions.Invalidate(CacheDataDomains.Donations);
        backend.PendingProbe.SetResult();
        await interactive.WaitForRenderAsync();

        Assert.Equal(result == "hit" ? 0 : 1, backend.Loads);
        Assert.Contains(ExpectedAmount(donations), await interactive.HtmlAsync());
        Assert.NotEmpty(interactive.RenderedLoadingStates);
        Assert.All(interactive.RenderedLoadingStates, loading => Assert.False(loading));
        Assert.Contains(interactive.Logs.Messages, message => message.Contains(
            result == "hit" ? "source=handoff" : "source=normal", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, "user")]
    [InlineData(false, "user")]
    [InlineData(true, "account")]
    [InlineData(false, "account")]
    [InlineData(true, "dates")]
    [InlineData(false, "dates")]
    [InlineData(true, "preset")]
    [InlineData(false, "preset")]
    [InlineData(true, "generation")]
    [InlineData(false, "generation")]
    [InlineData(true, "role")]
    [InlineData(false, "role")]
    public async Task Handoff_MismatchesUseTheNormalRead(bool donations, string mismatch)
    {
        var backend = new Backend();
        await using var prerender = new Fixture(donations, backend);
        await prerender.RenderAsync();
        var store = await prerender.PersistAsync();
        await using var interactive = new Fixture(donations, backend, interactive: true, userId: mismatch == "user" ? "2" : "1");
        switch (mismatch)
        {
            case "account": interactive.Session.SelectedAccountFund = "B"; break;
            case "dates": interactive.Session.SelectedStartDate = interactive.Session.SelectedStartDate!.Value.AddDays(-1); break;
            case "preset": interactive.Session.SelectedDatePreset = "Custom"; break;
            case "generation": interactive.Versions.Invalidate(CacheDataDomains.Donations); break;
            case "role": interactive.Authorization.AllAccounts = true; break;
        }
        await interactive.RestoreAsync(store);
        await interactive.RenderAsync();
        Assert.Equal(1, backend.Loads);
        Assert.Contains(ExpectedAmount(donations), await interactive.HtmlAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handoff_RevokedAccessDoesNotDisplaySavedFinancialRows(bool donations)
    {
        var backend = new Backend();
        await using var prerender = new Fixture(donations, backend);
        await prerender.RenderAsync();
        var store = await prerender.PersistAsync();
        backend.Denied = true;
        await using var interactive = new Fixture(donations, backend, interactive: true);
        interactive.Authorization.Denied = true;
        await interactive.RestoreAsync(store);
        await interactive.RenderAsync();
        Assert.DoesNotContain(ExpectedAmount(donations), await interactive.HtmlAsync());
        Assert.Equal([42], interactive.Authorization.Accounts);
        Assert.Equal(1, backend.Loads);
    }

    [Theory]
    [InlineData("/donations", true, "en-US", 1)]
    [InlineData("/expenses", false, "en-US", 1)]
    [InlineData("/donations", true, "es-US", 1)]
    [InlineData("/expenses", false, "es-US", 1)]
    [InlineData("/donations", true, "en-US", 200)]
    [InlineData("/expenses", false, "en-US", 200)]
    [InlineData("/donations", true, "en-US", 1000)]
    [InlineData("/expenses", false, "en-US", 1000)]
    public async Task HttpResponse_ContainsCachedDataAndBoundedProtectedState(string path, bool donations, string culture, int count)
    {
        var backend = new Backend { RowCount = count };
        using var logs = new RecordingLogs();
        using var root = new WebAuthorizationTestHost();
        using var host = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IDonationService>(backend);
            services.AddSingleton<IExpenseService>(backend);
            services.AddSingleton<IUserAuthorizationService>(new Authorization());
            services.AddLogging(logging => logging.AddProvider(logs)
                .AddFilter("cya2.Middleware.ReportingResponseTimingMiddleware", LogLevel.Information));
        }));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(WebAuthorizationTestHost.IdentityHeader, "regular");
        client.DefaultRequestHeaders.Add("Accept-Language", culture);
        using var response = await client.GetAsync(path);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(123.45m.ToString(donations ? "C0" : "C2", CultureInfo.GetCultureInfo(culture)), html);
        Assert.Contains("Blazor-Server-Component-State:", html);
        Assert.DoesNotContain(donations ? "Donations.InitialData" : "Expenses.InitialData", html);
        Assert.DoesNotContain("<blazor-ssr", html);
        PrerenderPayloadAssertions.FitsCircuitStart(host.Services, html, path);
        Assert.Equal(1, backend.Probes);
        Assert.Equal(0, backend.Loads);
        await logs.ResponseCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(logs.Messages, message => message.Contains("Reporting HTTP response completed", StringComparison.Ordinal)
            && message.Contains("status=200", StringComparison.Ordinal) && message.Contains("elapsedMs=", StringComparison.Ordinal));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider provider;
        private readonly TestRenderer renderer;
        private readonly bool donations;
        private HtmlRootComponent root;
        private ComponentBase? component;
        public Backend Backend { get; }
        public Authorization Authorization { get; } = new();
        public Warmup Warmup { get; } = new();
        public CacheInvalidationVersion Versions { get; } = new();
        public RecordingLogs Logs { get; } = new();
        public IReadOnlyList<bool> RenderedLoadingStates => renderer.LoadingStates;
        public ISessionUserStateService Session => provider.GetRequiredService<ISessionUserStateService>();
        private ComponentStatePersistenceManager Persistence => provider.GetRequiredService<ComponentStatePersistenceManager>();

        public Fixture(bool donations, Backend? backend = null, bool interactive = false, string userId = "1")
        {
            this.donations = donations;
            Backend = backend ?? new();
            var services = new ServiceCollection();
            services.AddLogging(logging => logging.AddProvider(Logs));
            services.AddLocalization();
            services.AddMemoryCache();
            services.AddRadzenComponents();
            services.AddSingleton<ComponentStatePersistenceManager>();
            services.AddSingleton(p => p.GetRequiredService<ComponentStatePersistenceManager>().State);
            services.AddSingleton<ICacheInvalidationVersion>(Versions);
            services.AddSingleton<IUserAuthorizationService>(Authorization);
            services.AddSingleton<IUserOverflowWarmupService>(Warmup);
            services.AddSingleton<IJSRuntime, UnusedJs>();
            services.AddSingleton<NavigationManager, TestNavigation>();
            services.AddSingleton<AuthenticationStateProvider>(new Authentication(userId));
            services.AddSingleton<IUserIdResolver, UserIdResolver>();
            services.AddSingleton<IUserSelectionService, MemoryUserSelectionService>();
            services.AddSingleton<IUserDateRangeSelectionService, MemoryUserDateRangeSelectionService>();
            services.AddSingleton<IUserScopedCacheInvalidator, EmptyInvalidator>();
            services.AddSingleton<ISessionUserStateService, SessionUserStateService>();
            services.AddSingleton<IDateRangeStateService, DateRangeStateService>();
            services.AddSingleton<UserSessionHydrationService>();
            services.AddSingleton<IDonationService>(Backend);
            services.AddSingleton<IExpenseService>(Backend);
            services.AddSingleton<IDonationPresentationService, DonationPresentationService>();
            services.AddSingleton<IAccountSelectionCoordinator, UnusedCoordinator>();
            provider = services.BuildServiceProvider();
            Session.CurrentUserId = userId;
            Session.SelectedAccountFund = "A";
            Session.SelectedStartDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            Session.SelectedEndDate = Session.SelectedStartDate.Value.AddMonths(1).AddDays(-1);
            Session.SelectedDatePreset = "ThisMonth";
            renderer = new(provider, provider.GetRequiredService<ILoggerFactory>()) { Interactive = interactive };
        }

        public Task BeginRenderAsync() => renderer.Dispatcher.InvokeAsync(() =>
        {
            component = donations ? new Donations() : new Expenses();
            foreach (var property in component.GetType().GetProperties(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                         .Where(property => property.IsDefined(typeof(InjectAttribute), true)))
                property.SetValue(component, provider.GetRequiredService(property.PropertyType));
            renderer.ObserveLoading = () => (bool)component.GetType().GetField("isLoading", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(component)!;
            root = renderer.BeginRenderingComponent(component, ParameterView.Empty);
        });
        public Task WaitForRenderAsync() => root.QuiescenceTask;
        public void DisposePage() => ((IDisposable)component!).Dispose();
        public async Task RenderAsync()
        {
            await BeginRenderAsync();
            await WaitForRenderAsync();
        }
        public Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(() => WebUtility.HtmlDecode(root.ToHtmlString()));
        public Task RestoreAsync(StateStore store) => Persistence.RestoreStateAsync(store);
        public async Task<StateStore> PersistAsync()
        {
            var store = new StateStore();
            await renderer.Dispatcher.InvokeAsync(() => Persistence.PersistStateAsync(store, renderer));
            return store;
        }
        public async ValueTask DisposeAsync()
        {
            await renderer.DisposeAsync();
            await provider.DisposeAsync();
        }
    }

    private sealed class TestRenderer(IServiceProvider services, ILoggerFactory loggerFactory) : StaticHtmlRenderer(services, loggerFactory)
    {
        public bool Interactive { get; set; }
        public Func<bool>? ObserveLoading { get; set; }
        public List<bool> LoadingStates { get; } = [];
        protected override RendererInfo RendererInfo => new("ReportingTest", Interactive);
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
        {
            if (ObserveLoading is not null) LoadingStates.Add(ObserveLoading());
            return base.UpdateDisplayAsync(renderBatch);
        }
    }

    private sealed class StateStore : IPersistentComponentStateStore
    {
        public Dictionary<string, byte[]> State { get; private set; } = new();
        public Task<IDictionary<string, byte[]>> GetPersistedStateAsync() => Task.FromResult<IDictionary<string, byte[]>>(new Dictionary<string, byte[]>(State));
        public Task PersistStateAsync(IReadOnlyDictionary<string, byte[]> state)
        {
            State = new(state);
            return Task.CompletedTask;
        }
        public bool SupportsRenderMode(IComponentRenderMode renderMode) => renderMode is InteractiveServerRenderMode;
    }

    private sealed class Backend : IDonationService, ICachedDonationService, IExpenseService, ICachedExpenseService
    {
        public int RowCount { get; set; } = 1;
        public bool CacheHit { get; set; } = true;
        public bool Denied { get; set; }
        public int Probes { get; private set; }
        public int Loads { get; private set; }
        public TaskCompletionSource? PendingProbe { get; set; }
        public TaskCompletionSource? PendingLoad { get; set; }
        public TaskCompletionSource LoadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static List<AccountOptionDto> Accounts => [new() { AccountId = 42, Fund = "A", DisplayName = "Example account" }];
        private DonationDataDto Donations => Denied ? new() : new()
        {
            UserAccounts = Accounts, SelectedAccount = "A", SelectedSubAccount = "All",
            Donations = Enumerable.Range(1, RowCount).Select(id => new DonationRowDto
            {
                Date = DateTime.Today, DonorId = id, Donor = "Example donor " + id, Amount = 123.45
            }).ToList()
        };
        private ExpenseDataDto Expenses => Denied ? new() : new()
        {
            UserAccounts = Accounts, SelectedAccount = "A", ExpenseTotal = 123.45m,
            ExpenseTransactions = Enumerable.Range(1, RowCount).Select(id => new ExpenseTransactionDto
            {
                Id = id, Date = DateTime.Today, Amount = 123.45m
            }).ToList()
        };
        public async Task<DonationDataDto?> TryGetCachedDonationDataAsync(string accountName, string? subAccountSelection, DateRange dateRange, string userId)
        { Probes++; if (PendingProbe is not null) await PendingProbe.Task; return CacheHit ? Donations : null; }
        public async Task<ExpenseDataDto?> TryGetCachedExpenseDataAsync(string accountName, DateRange dateRange, string userId)
        { Probes++; if (PendingProbe is not null) await PendingProbe.Task; return CacheHit ? Expenses : null; }
        public async Task<DonationDataDto> GetDonationDataAsync(string accountName, string? subAccountSelection, DateRange dateRange, string userId, bool isAdminOrViewer = false, bool forceRefresh = false)
        { Loads++; LoadEntered.TrySetResult(); if (PendingLoad is not null) await PendingLoad.Task; return Donations; }
        public async Task<ExpenseDataDto> GetExpenseDataAsync(string accountName, DateRange dateRange, string userId, bool isAdminOrViewer = false)
        { Loads++; LoadEntered.TrySetResult(); if (PendingLoad is not null) await PendingLoad.Task; return Expenses; }
        public Task<List<AccountOptionDto>> GetUserAccountsAsync(string userId, bool isAdminOrViewer = false) => throw new NotSupportedException();
        public Task<List<ExpenseTransactionDto>> GetExpenseTransactionsAsync(string accountName, DateRange dateRange, string userId, bool isAdminOrViewer = false) => throw new NotSupportedException();
        public Task<List<ExpenseTransactionDto>> GetTransferTransactionsAsync(string accountName, DateRange dateRange, string userId, bool isAdminOrViewer = false) => throw new NotSupportedException();
        public Task<ExpenseSummaryDto> GetExpenseSummaryAsync(string accountName, DateRange dateRange, string userId, bool isAdminOrViewer = false) => throw new NotSupportedException();
    }

    private sealed class Authorization : IUserAuthorizationService
    {
        public List<int> Accounts { get; } = [];
        public bool Denied { get; set; }
        public bool AllAccounts { get; set; }
        public TaskCompletionSource? Pending { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, int accountId)
        {
            Accounts.Add(accountId);
            Entered.TrySetResult();
            if (Pending is not null) await Pending.Task;
            return new UserAuthorizationResult(!Denied, true, AllAccounts, false, 1, string.Empty);
        }
        public Task<UserAuthorizationResult> ValidateUserAsync(string userIdentifier) => throw new NotSupportedException();
        public Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, string accountFund) => throw new NotSupportedException();
    }

    private sealed class Authentication(string userId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId), new Claim("AuthLevel", "User")], "Test"))));
    }
    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://localhost/", "https://localhost/donations");
        protected override void NavigateToCore(string uri, bool forceLoad) => throw new NotSupportedException();
    }
    private sealed class EmptyInvalidator : IUserScopedCacheInvalidator { public void RemoveUser(string userId) { } }
    private sealed class Warmup : IUserOverflowWarmupService
    {
        public int Calls { get; private set; }
        public int AccountId { get; private set; }
        public TaskCompletionSource? Pending { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task WarmAsync(UserAccountContextAccount account, string userId, DateRange range, CancellationToken cancellationToken = default)
        {
            Calls++;
            AccountId = account.AccountId;
            Entered.TrySetResult();
            if (Pending is not null) await Pending.Task;
        }
    }

    private sealed class RecordingLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public TaskCompletionSource ResponseCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ILogger CreateLogger(string categoryName) => new Recorder(this);
        public void Dispose() { }
        private sealed class Recorder(RecordingLogs owner) : ILogger
        {
            public bool IsEnabled(LogLevel logLevel) => true;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var message = formatter(state, exception);
                owner.Messages.Enqueue(message);
                if (message.StartsWith("Reporting HTTP response completed", StringComparison.Ordinal)) owner.ResponseCompleted.TrySetResult();
            }
        }
    }
    private sealed class UnusedJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new NotSupportedException();
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new NotSupportedException();
    }
    private sealed class UnusedCoordinator : IAccountSelectionCoordinator
    {
        public Task SelectAsync(UserAccountContextAccount account, string userId, bool isAdminOrViewer, bool persistSelection, DateRange? donorSummaryRange = null) => throw new NotSupportedException();
    }
}