using Cya2.Infrastructure.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cya2.Web.Tests;

public sealed class MemoryUserSelectionServiceTests
{
    [Fact]
    public void Selection_IsSharedAcrossServiceInstancesButIsolatedByUser()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var firstPage = CreateService(cache);
        var nextPage = CreateService(cache);

        firstPage.SetSelectedAccount("admin-42", "FUND-A");
        firstPage.SetSelectedAccount("user-7", "FUND-B");

        Assert.True(nextPage.TryGetSelectedAccount("admin-42", out var adminSelection));
        Assert.Equal("FUND-A", adminSelection);
        Assert.True(nextPage.TryGetSelectedAccount("user-7", out var userSelection));
        Assert.Equal("FUND-B", userSelection);
        Assert.False(nextPage.TryGetSelectedAccount("unknown", out var unknownSelection));
        Assert.Equal(string.Empty, unknownSelection);

        nextPage.SetSelectedAccount("admin-42", "FUND-C");
        Assert.True(firstPage.TryGetSelectedAccount("admin-42", out var changedSelection));
        Assert.Equal("FUND-C", changedSelection);

        nextPage.RemoveSelectedAccount("admin-42");
        Assert.False(firstPage.TryGetSelectedAccount("admin-42", out var removedSelection));
        Assert.Equal(string.Empty, removedSelection);
        Assert.True(firstPage.TryGetSelectedAccount("user-7", out var unaffectedSelection));
        Assert.Equal("FUND-B", unaffectedSelection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Selection_ExpiresAtDefaultOrExplicitTtl(bool explicitTtl)
    {
        var clock = new TestClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        var service = CreateService(cache);
        var ttl = explicitTtl ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(24);

        service.SetSelectedAccount("user-7", "FUND-A", explicitTtl ? ttl : null);
        clock.UtcNow += ttl - TimeSpan.FromTicks(1);

        Assert.True(service.TryGetSelectedAccount("user-7", out var selection));
        Assert.Equal("FUND-A", selection);

        clock.UtcNow += TimeSpan.FromTicks(1);
        Assert.False(service.TryGetSelectedAccount("user-7", out var expiredSelection));
        Assert.Equal(string.Empty, expiredSelection);
    }

    private static MemoryUserSelectionService CreateService(IMemoryCache cache)
        => new(cache, NullLogger<MemoryUserSelectionService>.Instance);

    private sealed class TestClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);
    }
}