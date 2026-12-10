using Cya2.Application.DTOs;
using Cya2.Core.ValueObjects;

namespace Cya2.Application.Interfaces;

public interface ICachedDonorPageService
{
    Task<DonorPageDataDto?> TryGetAsync(string requestedAccount, string selectedSubAccount, DateRange? range, string userId);
}