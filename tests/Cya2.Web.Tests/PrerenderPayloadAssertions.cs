using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cya2.Web.Tests;

internal static class PrerenderPayloadAssertions
{
    public static int FitsCircuitStart(IServiceProvider services, string html, string path)
    {
        var state = Regex.Match(html, @"<!--Blazor-Server-Component-State:([^>]+)-->").Groups[1].Value;
        var markers = Regex.Matches(html, @"<!--Blazor:(\{.*?\})-->")
            .Select(match => JsonSerializer.Deserialize<JsonElement>(match.Groups[1].Value))
            .Where(marker => marker.TryGetProperty("type", out var type) && type.GetString() == "server")
            .OrderBy(marker => marker.GetProperty("sequence").GetInt32()).ToArray();
        Assert.NotEmpty(state);
        Assert.NotEmpty(markers);
        var protocol = services.GetServices<IHubProtocol>().Single(p => p.Name == "blazorpack");
        var message = protocol.GetMessageBytes(new InvocationMessage("1", "StartCircuit",
            ["https://localhost/", "https://localhost" + path, JsonSerializer.Serialize(markers), state]));
        Assert.InRange(message.Length, 1, 32 * 1024);
        return message.Length;
    }
}