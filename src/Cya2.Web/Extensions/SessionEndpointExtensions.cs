using cya2.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;

namespace cya2.Extensions;

public static class SessionEndpointExtensions
{
    public static IEndpointRouteBuilder MapSessionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var cookie = new AuthorizeAttribute { AuthenticationSchemes = CookieAuthenticationDefaults.AuthenticationScheme };

        endpoints.MapGet("/api/session", (HttpContext context, BrowserSessionStore sessions,
            TimeProvider clock, IAntiforgery antiforgery) =>
        {
            context.Response.Headers.CacheControl = "no-cache, no-store";
            context.Response.Headers.Pragma = "no-cache";
            return Snapshot(context, sessions.Check(context.User), clock, antiforgery);
        }).RequireAuthorization(cookie).RequireRateLimiting("ApiPolicy");

        endpoints.MapPost("/api/session/activity", async (HttpContext context, BrowserSessionStore sessions,
            TimeProvider clock, IAntiforgery antiforgery, ILogger<BrowserSessionStore> logger) =>
        {
            context.Response.Headers.CacheControl = "no-cache, no-store";
            context.Response.Headers.Pragma = "no-cache";
            try
            {
                await antiforgery.ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException)
            {
                logger.LogWarning("Session activity rejected because antiforgery validation failed.");
                return Results.BadRequest();
            }

            return Snapshot(context, sessions.Check(context.User, recordActivity: true), clock, antiforgery);
        }).RequireAuthorization(cookie).RequireRateLimiting("ApiPolicy");

        endpoints.MapGet("/logout", async (HttpContext context, BrowserSessionStore sessions) =>
        {
            sessions.Revoke(context.User);
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            context.Response.Headers.CacheControl = "no-store";
            var returnUrl = context.Request.Query["returnUrl"].ToString();
            if (!RedirectHttpResult.IsLocalUrl(returnUrl))
            {
                var reason = context.Request.Query["reason"].ToString();
                returnUrl = reason is "idle" or "expired" or "revoked"
                    ? $"/logged-out?reason={reason}" : "/logged-out";
            }

            return Results.LocalRedirect(returnUrl);
        }).AllowAnonymous().RequireRateLimiting("AuthPolicy");

        return endpoints;
    }

    private static IResult Snapshot(HttpContext context, SessionSnapshot session, TimeProvider clock, IAntiforgery antiforgery)
    {
        if (session.Result != SessionValidationResult.Valid)
        {
            context.Response.Headers["X-Cya2-Session-End"] = BrowserSessionStore.EndReason(session.Result);
            return Results.Unauthorized();
        }

        var now = clock.GetUtcNow();
        return Results.Ok(new
        {
            idleRemainingMilliseconds = Math.Max(0, (session.IdleExpiresAt - now).TotalMilliseconds),
            absoluteRemainingMilliseconds = Math.Max(0, (session.AbsoluteExpiresAt - now).TotalMilliseconds),
            warningMilliseconds = BrowserSessionStore.WarningDuration.TotalMilliseconds,
            requestToken = antiforgery.GetAndStoreTokens(context).RequestToken
        });
    }
}