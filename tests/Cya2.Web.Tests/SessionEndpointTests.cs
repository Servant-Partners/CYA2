using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Cya2.Core.Entities;
using Cya2.Core.Interfaces;
using cya2.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cya2.Web.Tests;

public sealed class SessionEndpointTests
{
    [Fact]
    public async Task PollingDoesNotRenew_ExpiredCookieCannotReadOrRecordActivity()
    {
        using var root = new WebAuthorizationTestHost();
        var clock = new TestSessionClock(DateTimeOffset.UtcNow);
        using var host = CreateHost(root, clock);
        using var client = CreateClient(host);
        AddCookie(host, client, clock);
        var first = await Status(client);
        clock.Advance(TimeSpan.FromMinutes(14));
        var warning = await Status(client);
        Assert.Equal(900000, first.Remaining);
        Assert.Equal(60000, warning.Remaining);
        clock.Advance(TimeSpan.FromMinutes(1));

        using var expired = await client.GetAsync("/api/session");
        using var activity = await SendActivity(client, first.Token);

        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.Equal("idle", Assert.Single(expired.Headers.GetValues("X-Cya2-Session-End")));
        Assert.Null(expired.Headers.Location);
        Assert.Equal(HttpStatusCode.Unauthorized, activity.StatusCode);
        Assert.Contains(expired.Headers.GetValues("Set-Cookie"), cookie => cookie.StartsWith("cya2.auth=;", StringComparison.Ordinal));
        using var page = await client.GetAsync("/donors");
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.Equal("/logged-out?reason=idle", page.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task ActivityRequiresAntiforgery_AndRenewsAllTabsButNotOtherDevices()
    {
        using var root = new WebAuthorizationTestHost();
        var clock = new TestSessionClock(DateTimeOffset.UtcNow);
        using var host = CreateHost(root, clock);
        using var firstTab = CreateClient(host);
        using var otherDevice = CreateClient(host);
        var cookie = AddCookie(host, firstTab, clock);
        AddCookie(host, otherDevice, clock);
        var status = await Status(firstTab);
        clock.Advance(TimeSpan.FromMinutes(14));
        using var missingToken = await SendActivity(firstTab, null);
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
        Assert.Equal(60000, (await Status(firstTab)).Remaining);
        using var activity = await SendActivity(firstTab, status.Token);
        Assert.Equal(HttpStatusCode.OK, activity.StatusCode);
        Assert.True(activity.Headers.CacheControl?.NoStore);
        Assert.True(activity.Headers.CacheControl?.NoCache);
        Assert.Contains(activity.Headers.Pragma, directive => directive.Name == "no-cache");
        clock.Advance(TimeSpan.FromMinutes(1));
        using var secondTab = CreateClient(host);
        secondTab.DefaultRequestHeaders.Add("Cookie", cookie);

        Assert.Equal(840000, (await Status(secondTab)).Remaining);
        using var expiredOtherDevice = await otherDevice.GetAsync("/api/session");
        Assert.Equal(HttpStatusCode.Unauthorized, expiredOtherDevice.StatusCode);
    }

    [Fact]
    public async Task LogoutRevokesCopiedCookie_AndDoesNotRedirectToGoogle()
    {
        using var root = new WebAuthorizationTestHost();
        var clock = new TestSessionClock(DateTimeOffset.UtcNow);
        using var host = CreateHost(root, clock);
        using var first = CreateClient(host);
        using var copied = CreateClient(host);
        var cookie = AddCookie(host, first, clock);
        copied.DefaultRequestHeaders.Add("Cookie", cookie);
        using var logout = await first.GetAsync("/logout?reason=idle");
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal("/logged-out?reason=idle", logout.Headers.Location?.OriginalString);

        using var blocked = await copied.GetAsync("/api/session");
        Assert.Equal(HttpStatusCode.Unauthorized, blocked.StatusCode);
        Assert.Null(blocked.Headers.Location);
        using var anonymous = CreateClient(host);
        using var repeatLogout = await anonymous.GetAsync("/logout?reason=idle");
        Assert.Equal("/logged-out?reason=idle", repeatLogout.Headers.Location?.OriginalString);
    }

    private static WebApplicationFactory<Program> CreateHost(WebAuthorizationTestHost root, TestSessionClock clock) =>
        root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
            services.RemoveAll<IUserRepository>();
            services.AddSingleton<IUserRepository, TestUsers>();
            services.Configure<AuthenticationOptions>(options =>
            {
                options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            });
            services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme,
                options => options.TimeProvider = clock);
        }));

    private static HttpClient CreateClient(WebApplicationFactory<Program> host) => host.CreateClient(new()
    {
        AllowAutoRedirect = false,
        BaseAddress = new Uri("https://localhost")
    });

    private static string AddCookie(WebApplicationFactory<Program> host, HttpClient client, TestSessionClock clock)
    {
        var scheme = CookieAuthenticationDefaults.AuthenticationScheme;
        var expiry = clock.Now.AddHours(4);
        var session = host.Services.GetRequiredService<BrowserSessionStore>().Start("7", expiry);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "7"), new Claim("UserId", "7"), new Claim("AuthLevel", "User"),
            new Claim(SessionValidationService.ExpiresClaim, expiry.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
            new Claim(BrowserSessionStore.SessionIdClaim, session)
        ], scheme));
        var options = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(scheme);
        var ticket = new AuthenticationTicket(principal, new AuthenticationProperties { IssuedUtc = clock.Now, ExpiresUtc = expiry }, scheme);
        var cookie = $"{options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}";
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        return cookie;
    }

    private static async Task<(double Remaining, string Token)> Status(HttpClient client)
    {
        using var response = await client.GetAsync("/api/session");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.Contains(response.Headers.Pragma, directive => directive.Name == "no-cache");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (json.RootElement.GetProperty("idleRemainingMilliseconds").GetDouble(),
            json.RootElement.GetProperty("requestToken").GetString()!);
    }

    private static Task<HttpResponseMessage> SendActivity(HttpClient client, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/session/activity");
        if (token is not null) request.Headers.Add("RequestVerificationToken", token);
        return client.SendAsync(request);
    }

    private sealed class TestUsers : IUserRepository
    {
        public Task<User?> GetByIdAsync(int id) => Task.FromResult<User?>(id == 7 ? new User { Id = 7, AuthLevel = "User" } : null);
        public Task<User?> GetByEmailAsync(string email) => throw new NotImplementedException();
        public Task<User?> GetByExternalIdAsync(string externalId) => throw new NotImplementedException();
        public Task<List<User>> GetActiveUsersAsync() => throw new NotImplementedException();
        public Task<bool> ExistsAsync(string email) => throw new NotImplementedException();
        public Task<List<User>> GetAllAsync() => throw new NotImplementedException();
        public Task<User> AddAsync(User entity) => throw new NotImplementedException();
        public Task<User> UpdateAsync(User entity) => throw new NotImplementedException();
        public Task DeleteAsync(int id) => throw new NotImplementedException();
        public Task<bool> ExistsAsync(int id) => throw new NotImplementedException();
    }
}