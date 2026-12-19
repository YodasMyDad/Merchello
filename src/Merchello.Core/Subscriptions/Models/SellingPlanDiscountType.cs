namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// Pricing adjustment type applied by a <see cref="SellingPlan"/> when a shopper chooses Subscribe &amp; Save.
/// </summary>
public enum SellingPlanDiscountType
{
    /// <summary>
    /// No discount; recurring price equals the base product price.
    /// </summary>
    None = 0,

    /// <summary>
    /// Percentage off the base product price (0–100).
    /// </summary>
    Percentage = 10,

    /// <summary>
    /// Fixed store-currency amount off the base product price.
    /// </summary>
    FixedAmount = 20,

    /// <summary>
    /// Fixed store-currency recurring unit price replacing the base product price.
    /// </summary>
    FixedPrice = 30
}
