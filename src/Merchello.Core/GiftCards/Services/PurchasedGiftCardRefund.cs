namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// What <see cref="PurchasedGiftCardRefunds"/> could work out about the money that went back.
/// </summary>
/// <param name="UnexplainedAmount">The part that no return or cancelled order explains.</param>
/// <param name="Units">The refunded cards for each gift card line of an order that is not cancelled.</param>
/// <param name="RefundedOrders">The cancelled orders that were refunded in full.</param>
/// <param name="UnclearOrders">The cancelled orders that one refund can have been for as well as for another cancelled order.</param>
internal sealed record PurchasedGiftCardRefund(
    decimal UnexplainedAmount,
    IReadOnlyDictionary<Guid, RefundedGiftCardUnits> Units,
    IReadOnlySet<Guid> RefundedOrders,
    IReadOnlySet<Guid> UnclearOrders);
