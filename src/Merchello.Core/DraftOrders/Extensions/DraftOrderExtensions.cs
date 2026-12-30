using Merchello.Core.Accounting.Extensions;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.DraftOrders.Models;

namespace Merchello.Core.DraftOrders.Extensions;

public static class DraftOrderExtensions
{
    public static string GetStatusLabel(this DraftOrderStatus status) => status switch
    {
        DraftOrderStatus.Open => "Open",
        DraftOrderStatus.LinkSent => "Payment Link Sent",
        DraftOrderStatus.Completed => "Completed",
        DraftOrderStatus.Expired => "Expired",
        DraftOrderStatus.Cancelled => "Cancelled",
        _ => status.ToString()
    };

    public static string GetStatusCssClass(this DraftOrderStatus status) => status switch
    {
        DraftOrderStatus.Open => "default",
        DraftOrderStatus.LinkSent => "warning",
        DraftOrderStatus.Completed => "positive",
        DraftOrderStatus.Expired => "danger",
        DraftOrderStatus.Cancelled => "danger",
        _ => "default"
    };

    /// <summary>
    /// What staff must know about the tax of a draft order that was saved while the tax provider gave no answer, or null.
    /// </summary>
    public static DraftTaxEstimateDto? GetTaxEstimate(this DraftOrder draft) =>
        draft.Status is not (DraftOrderStatus.Completed or DraftOrderStatus.Cancelled) && QuoteTaxEstimate.Describe(draft) is { } message
            ? new DraftTaxEstimateDto { Message = message, Rates = QuoteTaxEstimate.DescribeRates(draft) }
            : null;

    /// <summary>
    /// Whether the price of a line includes tax, or null for a line saved before that was kept.
    /// </summary>
    public static bool? GetPricesIncludeTax(this DraftOrderLineItem line) =>
        LineItemTaxBasisExtensions.ReadPricesIncludeTax(line.ExtendedData);
}
