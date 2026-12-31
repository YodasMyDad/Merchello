namespace Merchello.Site.Category.Models;

/// <summary>
/// What the price slider needs to know about a product: one small row instead of the whole product.
/// </summary>
/// <param name="Price">The price in the store currency, with a sale taken into account</param>
public record CategoryProduct(
    Guid Id,
    Guid ProductRootId,
    Guid TaxGroupId,
    decimal Price,
    DateTime DateCreated,
    DateTime DateUpdated);
