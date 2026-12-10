using Cya2.Application.DTOs;
using Cya2.Core.Entities;

namespace cya2.Components.Administration;

public sealed class AdminPrerenderState
{
    public const string Key = "Admin.InitialData";

    public string UserId { get; set; } = string.Empty;
    public int AuthorizedUserId { get; set; }
    public long DataVersion { get; set; }
    public List<Account> Accounts { get; set; } = [];
    public List<SubAccount> SubAccounts { get; set; } = [];
    public List<AdminUserDto> Staff { get; set; } = [];

    public bool Matches(string userId, int authorizedUserId, long dataVersion)
        => string.Equals(UserId, userId, StringComparison.Ordinal)
            && AuthorizedUserId == authorizedUserId
            && DataVersion == dataVersion;
}