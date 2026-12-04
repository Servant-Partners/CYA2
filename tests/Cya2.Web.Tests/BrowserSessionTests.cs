using System.Security.Claims;
using cya2.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Xunit;

namespace Cya2.Web.Tests;

public sealed class BrowserSessionTests
{
    [Theory]
    [InlineData(840000, SessionValidationResult.Valid)]
    [InlineData(899999, SessionValidationResult.Valid)]
    [InlineData(900000, SessionValidationResult.IdleExpired)]
    [InlineData(900001, SessionValidationResult.IdleExpired)]
    public void IdleBoundary_IsEnforcedWithoutBrowserTimers(int elapsedMilliseconds, SessionValidationResult expected)
    {
        using var session = new BrowserSessionTestContext();
        var principal = session.Principal();
        session.Clock.Advance(TimeSpan.FromMilliseconds(elapsedMilliseconds));

        Assert.Equal(expected, session.Store.Check(principal).Result);
    }

    [Fact]
    public void StatusChecks_DoNotExtendIdleTime_AndLateActivityCannotReviveSession()
    {
        using var session = new BrowserSessionTestContext();
        var principal = session.Principal();
        var originalDeadline = session.Store.Check(principal).IdleExpiresAt;
        for (var minute = 1; minute < 15; minute++)
        {
            session.Clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(originalDeadline, session.Store.Check(principal).IdleExpiresAt);
        }
        session.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(SessionValidationResult.IdleExpired, session.Store.Check(principal, recordActivity: true).Result);
        Assert.Equal(originalDeadline, session.Store.Check(principal).IdleExpiresAt);
    }

    [Fact]
    public void ActivityIsSharedByTabs_ButDoesNotKeepAnotherDeviceAlive()
    {
        using var session = new BrowserSessionTestContext();
        var firstTab = session.Principal();
        var secondTab = new ClaimsPrincipal(firstTab);
        var otherDevice = session.Principal();
        session.Clock.Advance(TimeSpan.FromMinutes(14));
        var renewed = session.Store.Check(secondTab, recordActivity: true);
        session.Clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(session.Clock.Now.AddMinutes(14), renewed.IdleExpiresAt);
        Assert.Equal(SessionValidationResult.Valid, session.Store.Check(firstTab).Result);
        Assert.Equal(SessionValidationResult.IdleExpired, session.Store.Check(otherDevice).Result);
    }

    [Fact]
    public void ActivityCannotExtendAbsoluteFourHourLimit()
    {
        using var session = new BrowserSessionTestContext();
        var principal = session.Principal();
        var expires = session.Clock.Now.AddHours(4);
        for (var minute = 1; minute < 240; minute++)
        {
            session.Clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(SessionValidationResult.Valid, session.Store.Check(principal, recordActivity: true).Result);
        }
        session.Clock.Advance(TimeSpan.FromMinutes(1));

        var result = session.Store.Check(principal, recordActivity: true);
        Assert.Equal(SessionValidationResult.Expired, result.Result);
        Assert.Equal(expires, result.AbsoluteExpiresAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LogoutOrIdleExpiry_ClearsSelections_WithoutRevokingAnotherDevice(bool idle)
    {
        using var session = new BrowserSessionTestContext();
        var principal = session.Principal();
        session.Accounts.SetSelectedAccount("7", "account:123");
        session.Dates.SetDateRange("7", DateTime.Today.AddDays(-1), DateTime.Today, "Custom");
        session.Clock.Advance(TimeSpan.FromMinutes(14));
        var otherDevice = session.Principal();
        if (idle) session.Clock.Advance(TimeSpan.FromMinutes(1));
        else session.Store.Revoke(principal);

        Assert.Equal(idle ? SessionValidationResult.IdleExpired : SessionValidationResult.Revoked,
            session.Store.Check(principal).Result);
        Assert.False(session.Accounts.TryGetSelectedAccount("7", out _));
        Assert.False(session.Dates.TryGetDateRange("7", out _));
        Assert.Equal(SessionValidationResult.Valid, session.Store.Check(otherDevice).Result);
    }

    [Fact]
    public void UnregisteredOrWrongUserSession_IsRejected()
    {
        using var session = new BrowserSessionTestContext();
        var principal = session.Principal();
        using var restartedServer = new BrowserSessionTestContext();
        Assert.Equal(SessionValidationResult.Revoked, restartedServer.Store.Check(principal).Result);
        var identity = (ClaimsIdentity)principal.Identity!;
        identity.RemoveClaim(identity.FindFirst("UserId")!);
        identity.AddClaim(new Claim("UserId", "8"));
        Assert.Equal(SessionValidationResult.Revoked, session.Store.Check(principal).Result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CircuitInvocation_IsBlockedAfterIdleExpiryOrLogout(bool logout)
    {
        using var session = new BrowserSessionTestContext();
        var principal = session.Principal();
        var navigation = new TestNavigation();
        var handler = new SessionCircuitHandler(session.Store, new TestAuthentication(principal), navigation);
        await handler.OnCircuitOpenedAsync(null!, default);
        var calls = 0;
        var inbound = handler.CreateInboundActivityHandler(_ => { calls++; return Task.CompletedTask; });
        await inbound(null!);
        Assert.Equal(1, calls);
        if (logout) session.Store.Revoke(principal);
        else session.Clock.Advance(TimeSpan.FromMinutes(15));

        await inbound(null!);

        Assert.Equal(1, calls);
        Assert.Equal(logout ? "https://localhost/logout?reason=revoked" : "https://localhost/logout?reason=idle", navigation.Uri);
    }

    private sealed class TestAuthentication(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(principal));
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://localhost/", "https://localhost/donors");
        protected override void NavigateToCore(string uri, bool forceLoad) => Uri = ToAbsoluteUri(uri).ToString();
    }
}