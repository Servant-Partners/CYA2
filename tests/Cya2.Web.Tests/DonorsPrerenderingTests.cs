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
using Xunit.Abstractions;
using DateRange = Cya2.Core.ValueObjects.DateRange;

namespace Cya2.Web.Tests;

public sealed class DonorsPrerenderingTests(ITestOutputHelper output)
{
    [Fact]
    public async Task CacheHit_RendersContactsWithInactiveControlsAndPersistsProtectedState()
    {
        await using var fixture = new Fixture();
        await fixture.RenderAsync();
        var html = await fixture.HtmlAsync();
        Assert.Contains("Synthetic giver", html);
        Assert.Contains("contact@example.test", html);
        Assert.Contains("inert", PageRoot(html));
        Assert.Contains("disabled", Regex.Match(html, "<input(?=[^>]*aria-label=)[^>]*>").Value);
        Assert.DoesNotContain("section-loading-boundary", html);
        var state = Assert.Single((await fixture.PersistAsync()).State);
        Assert.DoesNotContain("\"Data\":", Encoding.UTF8.GetString(state.Value));
        Assert.DoesNotContain("contact@example.test", Encoding.UTF8.GetString(state.Value));
        Assert.Equal(1, fixture.Cache.Probes);
        Assert.Equal(0, fixture.Backend.Loads);
    }

