using Cya2.Core.ValueObjects;

namespace Cya2.Application.Interfaces;

public interface IUserOverflowWarmupService
{
    /// <summary>Warms out-of-window facts for an already-authorized account without changing shared cache coverage.</summary>
    Task WarmAsync(UserAccountContextAccount account, string userId, DateRange range, CancellationToken cancellationToken = default);
}