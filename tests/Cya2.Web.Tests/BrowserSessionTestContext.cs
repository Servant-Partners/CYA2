using System.Globalization;
using System.Security.Claims;
using Cya2.Infrastructure.Services;
using cya2.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cya2.Web.Tests;

internal sealed class BrowserSessionTestContext : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions());
    public TestSessionClock Clock { get; }
    public MemoryUserSelectionService Accounts { get; }
    public MemoryUserDateRangeSelectionService Dates { get; }
    public BrowserSessionStore Store { get; }

    public BrowserSessionTestContext(DateTimeOffset? now = null)
    {
        Clock = new TestSessionClock(now ?? DateTimeOffset.UtcNow);
        Accounts = new(cache, NullLogger<MemoryUserSelectionService>.Instance);
        Dates = new(cache, NullLogger<MemoryUserDateRangeSelectionService>.Instance);
        Store = new(Clock, Accounts, Dates);
    }

    public ClaimsPrincipal Principal(string role = "User", DateTimeOffset? expires = null, string userId = "7")
    {
        var expiry = expires ?? Clock.GetUtcNow().AddHours(4);
        // Expired-ticket tests still need a session that was valid when issued.
        var sessionId = Store.Start(userId, expiry > Clock.GetUtcNow() ? expiry : Clock.GetUtcNow().AddHours(4));
        return new(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, userId),
            new Claim("UserId", userId),
            new Claim("AuthLevel", role),
            new Claim(SessionValidationService.ExpiresClaim, expiry.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
            new Claim(BrowserSessionStore.SessionIdClaim, sessionId)
        ], "Cookies"));
    }

    public void Dispose()
    {
        Store.Dispose();
        cache.Dispose();
    }
}

internal sealed class TestSessionClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan interval) => Now += interval;
}