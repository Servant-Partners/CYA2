using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace cya2.Services;

public sealed class SessionCircuitHandler(
    BrowserSessionStore sessions,
    AuthenticationStateProvider authentication,
    NavigationManager navigation) : CircuitHandler
{
    private ClaimsPrincipal? principal;

    public override async Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        principal = (await authentication.GetAuthenticationStateAsync()).User;
    }

    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(
        Func<CircuitInboundActivityContext, Task> next) => async context =>
    {
        if (principal?.Identity?.IsAuthenticated == true)
        {
            var result = sessions.Check(principal).Result;
            if (result != SessionValidationResult.Valid)
            {
                navigation.NavigateTo($"/logout?reason={BrowserSessionStore.EndReason(result)}", forceLoad: true);
                return;
            }
        }

        await next(context);
    };
}