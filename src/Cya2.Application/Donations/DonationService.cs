using Cya2.Application.DTOs;
using Cya2.Application.Interfaces;
using Cya2.Core.ValueObjects;
using Cya2.Core.Interfaces;
using Microsoft.Extensions.Logging;
using Cya2.Application.Diagnostics;

namespace Cya2.Application.Services;

public class DonationService : IDonationService, ICachedDonationService
{
    private readonly IUserAccountContextService _userAccountContextService;
    private readonly IAccountFactDataService _accountFactDataService;
    private readonly IDonorContactHydrationService _donorContactHydrationService;
    private readonly ILogger<DonationService> _logger;
    private readonly IUserAuthorizationService _authorizationService;
    private readonly IUserOverflowWarmupService _overflowWarmup;

    public DonationService(
        IUserAccountContextService userAccountContextService,
        IAccountFactDataService accountFactDataService,
        IDonorContactHydrationService donorContactHydrationService,
        ILogger<DonationService> logger,
        IUserAuthorizationService authorizationService,
        IUserOverflowWarmupService overflowWarmup)
    {
        _userAccountContextService = userAccountContextService;
        _accountFactDataService = accountFactDataService;
        _donorContactHydrationService = donorContactHydrationService;
        _logger = logger;
        _authorizationService = authorizationService;
        _overflowWarmup = overflowWarmup;
    }

    public async Task<DonationDataDto> GetDonationDataAsync(string accountName, string? subAccountSelection, DateRange dateRange, string userId, bool isAdminOrViewer = false, bool forceRefresh = false)
        => await LoadAsync(accountName, subAccountSelection, dateRange, userId, isAdminOrViewer, cacheOnly: false)
            ?? throw new InvalidOperationException("A normal donation read must return a result.");

    public Task<DonationDataDto?> TryGetCachedDonationDataAsync(string accountName, string? subAccountSelection, DateRange dateRange, string userId)
        => LoadAsync(accountName, subAccountSelection, dateRange, userId, false, cacheOnly: true);

