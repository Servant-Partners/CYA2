using Cya2.Core.Entities;

namespace Cya2.Application.DTOs;

public sealed class DonorPageDataDto
{
    public List<AccountOptionDto> UserAccounts { get; set; } = [];
    public string SelectedAccount { get; set; } = string.Empty;
    public bool CanSearchAccounts { get; set; }
    public List<SubAccount> SubAccounts { get; set; } = [];
    public List<DonorSummaryDto> Donors { get; set; } = [];
}