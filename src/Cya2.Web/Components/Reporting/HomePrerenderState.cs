using Cya2.Application.DTOs;
using Cya2.Shared.Utilities;

namespace cya2.Components.Reporting;

public sealed class HomePrerenderState
{
    public const string Key = "Home.InitialSummary";

    public string UserId { get; set; } = string.Empty;
    public int AccountId { get; set; }
    public string SelectedAccount { get; set; } = string.Empty;
    public long DataVersion { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public DateRangeHelper.DateRangePreset Preset { get; set; }
    public FinancialDashboardDto Dashboard { get; set; } = new();
    public FinancialSummaryDto CustomSummary { get; set; } = new();
    public bool CustomSummaryLoadFailed { get; set; }

    public bool Matches(string userId, string selectedAccount, long dataVersion, DateTime startDate, DateTime endDate, DateRangeHelper.DateRangePreset preset)
        => string.Equals(UserId, userId, StringComparison.Ordinal)
            && string.Equals(SelectedAccount, selectedAccount, StringComparison.Ordinal)
            && DataVersion == dataVersion
            && StartDate == startDate
            && EndDate == endDate
            && Preset == preset;
}