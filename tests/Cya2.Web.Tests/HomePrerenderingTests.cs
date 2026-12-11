using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Cya2.Application.DTOs;
using Cya2.Application.Interfaces;
using Cya2.Application.Services;
using Cya2.Core.Entities;
using Cya2.Infrastructure.Services;
using cya2.Components.Pages;
using cya2.Services;
using cya2.Services.Diagnostics;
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

namespace Cya2.Web.Tests;

public sealed class HomePrerenderingTests
{
    [Theory]
    [InlineData("/", 2)]
    [InlineData("/account-summaries", 2)]
    [InlineData("/", 110)]
    [InlineData("/account-summaries", 110)]
    [InlineData("/", 500)]
    [InlineData("/account-summaries", 500)]
    public async Task HttpResponse_ContainsRenderedSummariesAndBoundedHandoffState(string path, int accountCount)
    {
        var backend = new Dashboard { AccountCount = accountCount };
        var authorization = new Authorization();
        var warmup = new Warmup();
        using var root = new WebAuthorizationTestHost();
        using var host = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IHomeAuthorizationService>(authorization);
            services.AddSingleton<IFinancialDashboardService>(backend);
            services.AddSingleton<IAccountSnapshotWarmupService>(warmup);
        }));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add(WebAuthorizationTestHost.IdentityHeader, "regular");
        using var response = await client.GetAsync(path);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("class=\"home-fixed-summary-grid\"", html);
        Assert.Contains("123.00", html);
        Assert.Contains("456.00", html);
        Assert.Contains("Blazor-Server-Component-State:", html);
        Assert.DoesNotContain("Home.InitialSummary", html);
        Assert.DoesNotContain("<blazor-ssr", html);
        PrerenderPayloadAssertions.FitsCircuitStart(host.Services, html, path);
        var fontPreload = html.IndexOf("rel=\"preload\" href=\"/_content/Radzen.Blazor/fonts/MaterialSymbolsOutlined.woff2\"", StringComparison.Ordinal);
        var textFontPreload = html.IndexOf("rel=\"preload\" href=\"/_content/Radzen.Blazor/fonts/SourceSans3VF-Upright.ttf.woff2\"", StringComparison.Ordinal);
        var theme = html.IndexOf("rel=\"stylesheet\" href=\"/_content/Radzen.Blazor/css/default-base.css\"", StringComparison.Ordinal);
        var fontLoader = html.IndexOf("<script src=\"/js/icon-font.js\"", StringComparison.Ordinal);
        var controls = html.IndexOf("class=\"home-custom-date-controls\"", StringComparison.Ordinal);
        Assert.True(fontPreload >= 0 && fontPreload < theme);
        Assert.True(textFontPreload >= 0 && textFontPreload < theme);
        Assert.True(fontLoader > theme && fontLoader < controls);
        var css = await client.GetStringAsync("/css/radzen-overrides.css");
        var textFontFace = Regex.Match(css, @"@font-face\s*\{[^}]*font-family:\s*""Cya Source Sans Pro"";[^}]*\}", RegexOptions.Singleline).Value;
        Assert.Contains("SourceSans3VF-Upright.ttf.woff2", textFontFace);
        Assert.Contains("font-weight: 200 900;", textFontFace);
        Assert.Contains("font-display: optional;", textFontFace);
        Assert.Contains("--rz-text-font-family: \"Cya Source Sans Pro\",", css);
        Assert.Equal(1, backend.DashboardCalls);
        Assert.Equal(1, backend.SummaryCalls);
        Assert.Equal(0, warmup.Calls);
    }

    [Theory]
    [InlineData("https://localhost/")]
    [InlineData("https://localhost/account-summaries")]
    public async Task Prerender_RendersSummariesWithoutStartingSecondaryWork(string uri)
    {
        await using var fixture = new Fixture(uri: uri);
        await fixture.RenderAsync();

        var html = await fixture.HtmlAsync();
        Assert.Contains("class=\"home-fixed-summary-grid\"", html);
        Assert.Contains(123m.ToString("C", CultureInfo.CurrentCulture), html);
        Assert.Contains(456m.ToString("C", CultureInfo.CurrentCulture), html);
        Assert.DoesNotContain("section-loading-boundary", html);
        Assert.Equal(1, fixture.Backend.DashboardCalls);
        Assert.Equal(1, fixture.Backend.SummaryCalls);
        Assert.Equal(0, fixture.Warmup.Calls);
        Assert.Equal(0, fixture.Donors.Calls);
        var state = Assert.Single((await fixture.PersistAsync()).State);
        Assert.Equal("true", Encoding.UTF8.GetString(state.Value));
    }

    [Fact]
    public async Task Handoff_ReauthorizesAndRereadsServerSideSummaries()
    {
        var backend = new Dashboard();
        await using var prerender = new Fixture(backend);
        await prerender.RenderAsync();
        var state = await prerender.PersistAsync();
        await using var interactive = new Fixture(backend);
        interactive.SetInteractive();
        await interactive.RestoreAsync(state);
        await interactive.RenderAsync();

        var html = await interactive.HtmlAsync();
        Assert.Contains("class=\"home-fixed-summary-grid\"", html);
        Assert.DoesNotContain("section-loading-boundary", html);
        Assert.Contains(123m.ToString("C", CultureInfo.CurrentCulture), html);
        Assert.Contains(456m.ToString("C", CultureInfo.CurrentCulture), html);
        Assert.Equal(1, interactive.Authorization.Calls);
        Assert.Equal(2, backend.DashboardCalls);
        Assert.Equal(2, backend.SummaryCalls);
        Assert.Equal("A", interactive.Session.SelectedAccountFund);
        Assert.Equal(new DateTime(2024, 2, 1), interactive.Session.SelectedStartDate);
        Assert.Equal(new DateTime(2024, 2, 10), interactive.Session.SelectedEndDate);
    }

    [Theory]
    [InlineData("user")]
    [InlineData("account")]
    [InlineData("range")]
    [InlineData("generation")]
    [InlineData("account-id")]
    public async Task Handoff_UsesTheCurrentAuthorizedScope(string change)
    {
        var backend = new Dashboard();
        await using var prerender = new Fixture(backend);
        await prerender.RenderAsync();
        var state = await prerender.PersistAsync();
        await using var interactive = new Fixture(backend, userId: change == "user" ? "2" : "1");
        interactive.SetInteractive();
        switch (change)
        {
            case "account": interactive.Session.SelectedAccountFund = "B"; break;
            case "range": interactive.Session.SelectedEndDate = new DateTime(2024, 2, 11); break;
            case "generation": interactive.Version.Invalidate(); break;
            case "account-id": interactive.Authorization.AccountId = 99; break;
        }
        await interactive.RestoreAsync(state);
        await interactive.RenderAsync();

        Assert.Equal(2, backend.DashboardCalls);
        Assert.Equal(2, backend.SummaryCalls);
        Assert.Equal(change == "account" ? "B" : "A", backend.LastAccount);
        Assert.Equal(change == "range" ? new DateTime(2024, 2, 11) : new DateTime(2024, 2, 10), backend.LastEndDate);
    }

    [Fact]
    public async Task Handoff_RevokedAccessDoesNotDisplaySavedFinancialData()
    {
        var backend = new Dashboard();
        await using var prerender = new Fixture(backend);
        await prerender.RenderAsync();
        var state = await prerender.PersistAsync();
        await using var interactive = new Fixture(backend);
        interactive.SetInteractive();
        interactive.Authorization.Deny = true;
        await interactive.RestoreAsync(state);
        await interactive.RenderAsync();

        Assert.DoesNotContain("class=\"home-fixed-summary-grid\"", await interactive.HtmlAsync());
        Assert.Equal(1, interactive.Authorization.Calls);
        Assert.Equal(1, backend.DashboardCalls);
        Assert.Empty((await interactive.PersistAsync()).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handoff_DoesNotRenderWhileReauthorizingOrReadingSummaries(bool pendingSummary)
    {
        await using var prerender = new Fixture();
        await prerender.RenderAsync();
        var state = await prerender.PersistAsync();
        await using var interactive = new Fixture();
        interactive.SetInteractive();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (pendingSummary) interactive.Backend.Pending = pending;
        else interactive.Authorization.Pending = pending;
        await interactive.RestoreAsync(state);
        await interactive.BeginRenderAsync();

        Assert.Empty(interactive.LoadingStates);
        Assert.Equal(pendingSummary ? 1 : 0, interactive.Backend.DashboardCalls);
        Assert.Equal(0, interactive.Backend.SummaryCalls);
        pending.SetResult();
        await interactive.WaitForRenderAsync();
        Assert.NotEmpty(interactive.LoadingStates);
        Assert.All(interactive.LoadingStates, loading => Assert.False(loading));
        Assert.Contains("class=\"home-fixed-summary-grid\"", await interactive.HtmlAsync());
        Assert.Equal(1, interactive.Backend.DashboardCalls);
        Assert.Equal(1, interactive.Backend.SummaryCalls);
    }

    [Fact]
    public async Task ColdInitialization_ShowsLoadingUntilDataArrives()
    {
        await using var fixture = new Fixture();
        fixture.Backend.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await fixture.BeginRenderAsync();
        Assert.Contains("section-loading-boundary", await fixture.HtmlAsync());
        Assert.DoesNotContain("class=\"home-fixed-summary-grid\"", await fixture.HtmlAsync());

        fixture.Backend.Pending.SetResult();
        await fixture.WaitForRenderAsync();
        Assert.Contains("class=\"home-fixed-summary-grid\"", await fixture.HtmlAsync());
        Assert.Equal(1, fixture.Backend.DashboardCalls);
    }

    [Fact]
    public async Task EmbeddedSummary_LoadsNormallyWithoutPersistingRouteState()
    {
        await using var fixture = new Fixture();
        await fixture.RenderAsync(embedded: true);
        Assert.Contains("class=\"home-fixed-summary-grid\"", await fixture.HtmlAsync());
        Assert.Equal(1, fixture.Backend.DashboardCalls);
        Assert.Empty((await fixture.PersistAsync()).State);
        Assert.Equal(0, fixture.Warmup.Calls);
    }

    [Fact]
    public async Task InteractiveRenders_StartSecondaryWorkOnlyOnce()
    {
        await using var fixture = new Fixture();
        await fixture.RenderAsync();
        Assert.Equal(0, fixture.Warmup.Calls);
        Assert.Equal(0, fixture.Donors.Calls);

        await fixture.InteractiveRenderAsync(firstRender: true);
        await fixture.Donors.Called.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.InteractiveRenderAsync(firstRender: false);

        Assert.Equal(1, fixture.Warmup.Calls);
        Assert.Equal(1, fixture.Donors.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prerender_DisablesControlsWhileKeepingSummariesVisible(bool embedded)
    {
        await using var fixture = new Fixture();
        await fixture.RenderAsync(embedded, showWelcomeHeader: !embedded);

        var html = await fixture.HtmlAsync();
        AssertControlsDisabled(html, disabled: true);
        Assert.Contains("class=\"home-fixed-summary-grid\"", html);
        Assert.Contains(123m.ToString("C", CultureInfo.CurrentCulture), html);
        Assert.Contains(456m.ToString("C", CultureInfo.CurrentCulture), html);
    }

    [Fact]
    public async Task Handoff_EnablesControlsOnlyAfterInteractiveReauthorizationCompletes()
    {
        await using var prerender = new Fixture();
        await prerender.RenderAsync();
        var state = await prerender.PersistAsync();
        await using var interactive = new Fixture();
        interactive.SetInteractive();
        interactive.Authorization.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await interactive.RestoreAsync(state);
        await interactive.BeginRenderAsync(showWelcomeHeader: true);

        Assert.Empty(interactive.LoadingStates);
        Assert.Equal(0, interactive.Backend.DashboardCalls);

        interactive.Authorization.Pending.SetResult();
        await interactive.WaitForRenderAsync();

        AssertControlsDisabled(await interactive.HtmlAsync(), disabled: false);
        Assert.Equal(1, interactive.Backend.DashboardCalls);
        Assert.Equal(1, interactive.Backend.SummaryCalls);
    }

    [Fact]
    public async Task DisposedHandoff_DoesNotRenderOrRegisterLatePersistence()
    {
        await using var prerender = new Fixture();
        await prerender.RenderAsync();
        var state = await prerender.PersistAsync();
        await using var interactive = new Fixture();
        interactive.SetInteractive();
        interactive.Authorization.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await interactive.RestoreAsync(state);
        await interactive.BeginRenderAsync();

        interactive.DisposePage();
        interactive.Authorization.Pending.SetResult();
        await interactive.WaitForRenderAsync();

        Assert.Empty(interactive.LoadingStates);
        Assert.Empty((await interactive.PersistAsync()).State);
        Assert.Equal(0, interactive.Backend.DashboardCalls);
        Assert.Equal(0, interactive.Backend.SummaryCalls);
    }

    [Fact]
    public async Task FailedInitialization_EnablesRetryOnceInteractive()
    {
        await using var fixture = new Fixture();
        fixture.Backend.Fail = true;
        await fixture.RenderAsync(showWelcomeHeader: true);

        var html = await fixture.HtmlAsync();
        Assert.Contains("role=\"alert\"", html);
        AssertControlsDisabled(html, disabled: true, expectDropdown: false);

        await fixture.InteractiveRenderAsync(firstRender: true);
        AssertControlsDisabled(await fixture.HtmlAsync(), disabled: false, expectDropdown: false);

        fixture.Backend.Fail = false;
        await fixture.InvokeAsync("RetryHomeAsync");
        html = await fixture.HtmlAsync();
        Assert.DoesNotContain("role=\"alert\"", html);
        Assert.Contains("class=\"home-fixed-summary-grid\"", html);
        AssertControlsDisabled(html, disabled: false);
    }

    [Fact]
    public async Task InteractiveGraphs_HaveEnabledControls()
    {
        await using var fixture = new Fixture();
        fixture.SetInteractive();
        await fixture.RenderAsync(showWelcomeHeader: true);
        await fixture.InvokeAsync("OnVisualizationButtonClicked");

        var html = await fixture.HtmlAsync();
        Assert.Contains("role=\"checkbox\"", html);
        AssertControlsDisabled(html, disabled: false);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task MissingGiftSlot_PreservesTheWarningRowWhileCheckingAndAfterResults(int donorCount)
    {
        await using var fixture = new Fixture();
        await fixture.RenderAsync();
        var html = await fixture.HtmlAsync();
        Assert.Contains("class=\"home-missing-gift-slot\" aria-busy=\"true\"", html);
        Assert.Contains("width:100%;visibility:hidden;", html);
        Assert.Contains("home-missing-gift-button", html);

        fixture.Donors.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var check = fixture.InvokeAsync("ComputeMissingGiftAlertsAsync");
        await fixture.Donors.Called.Task.WaitAsync(TimeSpan.FromSeconds(5));
        html = await fixture.HtmlAsync();
        Assert.Contains("home-missing-gift-button", html);
        Assert.Contains("width:100%;visibility:hidden;", html);
        Assert.DoesNotContain("section-loading-boundary", html);

        fixture.Donors.Pending.SetResult(Enumerable.Range(1, donorCount)
            .Select(id => new DonorSummaryDto { DonorId = id, Name = $"Example giver {id}" }).ToList());
        await check;
        html = await fixture.HtmlAsync();
        Assert.Contains("home-missing-gift-button", html);
        Assert.Equal(donorCount == 0, html.Contains("width:100%;visibility:hidden;", StringComparison.Ordinal));
        Assert.DoesNotContain("section-loading-boundary", html);
        Assert.Contains("class=\"home-fixed-summary-grid\"", html);
    }

    private static void AssertControlsDisabled(string html, bool disabled, bool expectDropdown = true)
    {
        html = Regex.Replace(html, @"<div\b[^>]*aria-hidden=""true""[^>]*>.*?</div>", string.Empty, RegexOptions.Singleline);
        var buttons = Regex.Matches(html, @"<button\b[^>]*>");
        Assert.NotEmpty(buttons);
        Assert.All(buttons, button =>
        {
            if (button.Value.Contains("rz-datepicker-trigger", StringComparison.Ordinal))
            {
                Assert.Equal(disabled, button.Value.Contains("rz-state-disabled", StringComparison.Ordinal));
                if (disabled) Assert.Contains("tabindex=\"-1\"", button.Value);
            }
            else
            {
                Assert.Equal(disabled, Regex.IsMatch(button.Value, @"\sdisabled(?:=|\s|>)"));
            }
        });

        var dateInputs = Regex.Matches(html, @"<input\b(?=[^>]*class=""[^""]*rz-inputtext)[^>]*>");
        if (expectDropdown) Assert.NotEmpty(dateInputs);
        Assert.All(dateInputs, input => Assert.Equal(disabled, Regex.IsMatch(input.Value, @"\sdisabled(?:=|\s|>)")));

        var dropdowns = Regex.Matches(html, @"<div\b(?=[^>]*role=""combobox"")[^>]*>");
        if (expectDropdown) Assert.NotEmpty(dropdowns);
        Assert.All(dropdowns, dropdown => Assert.Equal(disabled, dropdown.Value.Contains("rz-state-disabled", StringComparison.Ordinal)));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider provider;
        private readonly ReadinessHtmlRenderer renderer;
        private HtmlRootComponent root;
        private Home home = null!;
        public Dashboard Backend { get; }
        public Authorization Authorization { get; } = new();
        public CacheInvalidationVersion Version { get; } = new();
        public Warmup Warmup { get; } = new();
        public Donors Donors { get; }
        public IReadOnlyList<bool> LoadingStates => renderer.LoadingStates;
        public ISessionUserStateService Session => provider.GetRequiredService<ISessionUserStateService>();
        private ComponentStatePersistenceManager Persistence => provider.GetRequiredService<ComponentStatePersistenceManager>();

        public Fixture(Dashboard? backend = null, string userId = "1", string uri = "https://localhost/")
        {
            Backend = backend ?? new();
            var donorService = DispatchProxy.Create<IDonorService, Donors>();
            Donors = (Donors)donorService;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddLocalization();
            services.AddMemoryCache();
            services.AddRadzenComponents();
            services.AddSingleton<ComponentStatePersistenceManager>();
            services.AddSingleton(p => p.GetRequiredService<ComponentStatePersistenceManager>().State);
            services.AddSingleton<ICacheInvalidationVersion>(Version);
            services.AddSingleton<IJSRuntime, UnusedJs>();
            services.AddSingleton<NavigationManager>(new TestNavigation(uri));
            services.AddSingleton<AuthenticationStateProvider>(new Authentication(userId));
            services.AddSingleton<IUserIdResolver, UserIdResolver>();
            services.AddSingleton<IUserSelectionService, MemoryUserSelectionService>();
            services.AddSingleton<IUserDateRangeSelectionService, MemoryUserDateRangeSelectionService>();
            services.AddSingleton<IUserScopedCacheInvalidator, EmptyInvalidator>();
            services.AddSingleton<ISessionUserStateService, SessionUserStateService>();
            services.AddSingleton<IDateRangeStateService, DateRangeStateService>();
            services.AddSingleton<UserSessionHydrationService>();
            services.AddSingleton<PageLoadCorrelationContext>();
            services.AddSingleton<IHomeAuthorizationService>(Authorization);
            services.AddSingleton<IFinancialDashboardService>(Backend);
            services.AddSingleton<IAccountSnapshotWarmupService>(Warmup);
            services.AddSingleton(donorService);
            provider = services.BuildServiceProvider();
            Session.CurrentUserId = userId;
            Session.SelectedAccountFund = "A";
            Session.SelectedStartDate = new DateTime(2024, 2, 1);
            Session.SelectedEndDate = new DateTime(2024, 2, 10);
            Session.SelectedDatePreset = "Custom";
            renderer = new ReadinessHtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        }

        public Task BeginRenderAsync(bool embedded = false, bool showWelcomeHeader = false) => renderer.Dispatcher.InvokeAsync(() =>
        {
            home = new Home();
            foreach (var property in typeof(Home).GetProperties(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                         .Where(property => property.IsDefined(typeof(InjectAttribute), true)))
                property.SetValue(home, provider.GetRequiredService(property.PropertyType));
            renderer.ObserveLoading = () => (bool)typeof(Home).GetField("isHomeInitializing", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(home)!;
            root = renderer.BeginRenderingComponent(home, ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(Home.EmbedMode)] = embedded,
                [nameof(Home.ShowWelcomeHeader)] = showWelcomeHeader
            }));
        });

        public async Task RenderAsync(bool embedded = false, bool showWelcomeHeader = false)
        {
            await BeginRenderAsync(embedded, showWelcomeHeader);
            await WaitForRenderAsync();
        }
        public Task WaitForRenderAsync() => root.QuiescenceTask;
        public void DisposePage() => home.Dispose();
        public void SetInteractive() => renderer.Interactive = true;
        public Task InteractiveRenderAsync(bool firstRender)
        {
            SetInteractive();
            return InvokeAsync("OnAfterRenderAsync", firstRender);
        }
        public Task InvokeAsync(string method, params object[] arguments) => renderer.Dispatcher.InvokeAsync(() =>
            ((IHandleEvent)home).HandleEventAsync(new EventCallbackWorkItem((Func<Task>)(() =>
                (Task)typeof(Home).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(home, arguments)!)), null));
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

    private sealed class ReadinessHtmlRenderer(IServiceProvider services, ILoggerFactory loggerFactory) : StaticHtmlRenderer(services, loggerFactory)
    {
        public bool Interactive { get; set; }
        public Func<bool>? ObserveLoading { get; set; }
        public List<bool> LoadingStates { get; } = [];
        protected override RendererInfo RendererInfo => new("HomeTest", Interactive);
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
            State = new Dictionary<string, byte[]>(state);
            return Task.CompletedTask;
        }
        public bool SupportsRenderMode(IComponentRenderMode renderMode) => renderMode is InteractiveServerRenderMode;
    }

    private sealed class Authorization : IHomeAuthorizationService
    {
        public int Calls { get; private set; }
        public int AccountId { get; set; } = 1;
        public bool Deny { get; set; }
        public TaskCompletionSource? Pending { get; set; }
        public async Task<HomeAuthorizationResult> AuthorizeAsync(string userIdentifier, string? preferredFund, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Pending is not null) await Pending.Task;
            return new(!Deny, false, 1, new(), Deny ? null : new() { AccountId = AccountId, Fund = preferredFund ?? "A" }, "", Deny);
        }
    }

    private sealed class Dashboard : IFinancialDashboardService
    {
        public int AccountCount { get; set; } = 2;
        public int DashboardCalls { get; private set; }
        public int SummaryCalls { get; private set; }
        public string LastAccount { get; private set; } = string.Empty;
        public DateTime LastEndDate { get; private set; }
        public bool Fail { get; set; }
        public TaskCompletionSource? Pending { get; set; }
        public async Task<FinancialDashboardDto> GetDashboardSummaryDataAsync(string accountFund, string userId)
        {
            DashboardCalls++;
            LastAccount = accountFund;
            if (Pending is not null) await Pending.Task;
            if (Fail) throw new InvalidOperationException("Dashboard load failed.");
            return new()
            {
                SelectedAccount = accountFund,
                HasAccountData = true,
                CurrentMonth = new() { TotalDonations = 456m },
                UserAccounts = Enumerable.Range(1, AccountCount).Select(id => new UserAccountDto
                {
                    AccountId = id, Fund = id == 1 ? "A" : id == 2 ? "B" : "Synthetic fund " + id,
                    DisplayName = "Synthetic account " + id, AccountingClass = "Synthetic class " + id,
                    AccountNumber = "123456", IsDefault = id == 1
                }).ToList()
            };
        }
        public Task<FinancialSummaryDto> GetCustomSummaryAsync(string accountFund, DateTime startDate, DateTime endDate, string userId)
        {
            SummaryCalls++;
            LastEndDate = endDate;
            return Task.FromResult(new FinancialSummaryDto { TotalDonations = 123m });
        }
        public Task<FinancialDashboardDto> GetDashboardDataAsync(string accountFund, string userId) => GetDashboardSummaryDataAsync(accountFund, userId);
        public Task<List<MonthlyAccountVisualizationDto>> GetMonthlyVisualizationAsync(string accountFund, DateTime startDate, DateTime endDate, string userId) => Task.FromResult(new List<MonthlyAccountVisualizationDto>());
        public Task<List<UserAccountDto>> GetUserAccountsAsync(string userId) => throw new NotImplementedException();
        public Task<bool> ValidateAccountAccessAsync(string accountFund, string userId) => throw new NotImplementedException();
    }

    private sealed class Authentication(string userId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", userId)], "test"))));
    }
    private sealed class Warmup : IAccountSnapshotWarmupService
    {
        public int Calls { get; private set; }
        public Task WarmInitialAccountsAsync(IEnumerable<UserAccountContextAccount> accounts, int? defaultAccountId, string userId = "", bool isAdminOrViewer = false, Cya2.Core.ValueObjects.DateRange? donorSummaryRange = null, bool isAdminUser = false, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
        public void WarmDefaultAccount(Account account) => throw new NotImplementedException();
        public void RecordSelection(Account account) => throw new NotImplementedException();
        public void RecordSelection(UserAccountContextAccount account) => throw new NotImplementedException();
        public void RecordSelection(UserAccountContextAccount account, string userId, bool isAdminOrViewer = false) => throw new NotImplementedException();
        public Task WarmSelectedAccountAsync(UserAccountContextAccount account, string userId, bool isAdminOrViewer = false, Cya2.Core.ValueObjects.DateRange? donorSummaryRange = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void Invalidate() => throw new NotImplementedException();
    }
    public class Donors : DispatchProxy
    {
        public int Calls { get; private set; }
        public TaskCompletionSource<List<DonorSummaryDto>>? Pending { get; set; }
        public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Calls++;
            Called.TrySetResult();
            return method?.Name == nameof(IDonorService.GetMissingGiftDonorsAsync)
                ? Pending?.Task ?? Task.FromResult(new List<DonorSummaryDto>()) : throw new NotImplementedException();
        }
    }
    private sealed class EmptyInvalidator : IUserScopedCacheInvalidator { public void RemoveUser(string userId) { } }
    private sealed class TestNavigation : NavigationManager { public TestNavigation(string uri) => Initialize("https://localhost/", uri); }
    private sealed class UnusedJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new InvalidOperationException("Prerendering must not invoke JavaScript.");
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new InvalidOperationException("Prerendering must not invoke JavaScript.");
    }
}