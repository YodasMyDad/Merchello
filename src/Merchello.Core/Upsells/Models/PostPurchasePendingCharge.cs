using Merchello.Core.Accounting.Dtos;

namespace Merchello.Core.Upsells.Models;

/// <summary>
/// A post-purchase charge the gateway accepted but has not settled, or whose outcome is unknown.
/// Kept on the invoice so the item is added when the payment settles and nothing else is charged meanwhile.
/// </summary>
internal sealed record PostPurchasePendingCharge
{
    /// <summary>
    /// Provider that took the charge.
    /// </summary>
    public required string ProviderAlias { get; init; }

    /// <summary>
    /// Provider transaction ID. Null when the provider never answered.
    /// </summary>
    public string? TransactionId { get; init; }

    /// <summary>
    /// Charged amount in the invoice currency.
    /// </summary>
    public required decimal Amount { get; init; }

    /// <summary>
    /// When the charge was started. Only later payments can be this charge.
    /// </summary>
    public required DateTime StartedUtc { get; init; }

    /// <summary>
    /// Invoice total when the charge was started. Another total later means that someone changed the order. Null on a
    /// charge stored without it, and then nobody can tell, so the order counts as changed.
    /// </summary>
    public decimal? InvoiceTotal { get; init; }

    /// <summary>
    /// Set once a payment for a changed order was told apart from this charge. The item may be on the order already, so
    /// it is never added automatically.
    /// </summary>
    public bool IsOrderChanged { get; init; }

    /// <summary>
    /// Upsell rule the offer came from.
    /// </summary>
    public required Guid UpsellRuleId { get; init; }

    /// <summary>
    /// Product to add once the payment settles.
    /// </summary>
    public required Guid ProductId { get; init; }

    /// <summary>
    /// Quantity to add.
    /// </summary>
    public required int Quantity { get; init; }

    /// <summary>
    /// Selected add-ons.
    /// </summary>
    public List<OrderAddonDto> Addons { get; init; } = [];
}
