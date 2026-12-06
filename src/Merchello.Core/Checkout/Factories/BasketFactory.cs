using Merchello.Core.Accounting.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Checkout.Factories;

/// <summary>
/// Factory for creating Basket instances.
/// </summary>
public class BasketFactory
{
    /// <summary>
    /// Creates a new basket with the specified parameters.
    /// </summary>
    /// <param name="customerId">Optional customer ID if user is logged in.</param>
    /// <param name="currencyCode">The currency code for the basket.</param>
    /// <param name="currencySymbol">The currency symbol for display.</param>
    /// <returns>A new Basket instance.</returns>
    public Basket Create(Guid? customerId, string currencyCode, string currencySymbol)
    {
        var now = DateTime.UtcNow;
        return new Basket
        {
            Id = GuidExtensions.NewSequentialGuid,
            CustomerId = customerId,
            Currency = currencyCode,
            CurrencySymbol = currencySymbol,
            DateCreated = now,
            DateUpdated = now
        };
    }

    /// <summary>
    /// Creates a detached in-memory copy of a basket for non-mutating shipping/tax quote calculations.
    /// Preserves the basket ID so releasable reservation offsets remain accurate while ensuring
    /// the tracked/cached basket instance is never modified.
    /// </summary>
    public Basket CloneForQuote(Basket source, LineItemFactory lineItemFactory)
    {
        return new Basket
        {
            Id = source.Id,
            CustomerId = source.CustomerId,
            Currency = source.Currency,
            CurrencySymbol = source.CurrencySymbol,
            DateCreated = source.DateCreated,
            DateUpdated = source.DateUpdated,
            ConcurrencyStamp = source.ConcurrencyStamp,
            SubTotal = source.SubTotal,
            Discount = source.Discount,
            AdjustedSubTotal = source.AdjustedSubTotal,
            Tax = source.Tax,
            Shipping = source.Shipping,
            Total = source.Total,
            EffectiveShippingTaxRate = source.EffectiveShippingTaxRate,
            LineItems = source.LineItems
                .Select(li => lineItemFactory.CloneForBasketAdd(li, li.Quantity))
                .ToList()
        };
    }
}
