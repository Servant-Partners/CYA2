namespace Cya2.Application.DTOs;

public class AccountOptionDto
{
    public int AccountId { get; set; }
    public string Fund { get; set; } = string.Empty;
    public string InternName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string SelectionKey => string.IsNullOrWhiteSpace(InternName) ? Fund : InternName;
    public string? AccountingClass { get; set; } = string.Empty;
    public string AccountNumber { get; set; } = string.Empty;
    public decimal Overhead { get; set; }
}

/// <summary>
/// Account-related DTOs
/// </summary>
public class AccountSummaryDto
{
    public string Fund { get; set; } = string.Empty;
    public string AccountingClass { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public decimal CurrentBalance { get; set; }
    public DateTime LastActivity { get; set; }
}

public class AccountDetailDto
{
    public string Fund { get; set; } = string.Empty;
    public string AccountingClass { get; set; } = string.Empty;
    public string AccountNumber { get; set; } = string.Empty;
    public decimal BalanceAdjustment { get; set; }
    public decimal Overhead { get; set; }
    public string SoftCredit { get; set; } = string.Empty;
}

public class AccountBalanceDto
{
    public string AccountName { get; set; } = string.Empty;
    public decimal Balance { get; set; }
    public decimal TotalIncome { get; set; }
    public decimal TotalExpenses { get; set; }
    public decimal TotalDonations { get; set; }
    public DateTime AsOfDate { get; set; }
}
