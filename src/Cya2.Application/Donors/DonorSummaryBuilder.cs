using Cya2.Application.DTOs;
using Cya2.Core.Enums;
using Cya2.Core.ReadModels;
using Cya2.Core.Services;
using Cya2.Core.Utilities;
using Cya2.Core.ValueObjects;

namespace Cya2.Application.Services;

internal sealed class DonorSummaryBuilder(
    DonorFrequencyService frequencyService,
    DonorMissingGiftService missingGiftService,
    DonorIdentityResolver identityResolver)
{
    private readonly DonorFrequencyService _frequencyService = frequencyService;
    private readonly DonorMissingGiftService _missingGiftService = missingGiftService;
    private readonly DonorIdentityResolver _identityResolver = identityResolver;

    public IEnumerable<DonorSummaryDto> BuildDonorSummaries(List<DonationRecord> donations)
    {
        var groups = donations
            .Select(d => new { Donation = d, Identity = ResolveDonorIdentity(d) })
            .Where(x => !string.IsNullOrWhiteSpace(x.Identity.DisplayName))
            .GroupBy(
                x => x.Donation.DonorId > 0 ? $"id:{x.Donation.DonorId}" : $"name:{DonorIdentityResolver.NormalizeIdentityKey(x.Identity.DisplayName)}",
                StringComparer.OrdinalIgnoreCase);

        // Use the latest available donation date in the loaded dataset as the
        // freshness anchor for missing-gift checks. This prevents false
        // "missing" alerts when the database is not current for the next month.
        // Example: if data only goes through April, do not mark April as missing
        // just because there are no May rows yet.
        var dataFreshThrough = donations.Any()
            ? donations.Max(d => d.Date).Date
            : DateTime.Today;

        foreach (var g in groups)
        {
            var donorRows = g.Select(x => x.Donation).ToList();
            var identities = g.Select(x => x.Identity).ToList();

            var emailSummary = JoinContactValues(donorRows.Select(x => x.Email));
            var mostRecentWithAddress = donorRows.OrderByDescending(x => x.Date).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Address));

            var mobilePhones = JoinContactValues(donorRows.Select(x => x.PhoneMobile));
            var fixedPhones = JoinContactValues(donorRows.Select(x => x.PhoneFixed));
            var phones = JoinContactValues(donorRows.SelectMany(x => new[] { x.PhoneMobile, x.PhoneFixed }));

            // Patterns belong to donor/fund histories; combined selections only roll up their labels.
            var fundPatterns = donorRows
                .GroupBy(row => row.Fund.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(fund =>
                {
                    var rows = fund.OrderBy(row => row.Date).ThenBy(row => row.Id).ToList();
                    var history = rows.Select(row => new DonorGiftRecord
                    {
                        Date = row.Date, Amount = Convert.ToDecimal(row.Amount)
                    }).ToList();
                    return new
                    {
                        History = history,
                        Frequency = rows[^1].Frequency ?? _frequencyService.ClassifyDonor(history)
                    };
                })
                .ToList();
            var frequencies = fundPatterns.Select(pattern => pattern.Frequency).Distinct().ToList();
            var frequency = frequencies.Count == 1 ? frequencies[0] : DonorFrequency.Mixed;

            var hasDirect = identities.Any(i => i.IsDirect);
            var sourceOrganizations = identities
                .Select(i => i.SourceOrganization)
                .Where(o => !string.IsNullOrWhiteSpace(o))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(o => o, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var sourceSummary = BuildSourceSummary(hasDirect, sourceOrganizations);
            var donorDisplayName = identities.First().DisplayName;

            // A Mixed label must not hide a monthly fund's warning or let another fund cover it.
            var missingAlerts = fundPatterns.Where(pattern => pattern.Frequency == DonorFrequency.Monthly)
                .SelectMany(pattern => _missingGiftService.GetMissingGiftAlerts(donorDisplayName, pattern.History, dataFreshThrough))
                .OrderBy(alert => alert.ExpectedMonth)
                .ToList();

            yield return new DonorSummaryDto
            {
                DonorId = donorRows[0].DonorId,
                Name = donorDisplayName,
                SourceSummary = sourceSummary,
                Total = donorRows.Sum(x => Convert.ToDecimal(x.Amount)),
                Email = emailSummary,
                PhoneMobile = mobilePhones,
                PhoneFixed = fixedPhones,
                PhoneSummary = string.Join("; ", phones),
                AddressSummary = mostRecentWithAddress?.Address ?? string.Empty,
                City = mostRecentWithAddress?.City ?? string.Empty,
                State = mostRecentWithAddress?.State ?? string.Empty,
                PostalCode = mostRecentWithAddress?.PostalCode ?? string.Empty,
                Country = mostRecentWithAddress?.Country ?? string.Empty,
                Frequency = frequency,
                HasMissingGiftAlert = missingAlerts.Count > 0,
                MissingMonths = missingAlerts.Select(a => a.ExpectedMonthLabel).Distinct().ToList()
            };
        }
    }

    private DonorIdentity ResolveDonorIdentity(DonationRecord record)
    {
        if (!record.IsAnonymous && !string.IsNullOrWhiteSpace(record.DonorDisplayName))
        {
            return new DonorIdentity
            {
                DisplayName = record.DonorDisplayName.Trim(),
                SourceOrganization = string.Empty,
                IsDirect = true
            };
        }

        var resolved = _identityResolver.Resolve(new DonorIdentityInput(
            record.Fund,
            record.AccountName,
            record.SoftCreditName,
            record.Addressee,
            record.IsAnonymous));
        return new DonorIdentity
        {
            DisplayName = record.IsAnonymous ? string.Empty : resolved.DisplayName,
            SourceOrganization = string.Empty,
            IsDirect = true
        };
    }

    public string ResolveDonorDisplayName(DonationRecord record)
    {
        return record.IsAnonymous
            ? string.Empty
            : !string.IsNullOrWhiteSpace(record.DonorDisplayName)
                ? record.DonorDisplayName.Trim()
                : ResolveDonorIdentity(record).DisplayName;
    }

    private static string BuildSourceSummary(bool hasDirect, IReadOnlyCollection<string> sourceOrganizations)
    {
        if (hasDirect && sourceOrganizations.Count > 0)
        {
            return $"Also gives via {string.Join(", ", sourceOrganizations)}";
        }

        return string.Empty;
    }

    public static string JoinContactValues(IEnumerable<string?> values)
    {
        return string.Join("; ", values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .SelectMany(value => value!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase));
    }

    public static string NormalizeDonorLookupName(string donorName)
    {
        if (string.IsNullOrWhiteSpace(donorName))
        {
            return string.Empty;
        }

        var normalized = donorName.Trim();
        var viaMarkerIndex = normalized.IndexOf(" (via ", StringComparison.OrdinalIgnoreCase);
        if (viaMarkerIndex > 0 && normalized.EndsWith(')'))
        {
            return normalized[..viaMarkerIndex].Trim();
        }

        return normalized;
    }

    private sealed class DonorIdentity
    {
        public string DisplayName { get; init; } = string.Empty;
        public string SourceOrganization { get; init; } = string.Empty;
        public bool IsDirect { get; init; }
    }
}
