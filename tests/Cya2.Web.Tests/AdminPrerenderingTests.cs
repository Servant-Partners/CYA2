using System.Net;
using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cya2.Application.DTOs;
using Cya2.Application.Interfaces;
using Cya2.Application.Services;
using Cya2.Core.Entities;
using cya2.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.Infrastructure;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Xunit;

namespace Cya2.Web.Tests;

public sealed class AdminPrerenderingTests
{
    [Fact]
    public async Task LargeAdminLists_StartInteractiveCircuitWithinSignalRLimit()
    {
        var backend = new Preload { ExtraAccounts = 225 };
        var authorization = new Authorization();
        using var root = new WebAuthorizationTestHost();
        using var host = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IAdminPreloadService>(backend);
            services.AddSingleton<IUserAuthorizationService>(authorization);
        }));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Add(WebAuthorizationTestHost.IdentityHeader, "admin");
        var html = await client.GetStringAsync("/admin");
        var state = Regex.Match(html, @"<!--Blazor-Server-Component-State:([^>]+)-->").Groups[1].Value;
        var markers = Regex.Matches(html, @"<!--Blazor:(\{.*?\})-->")
            .Select(match => JsonSerializer.Deserialize<JsonElement>(match.Groups[1].Value))
            .Where(marker => marker.TryGetProperty("type", out var type) && type.GetString() == "server")
            .OrderBy(marker => marker.GetProperty("sequence").GetInt32())
            .ToArray();
        Assert.NotEmpty(state);
        Assert.NotEmpty(markers);
        var records = JsonSerializer.Serialize(markers);
        var protocol = host.Services.GetServices<IHubProtocol>().Single(p => p.Name == "blazorpack");
        var message = protocol.GetMessageBytes(new InvocationMessage("1", "StartCircuit",
            ["https://localhost/", "https://localhost/admin", records, state]));
        Assert.InRange(message.Length, 1, 32768);

        var webSocketClient = host.Server.CreateWebSocketClient();
        webSocketClient.ConfigureRequest = request => request.Headers[WebAuthorizationTestHost.IdentityHeader] = "admin";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var socket = await webSocketClient.ConnectAsync(new Uri("wss://localhost/_blazor"), timeout.Token);
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"blazorpack\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, timeout.Token);
        var buffer = new byte[16384];
        var handshake = await socket.ReceiveAsync(buffer, timeout.Token);
        Assert.NotEqual(WebSocketMessageType.Close, handshake.MessageType);
        Assert.StartsWith("{}", Encoding.UTF8.GetString(buffer, 0, handshake.Count));
        await socket.SendAsync(message, WebSocketMessageType.Binary, true, timeout.Token);
        var received = await socket.ReceiveAsync(buffer, timeout.Token);
        Assert.NotEqual(WebSocketMessageType.Close, received.MessageType);
        while (authorization.Calls < 2 || backend.AccountCalls < 2 || backend.StaffCalls < 2 || backend.SubAccountCalls < 2)
            await Task.Delay(20, timeout.Token);
        Assert.Equal(WebSocketState.Open, socket.State);
    }

    [Fact]
    public async Task HttpResponse_PrerendersAdminWithoutListHandoffAndWithDisabledControls()
    {
        var backend = new Preload();
        var authorization = new Authorization();
        using var root = new WebAuthorizationTestHost();
        using var host = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IAdminPreloadService>(backend);
            services.AddSingleton<IUserAuthorizationService>(authorization);
        }));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add(WebAuthorizationTestHost.IdentityHeader, "admin");
        using var response = await client.GetAsync("/admin");
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("class=\"admin-cards-grid\"", html);
        Assert.Contains("Blazor-Server-Component-State:", html);
        Assert.DoesNotContain("<blazor-ssr", html);
        AssertDisabledControls(html[html.IndexOf("<main ", StringComparison.Ordinal)..]);
        AssertLoads(backend, 1);
        Assert.Equal(1, authorization.Calls);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("regular", HttpStatusCode.Forbidden)]
    [InlineData("viewer", HttpStatusCode.Forbidden)]
    public async Task HttpResponse_RejectsUnauthorizedUsersBeforePreloading(string? identity, HttpStatusCode expected)
    {
        var backend = new Preload();
        using var root = new WebAuthorizationTestHost();
        using var host = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<IAdminPreloadService>(backend)));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (identity is not null) client.DefaultRequestHeaders.Add(WebAuthorizationTestHost.IdentityHeader, identity);

        using var response = await client.GetAsync("/admin");

        Assert.Equal(expected, response.StatusCode);
        AssertLoads(backend, 0);
        Assert.DoesNotContain("Blazor-Server-Component-State:", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task HttpResponse_DemotedAdminRedirectsWithoutLoadingData()
    {
        var backend = new Preload();
        var authorization = new Authorization { IsAdmin = false };
        using var root = new WebAuthorizationTestHost();
        using var host = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IAdminPreloadService>(backend);
            services.AddSingleton<IUserAuthorizationService>(authorization);
        }));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add(WebAuthorizationTestHost.IdentityHeader, "admin");

        using var response = await client.GetAsync("/admin");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.EndsWith("/logout?returnUrl=/not-authorized", response.Headers.Location?.OriginalString);
        Assert.Equal(1, authorization.Calls);
        AssertLoads(backend, 0);
    }

    [Fact]
    public async Task Prerender_LoadsInitialListsWithoutSelectingAnAccountOrOpeningDialogs()
    {
        await using var fixture = new Fixture();
        fixture.Session.SelectedAccountFund = "Existing selection";
        await fixture.RenderAsync();

        AssertInitialData(fixture);
        Assert.Equal("Existing selection", fixture.Session.SelectedAccountFund);
        Assert.Equal(0, fixture.ReadField<int>("selectedStaffId"));
        Assert.Equal(0, fixture.ReadField<int>("selectedFundAccountId"));
        AssertDisabledControls(await fixture.HtmlAsync());
        Assert.Empty((await fixture.PersistAsync()).State);
        AssertLoads(fixture.Backend, 1);
    }

    [Theory]
    [InlineData("")]
    [InlineData("es-US")]
    public async Task InteractiveFixture_UsesDefaultApplicationCultureRegardlessOfAmbientCulture(string ambientCulture)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(ambientCulture);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(ambientCulture);
            await using var fixture = new Fixture(interactive: true);
            await fixture.RenderAsync();
            AssertReadyControls(await fixture.HtmlAsync());
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Fact]
    public async Task InteractiveInitialization_ReauthorizesBeforeLoadingCachedLists()
    {
        var backend = new Preload();
        await using var prerender = new Fixture(backend);
        await prerender.RenderAsync();
        await using var interactive = new Fixture(backend, interactive: true);
        interactive.Authorization.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await interactive.BeginRenderAsync();

        Assert.Empty(interactive.ReadField<List<Account>>("allAccounts"));
        Assert.Empty(interactive.ReadField<List<AdminUserDto>>("staff"));
        AssertDisabledControls(await interactive.HtmlAsync());
        AssertLoads(backend, 1);
        interactive.Authorization.Pending.SetResult();
        await interactive.WaitForRenderAsync();

        Assert.Equal(1, interactive.Authorization.Calls);
        AssertInitialData(interactive);
        AssertReadyControls(await interactive.HtmlAsync());
        AssertLoads(backend, 2);
    }

    [Fact]
    public async Task InteractiveInitialization_UsesCurrentPreloadData()
    {
        var backend = new Preload();
        await using var prerender = new Fixture(backend);
        await prerender.RenderAsync();
        await using var interactive = new Fixture(backend, interactive: true);
        backend.AccountName = "Updated primary account";
        await interactive.RenderAsync();

        Assert.Equal("Updated primary account", interactive.ReadField<List<Account>>("allAccounts")[0].Fund);
        Assert.Equal(1, interactive.Authorization.Calls);
        AssertLoads(backend, 2);
    }

    [Fact]
    public async Task InteractiveInitialization_DemotedAdminCannotLoadLists()
    {
        var backend = new Preload();
        await using var prerender = new Fixture(backend);
        await prerender.RenderAsync();
        await using var interactive = new Fixture(backend, interactive: true);
        interactive.Authorization.IsAdmin = false;
        await interactive.RenderAsync();

        Assert.Empty(interactive.ReadField<List<Account>>("allAccounts"));
        Assert.Empty(interactive.ReadField<List<AdminUserDto>>("staff"));
        Assert.Empty((await interactive.PersistAsync()).State);
        Assert.EndsWith("/logout?returnUrl=/not-authorized", interactive.Navigation.Uri);
        AssertDisabledControls(await interactive.HtmlAsync());
        AssertLoads(backend, 1);
    }

    [Theory]
    [InlineData("authorization")]
    [InlineData("accounts")]
    [InlineData("staff")]
    [InlineData("subaccounts")]
    public async Task FailedInitialization_RendersAnErrorWithoutPersistingPartialDataAndCanRetry(string failure)
    {
        await using var fixture = new Fixture();
        fixture.Authorization.Fail = failure == "authorization";
        fixture.Backend.Failure = failure;
        await fixture.RenderAsync();

        var html = await fixture.HtmlAsync();
        Assert.Contains("role=\"alert\"", html);
        AssertDisabledControls(html);
        Assert.Empty(fixture.ReadField<List<Account>>("allAccounts"));
        Assert.Empty((await fixture.PersistAsync()).State);

        fixture.SetInteractive();
        await fixture.InvokeAsync();
        html = await fixture.HtmlAsync();
        var retry = Regex.Match(html, @"<button\b[^>]*>Retry</button>").Value;
        Assert.NotEmpty(retry);
        Assert.DoesNotContain("disabled", retry);
        AssertUploadInputs(html, disabled: true);

        fixture.Authorization.Fail = false;
        fixture.Backend.Failure = null;
        await fixture.InvokeAsync("InitializeAdminDataAsync");

        AssertInitialData(fixture);
        Assert.DoesNotContain("role=\"alert\"", await fixture.HtmlAsync());
        AssertReadyControls(await fixture.HtmlAsync());
    }

    [Theory]
    [InlineData("Sub")]
    [InlineData("Intern")]
    public async Task InteractiveAccountModes_EnableTheirControlsAndKeepSelectionRestrictions(string mode)
    {
        await using var fixture = new Fixture(interactive: true);
        await fixture.RenderAsync();
        fixture.SetField("accountManagementMode", mode);
        await fixture.InvokeAsync();

        var html = await fixture.HtmlAsync();
        var dropdowns = Regex.Matches(html, @"<div\b(?=[^>]*role=""combobox"")[^>]*>");
        Assert.NotEmpty(dropdowns);
        Assert.All(dropdowns, dropdown => Assert.DoesNotContain("rz-state-disabled", dropdown.Value));
        Assert.Contains("disabled", Button(html, mode == "Intern" ? "Delete Intern Account" : "Delete Fund"));
        Assert.DoesNotContain("disabled", Button(html, mode == "Intern" ? "Create Intern Account" : "Add New Fund"));
    }

    private static void AssertLoads(Preload backend, int count)
    {
        Assert.Equal(count, backend.AccountCalls);
        Assert.Equal(count, backend.StaffCalls);
        Assert.Equal(count, backend.SubAccountCalls);
    }

    private static void AssertInitialData(Fixture fixture)
    {
        Assert.Equal(["Primary A", "Intern configuration"], fixture.ReadField<List<Account>>("allAccounts").Select(account => account.Fund));
        Assert.Equal("opaque-Intern-ID", fixture.ReadField<List<Account>>("allAccounts")[1].InternSourceId);
        Assert.Equal("Example staff", Assert.Single(fixture.ReadField<List<AdminUserDto>>("staff")).Name);
        Assert.Equal("Separate", Assert.Single(fixture.ReadField<List<SubAccount>>("subAccounts")).Kind);
    }

    private static void AssertDisabledControls(string html)
    {
        var controls = Regex.Matches(html, @"<(?:button|input)\b[^>]*>");
        Assert.NotEmpty(controls);
        Assert.All(controls, control =>
        {
            if (control.Value.Contains("rz-numeric-button", StringComparison.Ordinal)
                || control.Value.Contains("rz-dropdown-filter", StringComparison.Ordinal))
            {
                Assert.Contains("tabindex=\"-1\"", control.Value);
            }
            else
            {
                Assert.Matches(@"\sdisabled(?:=|\s|>)", control.Value);
            }
        });
        var numericControls = Regex.Matches(html, @"<span\b(?=[^>]*class=""[^""]*\brz-numeric(?:\s|""))[^>]*>");
        Assert.NotEmpty(numericControls);
        Assert.All(numericControls, numeric => Assert.Contains("rz-state-disabled", numeric.Value));
        var dropdowns = Regex.Matches(html, @"<div\b(?=[^>]*role=""combobox"")[^>]*>");
        Assert.NotEmpty(dropdowns);
        Assert.All(dropdowns, dropdown => Assert.Contains("rz-state-disabled", dropdown.Value));
        AssertUploadInputs(html, disabled: true);
    }

    private static void AssertReadyControls(string html)
    {
        AssertUploadInputs(html, disabled: false);
        Assert.DoesNotContain("disabled", Button(html, "Add New Account"));
        Assert.DoesNotContain("disabled", Button(html, "Add New User"));
        Assert.Contains("disabled", Button(html, "Delete Account"));
        Assert.Contains("disabled", Button(html, "Delete User"));
        var dropdowns = Regex.Matches(html, @"<div\b(?=[^>]*role=""combobox"")[^>]*>");
        Assert.NotEmpty(dropdowns);
        Assert.All(dropdowns, dropdown => Assert.DoesNotContain("rz-state-disabled", dropdown.Value));
    }

    private static string Button(string html, string text)
    {
        var button = Regex.Matches(html, @"<button\b[^>]*>.*?</button>", RegexOptions.Singleline)
            .Single(match => match.Value.Contains($">{text}<", StringComparison.Ordinal)).Value;
        return button[..(button.IndexOf('>') + 1)];
    }

    private static void AssertUploadInputs(string html, bool disabled)
    {
        foreach (var id in new[] { "donationFileInput", "accountingFileInput" })
        {
            var input = Regex.Match(html, $"<input\\b(?=[^>]*id=\"{id}\")[^>]*>").Value;
            Assert.NotEmpty(input);
            Assert.Equal(disabled, Regex.IsMatch(input, @"\sdisabled(?:=|\s|>)"));
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly CultureInfo previousCulture = CultureInfo.CurrentCulture;
        private readonly CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
        private readonly WebAuthorizationTestHost root = new();
        private readonly WebApplicationFactory<Program> host;
        private readonly AsyncServiceScope scope;
        private readonly ReadinessHtmlRenderer renderer;
        private HtmlRootComponent rendered;
        private Admin admin = null!;
        public Preload Backend { get; }
        public Authorization Authorization { get; } = new();
        public TestNavigation Navigation { get; } = new();
        public ISessionUserStateService Session => scope.ServiceProvider.GetRequiredService<ISessionUserStateService>();
        private ComponentStatePersistenceManager Persistence => scope.ServiceProvider.GetRequiredService<ComponentStatePersistenceManager>();

        public Fixture(Preload? backend = null, string userId = "1", bool interactive = false)
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Backend = backend ?? new();
            host = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.AddSingleton<IAdminPreloadService>(Backend);
                services.AddSingleton<IUserAuthorizationService>(Authorization);
                services.AddSingleton<AuthenticationStateProvider>(new Authentication(userId));
                services.AddSingleton<IJSRuntime, UnusedJs>();
                services.AddSingleton<NavigationManager>(Navigation);
            }));
            scope = host.Services.CreateAsyncScope();
            Session.CurrentUserId = userId;
            renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>()) { Interactive = interactive };
        }

        public Task BeginRenderAsync() => renderer.Dispatcher.InvokeAsync(() =>
        {
            admin = new Admin();
            foreach (var property in typeof(Admin).GetProperties(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                         .Where(property => property.IsDefined(typeof(InjectAttribute), true)))
                property.SetValue(admin, scope.ServiceProvider.GetRequiredService(property.PropertyType));
            rendered = renderer.BeginRenderingComponent(admin, ParameterView.Empty);
        });
        public async Task RenderAsync() { await BeginRenderAsync(); await WaitForRenderAsync(); }
        public Task WaitForRenderAsync() => rendered.QuiescenceTask;
        public void SetInteractive() => renderer.Interactive = true;
        public T ReadField<T>(string name) => (T)typeof(Admin).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(admin)!;
        public void SetField(string name, object value) => typeof(Admin).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(admin, value);
        public Task InvokeAsync(string? method = null) => renderer.Dispatcher.InvokeAsync(() =>
            ((IHandleEvent)admin).HandleEventAsync(new EventCallbackWorkItem((Func<Task>)(() => method is null
                ? Task.CompletedTask
                : (Task)typeof(Admin).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(admin, null)!)), null));
        public Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(() => WebUtility.HtmlDecode(rendered.ToHtmlString()));
        public async Task<StateStore> PersistAsync()
        {
            var store = new StateStore();
            await renderer.Dispatcher.InvokeAsync(() => Persistence.PersistStateAsync(store, renderer));
            return store;
        }
        public async ValueTask DisposeAsync()
        {
            await renderer.DisposeAsync();
            await scope.DisposeAsync();
            await host.DisposeAsync();
            await root.DisposeAsync();
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private sealed class ReadinessHtmlRenderer(IServiceProvider services, ILoggerFactory loggerFactory) : StaticHtmlRenderer(services, loggerFactory)
    {
        public bool Interactive { get; set; }
        protected override RendererInfo RendererInfo => new("AdminTest", Interactive);
    }

    private sealed class StateStore : IPersistentComponentStateStore
    {
        public Dictionary<string, byte[]> State { get; private set; } = [];
        public Task<IDictionary<string, byte[]>> GetPersistedStateAsync() => Task.FromResult<IDictionary<string, byte[]>>(new Dictionary<string, byte[]>(State));
        public Task PersistStateAsync(IReadOnlyDictionary<string, byte[]> state) { State = new(state); return Task.CompletedTask; }
        public bool SupportsRenderMode(IComponentRenderMode renderMode) => renderMode is InteractiveServerRenderMode;
    }

    private sealed class Preload : IAdminPreloadService
    {
        private int accountCalls;
        private int staffCalls;
        private int subAccountCalls;
        public int ExtraAccounts { get; set; }
        public int AccountCalls => Volatile.Read(ref accountCalls);
        public int StaffCalls => Volatile.Read(ref staffCalls);
        public int SubAccountCalls => Volatile.Read(ref subAccountCalls);
        public string AccountName { get; set; } = "Primary A";
        public string? Failure { get; set; }
        public Task<IReadOnlyList<Account>> GetAccountsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref accountCalls);
            if (Failure == "accounts") return Task.FromException<IReadOnlyList<Account>>(new InvalidOperationException("Account read failed."));
            IReadOnlyList<Account> accounts = new[] { new Account { AccountId = 1, Fund = AccountName }, new Account { AccountId = 2, AccountKind = "Intern", Fund = "Intern configuration", DisplayName = "Example Intern", InternSourceId = "opaque-Intern-ID" } }
                .Concat(Enumerable.Range(0, ExtraAccounts).Select(i => new Account { AccountId = i + 10, Fund = $"Synthetic account {i}", AccountingClass = $"Synthetic class {i}", AccountNumber = $"{i:D6}" }))
                .ToArray();
            return Task.FromResult(accounts);
        }
        public Task<IReadOnlyList<AdminUserDto>> GetStaffAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref staffCalls);
            return Failure == "staff" ? Task.FromException<IReadOnlyList<AdminUserDto>>(new InvalidOperationException("Staff read failed."))
                : Task.FromResult<IReadOnlyList<AdminUserDto>>([new() { Id = 3, Name = "Example staff", Email = "example@example.org", AuthLevel = "User" }]);
        }
        public Task<IReadOnlyList<SubAccount>> GetSubAccountsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref subAccountCalls);
            return Failure == "subaccounts" ? Task.FromException<IReadOnlyList<SubAccount>>(new InvalidOperationException("Subaccount read failed."))
                : Task.FromResult<IReadOnlyList<SubAccount>>([new() { Id = 4, AccountId = 1, SubFund = "Secondary A", Kind = "Separate" }]);
        }
        public Task<AdminPreloadState> PreloadAsync(string userId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No full Admin/financial preload is expected.");
        public Task<IReadOnlyList<AdminAccountOverviewDto>> GetAccountOverviewAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("Overview must remain demand-driven.");
        public void Invalidate() => throw new InvalidOperationException("Initialization must not invalidate shared caches.");
    }

    private sealed class Authorization : IUserAuthorizationService
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public int UserId { get; set; } = 1;
        public bool IsAdmin { get; set; } = true;
        public bool Fail { get; set; }
        public TaskCompletionSource? Pending { get; set; }
        public async Task<UserAuthorizationResult> ValidateUserAsync(string userIdentifier)
        {
            Interlocked.Increment(ref calls);
            if (Pending is not null) await Pending.Task;
            if (Fail) throw new InvalidOperationException("Authorization database unavailable.");
            return new(true, true, IsAdmin, false, UserId, string.Empty);
        }
        public Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, int accountId) => throw new InvalidOperationException("No account is selected initially.");
        public Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, string accountFund) => throw new InvalidOperationException("No account is selected initially.");
    }

    private sealed class Authentication(string userId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
            new ClaimsIdentity([new Claim("UserId", userId), new Claim(ClaimTypes.Role, "Admin")], "test"))));
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://localhost/", "https://localhost/admin");
        protected override void NavigateToCore(string uri, bool forceLoad) => Uri = ToAbsoluteUri(uri).ToString();
    }

    private sealed class UnusedJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new InvalidOperationException("Prerendering must not invoke JavaScript.");
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<T>(identifier, args);
    }
}