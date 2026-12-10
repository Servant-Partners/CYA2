using Cya2.Application.Interfaces;
using Cya2.Core.Interfaces;
using Cya2.Core.Utilities;
using Microsoft.Extensions.Logging;
using Cya2.Application.Diagnostics;

namespace Cya2.Application.Services;

public sealed class UserAuthorizationService : IUserAuthorizationService
{
    private readonly IUserRepository _userRepository;
    private readonly IUserAccountAccessRepository _userAccountAccessRepository;
    private readonly ILogger<UserAuthorizationService> _logger;

    public UserAuthorizationService(
        IUserRepository userRepository,
        IUserAccountAccessRepository userAccountAccessRepository,
        ILogger<UserAuthorizationService> logger)
    {
        _userRepository = userRepository;
        _userAccountAccessRepository = userAccountAccessRepository;
        _logger = logger;
    }

    public async Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, string accountFund)
    {
        using var timing = new LoadTiming(_logger, "Authorization.AccountSelection");
        var user = await ValidateUserAsync(userIdentifier);
        timing.Mark("user-validation-response");
        if (!user.IsAuthorized || string.IsNullOrWhiteSpace(accountFund))
        {
            return user with { IsAuthorized = false, Reason = "User or account is invalid." };
        }

        if (user.CanAccessAllAccounts)
        {
            timing.Mark("all-account-access");
            return user;
        }

        var account = await _userAccountAccessRepository.GetUserAccountsAsync(user.UserId);
        timing.Mark("membership-query-response");
        return account.Any(a => a.AccountKind == "Intern"
                ? string.Equals(a.InternSourceId, accountFund, StringComparison.Ordinal) || string.Equals(a.Fund, accountFund, StringComparison.Ordinal)
                : string.Equals(a.Fund, accountFund, StringComparison.OrdinalIgnoreCase))
            ? user
            : user with { IsAuthorized = false, Reason = "User is not assigned to this account." };
    }

    public async Task<UserAuthorizationResult> ValidateUserAsync(string userIdentifier)
    {
        using var timing = new LoadTiming(_logger, "Authorization.User");
        var user = await ResolveUserAsync(userIdentifier);
        timing.Mark(user is null ? "user-missing" : "user-resolved");
        if (user is null)
        {
            return UserAuthorizationResult.Denied("User does not exist.");
        }

        var isAdmin = user.IsAdmin();
        var isViewer = user.IsViewer();
        return new UserAuthorizationResult(true, true, isAdmin, isViewer, user.Id, string.Empty);
    }

    public async Task<UserAuthorizationResult> ValidateAccountAccessAsync(string userIdentifier, int accountId)
    {
        using var timing = new LoadTiming(_logger, "Authorization.AccountId");
        var result = await ValidateUserAsync(userIdentifier);
        timing.Mark("user-validation-response");
        if (!result.IsAuthorized || accountId <= 0)
        {
            return result with { IsAuthorized = false, Reason = "User or account is invalid." };
        }

        if (result.CanAccessAllAccounts)
        {
            timing.Mark("all-account-access");
            return result;
        }

        var hasAccess = await _userAccountAccessRepository.HasAccessAsync(result.UserId, accountId);
        timing.Mark(hasAccess ? "membership-granted" : "membership-denied");
        return hasAccess
            ? result
            : result with { IsAuthorized = false, Reason = "User is not assigned to this account." };
    }

    private async Task<Cya2.Core.Entities.User?> ResolveUserAsync(string userIdentifier)
    {
        using var timing = new LoadTiming(_logger, "Authorization.ResolveUser");
        if (string.IsNullOrWhiteSpace(userIdentifier))
        {
            return null;
        }

        try
        {
            var normalized = userIdentifier.Trim();
            if (int.TryParse(normalized, out var userId))
            {
                var user = await _userRepository.GetByIdAsync(userId);
                timing.Mark("by-id-query-response");
                if (user is not null)
                {
                    return user;
                }
            }

            var byEmail = await _userRepository.GetByEmailAsync(normalized);
            timing.Mark("by-email-query-response");
            if (byEmail is not null)
            {
                return byEmail;
            }

            var byExternalId = await _userRepository.GetByExternalIdAsync(normalized);
            timing.Mark("by-external-id-query-response");
            return byExternalId;
        }
        catch (Exception ex)
        {
            timing.Mark("query-failed");
            _logger.LogWarning("Unable to revalidate user authorization. ExceptionType={ExceptionType}", ex.GetType().Name);
            throw;
        }
    }
}
