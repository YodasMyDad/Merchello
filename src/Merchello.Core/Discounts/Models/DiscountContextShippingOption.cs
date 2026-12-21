namespace Merchello.Core.Discounts.Models;

/// <summary>
/// Per-shipping-group selection details carried in <see cref="DiscountContext"/> so shipping discounts
/// can evaluate multi-warehouse baskets per group instead of all-or-nothing.
/// </summary>
public class DiscountContextShippingOption
{
    /// <summary>
    /// Shipping group identifier.
    /// </summary>
    public Guid GroupId { get; set; }

    /// <summary>
    /// Flat-rate <c>ShippingOption.Id</c> when the group uses a flat-rate option (<c>so:{guid}</c>), or null for dynamic/pickup selections.
    /// </summary>
    public Guid? ShippingOptionId { get; set; }

    /// <summary>
    /// Canonical selection key (e.g. <c>so:{guid}</c>, <c>dyn:{provider}:{serviceCode}</c>, <c>pickup:{warehouseId}</c>).
    /// </summary>
    public string? SelectionKey { get; set; }

    /// <summary>
    /// Selected shipping cost for this group in store currency.
    /// </summary>
    public decimal Cost { get; set; }
}
