using Cya2.Application.DTOs;

namespace Cya2.Application.Interfaces;

public interface IAccountAccessListingService
{
    /// <summary>Lists explicitly assigned users, excluding Admin and Viewer users with global access.</summary>
    Task<IReadOnlyList<AccountAccessUserDto>> GetUsersWithAccessAsync(int accountId, CancellationToken cancellationToken = default);
}
