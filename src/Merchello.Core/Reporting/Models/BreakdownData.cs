namespace Merchello.Core.Reporting.Models;

/// <summary>
/// Internal breakdown data used in sales breakdown calculations.
/// </summary>
internal record BreakdownData(
    decimal GrossSales,
    decimal Discounts,
    decimal Returns,
    decimal NetSales,
    decimal ShippingCharges,
    decimal PaymentFees,
    decimal ReturnFees,
    decimal Taxes,
    decimal TotalSales,
    decimal TotalCost,
    decimal GrossProfit,
    decimal GrossProfitMargin)
{
    public decimal GiftCardsSold { get; init; }

    public static readonly BreakdownData Empty = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
}
