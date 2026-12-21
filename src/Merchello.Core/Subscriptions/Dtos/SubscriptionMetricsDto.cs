namespace Merchello.Core.Subscriptions.Dtos;

public class SubscriptionMetricsDto
{
    public int ActiveCount { get; set; }
    public int TrialingCount { get; set; }
    public int PastDueCount { get; set; }
    public int PausedCount { get; set; }
    public int CancelledCount { get; set; }
    public int UnpaidCount { get; set; }
    public decimal MonthlyRecurringRevenueInStoreCurrency { get; set; }
    public decimal AnnualRecurringRevenueInStoreCurrency { get; set; }
    public string StoreCurrencyCode { get; set; } = "USD";
}
