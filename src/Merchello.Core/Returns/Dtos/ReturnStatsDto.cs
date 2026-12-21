namespace Merchello.Core.Returns.Dtos;

public class ReturnStatsDto
{
    public int TotalCount { get; set; }
    public int RequestedCount { get; set; }
    public int ApprovedCount { get; set; }
    public int InTransitCount { get; set; }
    public int ReceivedCount { get; set; }
    public int CompletedCount { get; set; }
    public int RejectedCount { get; set; }
    public int CancelledCount { get; set; }
    public int OpenCount { get; set; }
    public decimal TotalRefundedInStoreCurrency { get; set; }
    public string FormattedTotalRefunded { get; set; } = string.Empty;
    public decimal TotalRestockingFeesInStoreCurrency { get; set; }
    public string FormattedTotalRestockingFees { get; set; } = string.Empty;
    public string StoreCurrencyCode { get; set; } = "USD";
    public string StoreCurrencySymbol { get; set; } = "$";
}