    [Fact]
    public async Task CacheMiss_RendersShellWithoutNormalReadThenLoadsInteractively()
    {
        var cache = new Cached { Hit = false };
        await using var prerender = new Fixture(cache);
        await prerender.RenderAsync();
        Assert.Contains("section-loading-boundary", await prerender.HtmlAsync());
        Assert.Equal(0, prerender.Backend.Loads);
        var store = await prerender.PersistAsync();
        Assert.Empty(store.State);
        await using var interactive = new Fixture(cache, interactive: true);
        await interactive.RestoreAsync(store);
        await interactive.RenderAsync();
        Assert.Contains("Synthetic giver", await interactive.HtmlAsync());
        Assert.DoesNotContain("inert", PageRoot(await interactive.HtmlAsync()));
        Assert.Equal(1, interactive.Backend.Loads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingHandoff_PreservesSsrUntilFreshAuthorizationCompletes(bool allDates)
    {
        await using var prerender = new Fixture(allDates: allDates);
        await prerender.RenderAsync();
        var store = await prerender.PersistAsync();
        await using var interactive = new Fixture(prerender.Cache, interactive: true, allDates: allDates);
        interactive.Authorization.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await interactive.RestoreAsync(store);
        await interactive.BeginAsync();
        await interactive.Authorization.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(interactive.LoadingStates);
        interactive.Authorization.Pending.SetResult();
        await interactive.WaitAsync();
        Assert.NotEmpty(interactive.LoadingStates);
        Assert.All(interactive.LoadingStates, loading => Assert.False(loading));
        Assert.Contains("contact@example.test", await interactive.HtmlAsync());
        Assert.DoesNotContain("inert", PageRoot(await interactive.HtmlAsync()));
        Assert.Equal([42], interactive.Authorization.AccountIds);
        Assert.Equal(0, interactive.Backend.Loads);
        Assert.Equal(2, prerender.Cache.Probes);
    }

    [Theory]
    [InlineData("user")]
    [InlineData("account")]
    [InlineData("dates")]
    [InlineData("preset")]
    [InlineData("generation")]
    [InlineData("privilege")]
    [InlineData("revoked")]
    public async Task MismatchedHandoff_DoesNotApplySavedRows(string mismatch)
    {
        await using var prerender = new Fixture();
        await prerender.RenderAsync();
        var store = await prerender.PersistAsync();
        await using var interactive = new Fixture(interactive: true, userId: mismatch == "user" ? "2" : "1");
        if (mismatch == "account") interactive.Session.SelectedAccountFund = "Other";
        if (mismatch == "dates") interactive.Session.SelectedStartDate = interactive.Session.SelectedStartDate!.Value.AddDays(-1);
        if (mismatch == "preset") interactive.Session.SelectedDatePreset = "LastMonth";
        if (mismatch == "generation") interactive.Versions.Invalidate();
        if (mismatch == "privilege") interactive.Authorization.AllAccounts = true;
        if (mismatch == "revoked") interactive.Authorization.Allowed = false;
        interactive.Backend.Name = "Fresh result";
        await interactive.RestoreAsync(store);
        await interactive.RenderAsync();
        var html = await interactive.HtmlAsync();
        Assert.DoesNotContain("Synthetic giver", html);
        Assert.DoesNotContain("contact@example.test", html);
        if (mismatch == "revoked")
        {
            Assert.Contains("role=\"alert\"", html);
            Assert.Equal(0, interactive.Backend.Loads);
        }
        else
        {
            Assert.Contains("Fresh result", html);
            Assert.Equal(1, interactive.Backend.Loads);
        }
    }

    [Fact]
    public async Task DisposedHandoff_DoesNotRenderOrRegisterLatePersistence()
    {
        await using var prerender = new Fixture();
        await prerender.RenderAsync();
        var store = await prerender.PersistAsync();
        await using var interactive = new Fixture(interactive: true);
        interactive.Authorization.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await interactive.RestoreAsync(store);
        await interactive.BeginAsync();
        await interactive.Authorization.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        interactive.DisposePage();
        interactive.Authorization.Pending.SetResult();
        await interactive.WaitAsync();
        Assert.Empty(interactive.LoadingStates);
        Assert.Empty((await interactive.PersistAsync()).State);
        Assert.Equal(0, interactive.Backend.Loads);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    [InlineData(500)]
    [InlineData(1000)]
    public async Task HttpResponse_PrerendersDonorsWithBoundedProtectedPayload(int count)
    {
        var cache = new Cached { Count = count };
        using var root = new WebAuthorizationTestHost();
        using var host = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<ICachedDonorPageService>(cache)));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Add(WebAuthorizationTestHost.IdentityHeader, "regular");
        using var response = await client.GetAsync("/donors");
        var raw = await response.Content.ReadAsStringAsync();
        var html = WebUtility.HtmlDecode(raw);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Blazor-Server-Component-State:", html);
        Assert.DoesNotContain("Donors.InitialData", html);
        Assert.DoesNotContain("<blazor-ssr", html);
        Assert.Contains("inert", PageRoot(html));
        Assert.Equal(count, Regex.Matches(html, ">contact@example.test<").Count);
        Assert.Equal(1, cache.Probes);
        var startupBytes = PrerenderPayloadAssertions.FitsCircuitStart(host.Services, raw, "/donors");
        output.WriteLine($"Donors response: rows={count}, uncompressedUtf8Bytes={Encoding.UTF8.GetByteCount(raw)}");
        output.WriteLine($"Donors circuit startup: bytes={startupBytes}");
    }

    private static string PageRoot(string html) => Regex.Match(html, "<div class=\"reporting-page\"[^>]*>").Value;

    [Fact]
    public async Task RestoredContactsSupportSelectionAndCopyWithoutAdditionalDonorReads()
    {
        await using var prerender = new Fixture();
        await prerender.RenderAsync();
        var store = await prerender.PersistAsync();
        await using var interactive = new Fixture(interactive: true);
        await interactive.RestoreAsync(store);
        await interactive.RenderAsync();
        interactive.SetField("selectedDonor", "Synthetic giver 1");
        await interactive.InvokeAsync("OnDonorSelected");
        Assert.Contains("id=\"donor-info-card\"", await interactive.HtmlAsync());
        await interactive.InvokeAsync("CopySelectedDonor");
        Assert.Equal(["scrollToIfHidden", "navigator.clipboard.writeText"], interactive.JavaScript.Calls);
        Assert.Contains("contact@example.test", interactive.JavaScript.Clipboard);
        Assert.Equal(0, interactive.Backend.Loads);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider provider;
        private readonly TestRenderer renderer;
        private HtmlRootComponent root;
        private Donors page = null!;
        public Cached Cache { get; }
        public DonorProxy Backend { get; }
        public Authorization Authorization { get; } = new();
        public JsProbe JavaScript { get; } = new();
        public CacheInvalidationVersion Versions { get; } = new();
        public ISessionUserStateService Session => provider.GetRequiredService<ISessionUserStateService>();
        public List<bool> LoadingStates => renderer.LoadingStates;
        private ComponentStatePersistenceManager Persistence => provider.GetRequiredService<ComponentStatePersistenceManager>();

        public Fixture(Cached? cache = null, bool interactive = false, bool allDates = false, string userId = "1")
        {
            Cache = cache ?? new();
            var donors = DispatchProxy.Create<IDonorService, DonorProxy>();
            Backend = (DonorProxy)donors;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddLocalization();
            services.AddMemoryCache();
            services.AddRadzenComponents();
            services.AddSingleton<ComponentStatePersistenceManager>();
            services.AddSingleton(p => p.GetRequiredService<ComponentStatePersistenceManager>().State);
            services.AddSingleton<ICacheInvalidationVersion>(Versions);
            services.AddSingleton<IUserAuthorizationService>(Authorization);
            services.AddSingleton<ICachedDonorPageService>(Cache);
            services.AddSingleton<IUserAccountContextService, Context>();
            services.AddSingleton<IUserOverflowWarmupService, UnusedOverflow>();
            services.AddSingleton<IJSRuntime>(JavaScript);
            services.AddSingleton<NavigationManager, Navigation>();
            services.AddSingleton<AuthenticationStateProvider>(new Authentication(userId));
            services.AddSingleton<IUserIdResolver, UserIdResolver>();
            services.AddSingleton<IUserSelectionService, MemoryUserSelectionService>();
            services.AddSingleton<IUserDateRangeSelectionService, MemoryUserDateRangeSelectionService>();
            services.AddSingleton<IUserScopedCacheInvalidator, EmptyInvalidator>();
            services.AddSingleton<ISessionUserStateService, SessionUserStateService>();
            services.AddSingleton<IDateRangeStateService, DateRangeStateService>();
            services.AddSingleton<UserSessionHydrationService>();
            services.AddSingleton(donors);
            services.AddSingleton<IAccountSelectionCoordinator, UnusedCoordinator>();
            provider = services.BuildServiceProvider();
            Session.CurrentUserId = userId;
            Session.SelectedAccountFund = "Primary";
            Session.SelectedStartDate = new DateTime(2026, 1, 1);
            Session.SelectedEndDate = new DateTime(2026, 1, 31);
            Session.SelectedDatePreset = allDates ? "AllDates" : "Custom";
            renderer = new(provider, provider.GetRequiredService<ILoggerFactory>()) { Interactive = interactive };
        }

        public Task BeginAsync() => renderer.Dispatcher.InvokeAsync(() =>
        {
            page = new();
            foreach (var property in typeof(Donors).GetProperties(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .Where(property => property.IsDefined(typeof(InjectAttribute), true)))
                property.SetValue(page, provider.GetRequiredService(property.PropertyType));
            renderer.ObserveLoading = () => (bool)typeof(Donors).GetField("isLoading", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            root = renderer.BeginRenderingComponent(page, ParameterView.Empty);
        });
        public Task WaitAsync() => root.QuiescenceTask;
        public async Task RenderAsync() { await BeginAsync(); await WaitAsync(); }
        public void DisposePage() => page.Dispose();
        public void SetField(string name, object value) => typeof(Donors).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);
        public Task InvokeAsync(string method) => renderer.Dispatcher.InvokeAsync(() => ((IHandleEvent)page).HandleEventAsync(
            new EventCallbackWorkItem((Func<Task>)(() => (Task)typeof(Donors).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!)), null));
        public Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(() => WebUtility.HtmlDecode(root.ToHtmlString()));
        public Task RestoreAsync(StateStore store) => Persistence.RestoreStateAsync(store);
        public async Task<StateStore> PersistAsync()
        {
            var store = new StateStore();
            await renderer.Dispatcher.InvokeAsync(() => Persistence.PersistStateAsync(store, renderer));
            return store;
        }
        public async ValueTask DisposeAsync() { await renderer.DisposeAsync(); await provider.DisposeAsync(); }
    }

    private sealed class TestRenderer(IServiceProvider services, ILoggerFactory logger) : StaticHtmlRenderer(services, logger)
    {
        public bool Interactive { get; set; }
        public Func<bool>? ObserveLoading { get; set; }
        public List<bool> LoadingStates { get; } = [];
        protected override RendererInfo RendererInfo => new("DonorsTest", Interactive);
        protected override Task UpdateDisplayAsync(in RenderBatch batch)
        {
            if (ObserveLoading is not null) LoadingStates.Add(ObserveLoading());
            return base.UpdateDisplayAsync(batch);
        }
    }
    private sealed class StateStore : IPersistentComponentStateStore
    {
        public Dictionary<string, byte[]> State { get; private set; } = [];
        public Task<IDictionary<string, byte[]>> GetPersistedStateAsync() => Task.FromResult<IDictionary<string, byte[]>>(new Dictionary<string, byte[]>(State));
        public Task PersistStateAsync(IReadOnlyDictionary<string, byte[]> state) { State = new(state); return Task.CompletedTask; }
        public bool SupportsRenderMode(IComponentRenderMode mode) => mode is InteractiveServerRenderMode;
    }
    private sealed class Cached : ICachedDonorPageService
    {
        public bool Hit { get; set; } = true;
        public int Count { get; set; } = 1;
        public int Probes { get; private set; }
        public Task<DonorPageDataDto?> TryGetAsync(string requestedAccount, string selectedSubAccount, DateRange? range, string userId)
        {
            Probes++;
            return Task.FromResult<DonorPageDataDto?>(Hit ? new()
            {
                SelectedAccount = "Primary", UserAccounts = [new() { AccountId = 42, Fund = "Primary", DisplayName = "Synthetic account" }],
                Donors = Enumerable.Range(1, Count).Select(id => new DonorSummaryDto
                {
                    DonorId = id, Name = "Synthetic giver " + id, Email = "contact@example.test", PhoneSummary = "555-0100",
                    AddressSummary = "123 Synthetic Street", City = "Example", Total = 123m
                }).ToList()
            } : null);
        }
    }
    public class DonorProxy : DispatchProxy
    {
        public int Loads { get; private set; }
        public string Name { get; set; } = "Synthetic giver";
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IDonorService.GetSubAccountsForAccountAsync)) return Task.FromResult(new List<SubAccount>());
            if (method.Name == nameof(IDonorService.GetDonorSummariesForSelectionAsync))
            {
                Loads++;
                return Task.FromResult(new List<DonorSummaryDto> { new() { DonorId = 7, Name = Name } });
            }
            throw new InvalidOperationException("Unexpected donor operation: " + method.Name);
        }
    }
    private sealed class Context : IUserAccountContextService
    {
        public Task<UserAccountContext?> GetContextAsync(string userId, bool isAdminOrViewerHint = false) => Task.FromResult<UserAccountContext?>(new()
        {
            Accounts = [new() { AccountId = 42, Fund = "Primary", DisplayName = "Synthetic account" }, new() { AccountId = 43, Fund = "Other", DisplayName = "Other account" }]
        });
        public UserAccountContextAccount? ResolveSelectedAccount(UserAccountContext context, string? preferredIdentity) => throw new NotSupportedException();
        public void Invalidate(string userId) { }
    }
    private sealed class Authorization : IUserAuthorizationService
    {
        public bool Allowed { get; set; } = true;
        public bool AllAccounts { get; set; }
        public List<int> AccountIds { get; } = [];
        public TaskCompletionSource? Pending { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, int accountId)
        {
            AccountIds.Add(accountId); Entered.TrySetResult();
            if (Pending is not null) await Pending.Task;
            return new(Allowed, true, AllAccounts, false, 1, string.Empty);
        }
        public Task<UserAuthorizationResult> ValidateUserAsync(string userIdentifier) => throw new NotSupportedException();
        public Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, string accountFund) => throw new NotSupportedException();
    }
    private sealed class Authentication(string userId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
            new ClaimsIdentity([new Claim("UserId", userId)], "test"))));
    }
    private sealed class Navigation : NavigationManager { public Navigation() => Initialize("https://localhost/", "https://localhost/donors"); }
    private sealed class EmptyInvalidator : IUserScopedCacheInvalidator { public void RemoveUser(string userId) { } }
    private sealed class UnusedOverflow : IUserOverflowWarmupService
    {
        public Task WarmAsync(UserAccountContextAccount account, string userId, DateRange range, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Donors must not prefetch accounting data.");
    }
    private sealed class UnusedCoordinator : IAccountSelectionCoordinator
    {
        public Task SelectAsync(UserAccountContextAccount account, string userId, bool isAdminOrViewer, bool persistSelection, DateRange? donorSummaryRange = null)
            => throw new InvalidOperationException("Initial Donors reads must not start account-selection warmup.");
    }
    private sealed class JsProbe : IJSRuntime
    {
        public List<string> Calls { get; } = [];
        public string Clipboard { get; private set; } = string.Empty;
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
        {
            if (identifier is not ("scrollToIfHidden" or "navigator.clipboard.writeText"))
                throw new InvalidOperationException("Unexpected JavaScript operation: " + identifier);
            Calls.Add(identifier);
            if (identifier == "navigator.clipboard.writeText") Clipboard = (string)args![0]!;
            return ValueTask.FromResult(default(T)!);
        }
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args) => InvokeAsync<T>(identifier, args);
    }
}