    private async Task<DonationDataDto?> LoadAsync(string accountName, string? subAccountSelection, DateRange dateRange, string userId, bool isAdminOrViewer, bool cacheOnly)
    {
        using var timing = new LoadTiming(_logger, cacheOnly ? "Donations.CacheOnly" : "Donations.Data");
        var result = new DonationDataDto();
        dateRange = NormalizeDateRange(dateRange);
        var normalizedSubSelection = string.IsNullOrWhiteSpace(subAccountSelection) ? "All" : subAccountSelection;

        try
        {
            var authorization = await _authorizationService.ValidateUserAsync(userId);
            timing.Mark(authorization.IsAuthorized ? "user-authorized" : "user-denied");
            if (!authorization.IsAuthorized)
                return cacheOnly ? null : result;

            UserAccountContext? context;
            if (cacheOnly)
            {
                if (_userAccountContextService is not ICachedUserAccountContextService cachedContext
                    || !cachedContext.TryGetContext(userId, authorization, out var currentContext))
                {
                    timing.Mark("context-cache-miss");
                    return null;
                }
                context = currentContext;
            }
            else context = await _userAccountContextService.GetContextAsync(userId, isAdminOrViewer);
            timing.Mark("context-response");
            if (context == null || (!context.IsIntern && (context.Accounts == null || context.Accounts.Count == 0)))
            {
                _logger.LogWarning("Donation context unavailable (isAdminOrViewer={IsAdminOrViewer})", isAdminOrViewer);
                return cacheOnly ? null : result;
            }

            if (!cacheOnly && !context.IsIntern && !string.IsNullOrWhiteSpace(accountName))
            {
                authorization = await _authorizationService.ValidateAccountAccessAsync(userId, accountName);
                timing.Mark("account-authorization-response");
                if (!authorization.IsAuthorized)
                    return result;
            }

            result.IsInternUser = context.IsIntern;
            result.CanSearchAccounts = context.IsAdminOrViewer;

            // Map available accounts
            result.UserAccounts = (context.Accounts ?? new List<UserAccountContextAccount>()).Select(a => new AccountOptionDto
            {
                AccountId = a.AccountId,
                Fund = a.Fund,
                InternName = context.IsIntern ? context.InternName : a.InternName,
                DisplayName = string.IsNullOrWhiteSpace(a.InternName) ? a.DisplayName : a.DisplayName + " (Intern)",
                AccountingClass = a.AccountingClass,
                AccountNumber = a.AccountNumber,
                Overhead = a.Overhead
            }).GroupBy(a => a.AccountId)
              .Select(group => group.First())
              .ToList();

            // Resolve selected account preference using context helper
            // Use InternName as the selection identity for intern users instead of the shared fund identity.
            var selected = context.IsIntern
                ? new UserAccountContextAccount { InternName = context.InternName }
                : _userAccountContextService.ResolveSelectedAccount(context, string.IsNullOrWhiteSpace(accountName) ? null : accountName);
            if (cacheOnly)
            {
                if (selected is null || (!string.IsNullOrWhiteSpace(accountName)
                    && !string.Equals(accountName, string.IsNullOrWhiteSpace(selected.InternName) ? selected.Fund : selected.InternName,
                        string.IsNullOrWhiteSpace(selected.InternName) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))) return null;
                var access = await _authorizationService.ValidateAccountAccessAsync(userId, selected.AccountId);
                timing.Mark("account-authorization-response");
                if (!access.IsAuthorized || access.UserId != authorization.UserId
                    || access.CanAccessAllAccounts != authorization.CanAccessAllAccounts) return null;
            }
            if (selected != null)
            {
                result.SelectedAccount = string.IsNullOrWhiteSpace(selected.InternName) ? selected.Fund : selected.InternName;
            }
            else if (!string.IsNullOrWhiteSpace(accountName) && result.UserAccounts.Any(u => string.Equals(u.SelectionKey, accountName, StringComparison.OrdinalIgnoreCase)))
            {
                result.SelectedAccount = accountName;
            }
            else
            {
                // fallback to first available account for UI only
                result.SelectedAccount = result.UserAccounts.FirstOrDefault()?.SelectionKey ?? string.Empty;
            }

            result.SelectedSubAccount = normalizedSubSelection;
            var selectedIsInternAccount = context.IsIntern || !string.IsNullOrWhiteSpace(selected?.InternName);
            var selectedData = new DonationCalculationData();
            if (selected is not null)
            {
                if (cacheOnly)
                {
                    if (_accountFactDataService is not ICachedAccountFactDataService cachedFacts
                        || !cachedFacts.TryGetDonationData(selected, userId, dateRange.StartDate, dateRange.EndDate, out selectedData))
                    {
                        timing.Mark("fact-cache-miss");
                        return null;
                    }
                }
                else
                {
                    var dataTask = _accountFactDataService.GetDonationDataAsync(
                        selected,
                        userId,
                        dateRange.StartDate,
                        dateRange.EndDate);
                    await Task.WhenAll(dataTask, _overflowWarmup.WarmAsync(selected, userId, dateRange));
                    selectedData = await dataTask;
                }
            }
            timing.Mark("facts-and-prefetch-response");
            // Build sub-account options for the selected account when Separate sub-accounts exist.
            var separateSubAccounts = new List<Cya2.Core.Entities.SubAccount>();
            var mergedSubAccounts = new List<Cya2.Core.Entities.SubAccount>();
            if (selected != null && !selectedIsInternAccount)
            {
                var allSubAccounts = selectedData.SubAccounts;
                separateSubAccounts = allSubAccounts
                    .Where(sa => string.Equals(sa.Kind, "Separate", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(sa.SubFund))
                    .ToList();
                mergedSubAccounts = allSubAccounts
                    .Where(sa => string.Equals(sa.Kind, "Merged", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(sa.SubFund))
                    .ToList();

                // _logger.LogInformation(
                //     "Donation subaccounts loaded: accountId={AccountId}, fund={Fund}, total={Total}, separate={Separate}, merged={Merged}, kinds={Kinds}, separateFunds={SeparateFunds}, mergedFunds={MergedFunds}",
                //     selected.AccountId,
                //     selected.Fund,
                //     allSubAccounts.Count,
                //     separateSubAccounts.Count,
                //     mergedSubAccounts.Count,
                //     string.Join("|", allSubAccounts.Select(sa => sa.Kind?.Trim() ?? string.Empty).Distinct(StringComparer.OrdinalIgnoreCase)),
                //     string.Join("|", separateSubAccounts.Select(sa => sa.SubFund)),
                //     string.Join("|", mergedSubAccounts.Select(sa => sa.SubFund)));

                result.ShowSubAccountDropdown = separateSubAccounts.Any();
                // _logger.LogInformation(
                //     "Donation subaccount UI scope: accountId={AccountId}, showDropdown={ShowDropdown}, selectedSubAccount={SelectedSubAccount}",
                //     selected.AccountId,
                //     result.ShowSubAccountDropdown,
                //     result.SelectedSubAccount);
                result.SubAccountOptions = new List<SubAccountOptionDto>();

                if (result.ShowSubAccountDropdown)
                {
                    result.SubAccountOptions.Add(new SubAccountOptionDto { Value = "All", DisplayText = "All", IsAll = true });
                    result.SubAccountOptions.Add(new SubAccountOptionDto
                    {
                        Value = "Primary",
                        DisplayText = selected.Fund,
                        IsPrimary = true,
                        SubFund = selected.Fund
                    });

                    foreach (var sa in separateSubAccounts)
                    {
                        result.SubAccountOptions.Add(new SubAccountOptionDto
                        {
                            Value = $"Sub_{sa.Id}",
                            DisplayText = sa.SubFund,
                            SubAccountId = sa.Id,
                            SubFund = sa.SubFund
                        });
                    }

                    // If caller passed an invalid sub selection, normalize to All.
                    if (!result.SubAccountOptions.Any(o => string.Equals(o.Value, result.SelectedSubAccount, StringComparison.OrdinalIgnoreCase)))
                    {
                        result.SelectedSubAccount = "All";
                    }
                }
                else
                {
                    result.SelectedSubAccount = "All";
                    result.SubAccountOptions = new List<SubAccountOptionDto>();
                }
            }
            else
            {
                result.ShowSubAccountDropdown = false;
                result.SubAccountOptions = new List<SubAccountOptionDto>();
                result.SelectedSubAccount = "All";
            }

            var selectedFunds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (selected != null && !selectedIsInternAccount)
            {
                if (string.Equals(result.SelectedSubAccount, "All", StringComparison.OrdinalIgnoreCase))
                {
                    selectedFunds.Add(selected.Fund);
                    selectedFunds.UnionWith(mergedSubAccounts.Select(sa => sa.SubFund));
                    selectedFunds.UnionWith(separateSubAccounts.Select(sa => sa.SubFund));
                }
                else if (string.Equals(result.SelectedSubAccount, "Primary", StringComparison.OrdinalIgnoreCase))
                {
                    selectedFunds.Add(selected.Fund);
                    selectedFunds.UnionWith(mergedSubAccounts.Select(sa => sa.SubFund));
                }
                else if (result.SelectedSubAccount.StartsWith("Sub_", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(result.SelectedSubAccount[4..], out var subAccountId))
                {
                    var subAccount = separateSubAccounts.FirstOrDefault(sa => sa.Id == subAccountId);
                    if (subAccount != null)
                    {
                        selectedFunds.Add(subAccount.SubFund);
                    }
                }
            }

            var donationRecords = selectedData.Donations
                .Where(record => selectedIsInternAccount || selectedFunds.Contains(record.Fund))
                .ToList();

            if (cacheOnly)
            {
                if (_donorContactHydrationService is not ICachedDonorContactHydrationService cachedContacts
                    || !cachedContacts.TryHydrate(donationRecords))
                {
                    timing.Mark("contact-cache-miss");
                    return null;
                }
            }
            else await _donorContactHydrationService.HydrateAsync(donationRecords);
            timing.Mark("contacts-response");

            result.DonorContacts = donationRecords
                .Where(record => record.DonorId > 0)
                .GroupBy(record => record.DonorId)
                .ToDictionary(
                    group => group.Key,
                    group => new DonorContactDto
                    {
                        Email = JoinContactValues(group.Select(record => record.Email)),
                        PhoneFixed = JoinContactValues(group.Select(record => record.PhoneFixed)),
                        PhoneMobile = JoinContactValues(group.Select(record => record.PhoneMobile)),
                        Address = group
                            .OrderByDescending(record => record.Date)
                            .Select(record => record.Address)
                            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty,
                        City = JoinContactValues(group.Select(record => record.City)),
                        State = JoinContactValues(group.Select(record => record.State)),
                        PostalCode = JoinContactValues(group.Select(record => record.PostalCode)),
                        Country = JoinContactValues(group.Select(record => record.Country))
                    });

            // Map DonationRecord -> DonationRowDto (application DTO)
            result.Donations = donationRecords.Select(r => new DonationRowDto
            {
                Date = r.Date,
                Account = selectedIsInternAccount ? selected?.DisplayName ?? string.Empty : r.Fund,
                DonorId = r.DonorId,
                Donor = ResolveDonorDisplayName(r),
                Amount = r.Amount,
                TransactionType = r.PaymentMethod ?? string.Empty,
                Frequency = GetFrequencyLabel(r.Frequency),
                SoftCreditName = r.SoftCreditName ?? string.Empty,
                IsAnonymous = r.IsAnonymous
            }).ToList();

            // Populate fund name lists for selection / raw funds
            result.FundNamesForSelection = donationRecords.Select(r => r.Fund).Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            result.RawDonationFunds = donationRecords.Select(r => r.Fund).Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            result.CachedStartDate = dateRange.StartDate;
            result.CachedEndDate = dateRange.EndDate;
            timing.Mark("projection-completed");
        }
        catch (Exception ex)
        {
            timing.Mark("read-failed");
            _logger.LogError(
                "Failed to load donation data. ExceptionType={ExceptionType}, range={StartDate:yyyy-MM-dd}..{EndDate:yyyy-MM-dd}",
                ex.GetType().Name,
                dateRange.StartDate,
                dateRange.EndDate);
            if (cacheOnly) return null;
        }

        return result;
    }

    private static string JoinContactValues(IEnumerable<string?> values)
        => string.Join(", ", values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase));

    private static DateRange NormalizeDateRange(DateRange range)
    {
        return new DateRange(range.StartDate.Date, EndOfDay(range.EndDate));
    }

    private static DateTime EndOfDay(DateTime date)
        => date.Date.AddDays(1).AddTicks(-1);

    private static string GetFrequencyLabel(Cya2.Core.Enums.DonorFrequency? frequency) => frequency switch
    {
        Cya2.Core.Enums.DonorFrequency.OneTime  => "One-time",
        Cya2.Core.Enums.DonorFrequency.Sporadic => "Sporadic",
        Cya2.Core.Enums.DonorFrequency.Monthly  => "Monthly",
        Cya2.Core.Enums.DonorFrequency.Quarterly => "Quarterly",
        Cya2.Core.Enums.DonorFrequency.Yearly   => "Yearly",
        _                                        => string.Empty
    };

    private static string ResolveDonorDisplayName(Cya2.Core.ReadModels.DonationRecord record)
    {
        var accountName = NormalizeNameValue(record.AccountName);
        var addressee = NormalizeNameValue(record.Addressee);
        var softCreditName = NormalizeNameValue(record.SoftCreditName);

        if (!string.IsNullOrWhiteSpace(softCreditName) &&
            !ContainsName(accountName, softCreditName) &&
            !ContainsName(addressee, softCreditName))
        {
            return !string.IsNullOrWhiteSpace(accountName)
                ? $"{softCreditName} (via {accountName})"
                : softCreditName;
        }

        if (!string.IsNullOrWhiteSpace(addressee))
        {
            return addressee;
        }

        if (!string.IsNullOrWhiteSpace(accountName))
        {
            return accountName;
        }

        return record.IsAnonymous ? string.Empty : "Unknown";
    }

    private static string NormalizeNameValue(string? value)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return string.Empty;
        }

        if (string.Equals(normalized, "NA", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "N/A", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return normalized;
    }

    private static bool ContainsName(string source, string candidate)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        return source.Contains(candidate, StringComparison.OrdinalIgnoreCase);
    }
}
