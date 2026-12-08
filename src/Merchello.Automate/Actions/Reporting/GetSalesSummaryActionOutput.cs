namespace Merchello.Automate.Actions.Reporting;

public sealed class GetSalesSummaryActionOutput
{
    public string Period { get; init; } = string.Empty;
    public DateTime StartDateUtc { get; init; }
    public DateTime EndDateUtc { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public decimal GrossSales { get; init; }
    public decimal GrossSalesChangePercent { get; init; }
    public decimal ReturningCustomerRate { get; init; }
    public int OrdersFulfilled { get; init; }
    public int TotalOrders { get; init; }
    public int OrdersToday { get; init; }
    public int ItemsOrderedToday { get; init; }
    public int OrdersFulfilledToday { get; init; }
    public int OutstandingInvoiceCount { get; init; }
    public int OverdueInvoiceCount { get; init; }
    public decimal TotalOutstandingValue { get; init; }
}
