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
}
