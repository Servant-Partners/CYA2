namespace Cya2.Application.DTOs;

public class DonationSummaryDto
{
    public int Id { get; set; }
    public DateTime Date { get; set; }
    public string DonorName { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string PaymentMethod { get; set; } = string.Empty;
    public string Fund { get; set; } = string.Empty;
    public bool IsAnonymous { get; set; }
}

public class DonationDetailDto
{
    public int Id { get; set; }
    public DateTime Date { get; set; }
    public string DonorName { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string PaymentMethod { get; set; } = string.Empty;
    public string GiftType { get; set; } = string.Empty;
    public string Fund { get; set; } = string.Empty;
    public string SoftCreditName { get; set; } = string.Empty;
    public bool IsAnonymous { get; set; }
    public DateTime DateCreated { get; set; }
}

public class DonationStatsDto
{
    public decimal TotalAmount { get; set; }
    public int TotalCount { get; set; }
    public decimal AverageAmount { get; set; }
    public int UniqueDonors { get; set; }
    public DateTime PeriodStart { get; set; }
    public DateTime PeriodEnd { get; set; }
}