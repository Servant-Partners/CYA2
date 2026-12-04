using System.Security.Claims;
using System.Collections.Concurrent;
using Cya2.Application.Interfaces;

namespace cya2.Services;

public sealed class BrowserSessionStore(
    TimeProvider clock,
    IUserSelectionService accounts,
    IUserDateRangeSelectionService dates) : BackgroundService
{
    public const string SessionIdClaim = "cya2.session.id";
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan WarningDuration = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<string, Session> sessions = new(StringComparer.Ordinal);

    public string Start(string userId, DateTimeOffset absoluteExpiry)
    {
        var id = Guid.NewGuid().ToString("N");
        var now = clock.GetUtcNow();
        if (absoluteExpiry <= now) throw new ArgumentOutOfRangeException(nameof(absoluteExpiry));
        sessions[id] = new Session(userId, now, absoluteExpiry);
        return id;
    }

    public SessionSnapshot Check(ClaimsPrincipal principal, bool recordActivity = false)
    {
        var now = clock.GetUtcNow();
        var id = principal.FindFirstValue(SessionIdClaim);
        if (principal.Identity?.IsAuthenticated != true || string.IsNullOrEmpty(id) ||
            !sessions.TryGetValue(id, out var session) ||
            !string.Equals(session.UserId, principal.FindFirstValue("UserId"), StringComparison.Ordinal))
            return new(SessionValidationResult.Revoked, now, now);

        lock (session)
        {
            Expire(session, now);
            if (session.Ended is null && recordActivity) session.LastActivity = now;

            return new(session.Ended ?? SessionValidationResult.Valid,
                session.LastActivity + IdleTimeout, session.AbsoluteExpiry);
        }
    }

    public void Revoke(ClaimsPrincipal principal)
    {
        var id = principal.FindFirstValue(SessionIdClaim);
        if (id is null || !sessions.TryGetValue(id, out var session) ||
            !string.Equals(session.UserId, principal.FindFirstValue("UserId"), StringComparison.Ordinal)) return;
        lock (session)
        {
            if (session.Ended is null) End(session, SessionValidationResult.Revoked);
        }
    }

    public static string EndReason(SessionValidationResult result) => result switch
    {
        SessionValidationResult.IdleExpired => "idle",
        SessionValidationResult.Expired => "expired",
        _ => "revoked"
    };

    private void End(Session session, SessionValidationResult result)
    {
        session.Ended = result;
        accounts.RemoveSelectedAccount(session.UserId);
        dates.RemoveDateRange(session.UserId);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var now = clock.GetUtcNow();
                foreach (var (id, session) in sessions)
                {
                    lock (session) Expire(session, now);
                    if (now >= session.AbsoluteExpiry + IdleTimeout) sessions.TryRemove(id, out _);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void Expire(Session session, DateTimeOffset now)
    {
        if (session.Ended is not null) return;
        if (now >= session.AbsoluteExpiry) End(session, SessionValidationResult.Expired);
        else if (now >= session.LastActivity + IdleTimeout) End(session, SessionValidationResult.IdleExpired);
    }

    private sealed class Session(string userId, DateTimeOffset lastActivity, DateTimeOffset absoluteExpiry)
    {
        public string UserId { get; } = userId;
        public DateTimeOffset LastActivity { get; set; } = lastActivity;
        public DateTimeOffset AbsoluteExpiry { get; } = absoluteExpiry;
        public SessionValidationResult? Ended { get; set; }
    }
}

public sealed record SessionSnapshot(
    SessionValidationResult Result, DateTimeOffset IdleExpiresAt, DateTimeOffset AbsoluteExpiresAt);