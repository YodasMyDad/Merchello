using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Extensions;

public static class GiftCardExtensions
{
    public static string GetStatusLabel(this GiftCardStatus status) => status switch
    {
        GiftCardStatus.Inactive => "Inactive",
        GiftCardStatus.Active => "Active",
        GiftCardStatus.Depleted => "Depleted",
        GiftCardStatus.Expired => "Expired",
        GiftCardStatus.Suspended => "Suspended",
        GiftCardStatus.Cancelled => "Cancelled",
        _ => status.ToString()
    };

    public static string GetStatusCssClass(this GiftCardStatus status) => status switch
    {
        GiftCardStatus.Active => "positive",
        GiftCardStatus.Inactive => "default",
        GiftCardStatus.Depleted => "default",
        GiftCardStatus.Expired => "warning",
        GiftCardStatus.Suspended => "warning",
        GiftCardStatus.Cancelled => "danger",
        _ => "default"
    };

    public static string GetTransactionTypeLabel(this GiftCardTransactionType type) => type switch
    {
        GiftCardTransactionType.Activation => "Activation",
        GiftCardTransactionType.Redemption => "Redemption",
        GiftCardTransactionType.Reload => "Reload",
        GiftCardTransactionType.Refund => "Refund",
        GiftCardTransactionType.Adjustment => "Adjustment",
        GiftCardTransactionType.Expiration => "Expiration",
        GiftCardTransactionType.Transfer => "Transfer",
        GiftCardTransactionType.Cancellation => "Cancellation",
        _ => type.ToString()
    };
}
