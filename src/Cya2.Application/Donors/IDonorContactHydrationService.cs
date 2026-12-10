using Cya2.Core.ReadModels;

namespace Cya2.Application.Interfaces;

public interface IDonorContactHydrationService
{
    Task HydrateAsync(IEnumerable<DonationRecord> donations, CancellationToken cancellationToken = default);
}

public interface ICachedDonorContactHydrationService
{
    /// <summary>Hydrates rows only when every required donor contact projection is already cached.</summary>
    bool TryHydrate(IEnumerable<DonationRecord> donations);
}
