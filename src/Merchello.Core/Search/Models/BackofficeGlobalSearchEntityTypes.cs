namespace Merchello.Core.Search.Models;

/// <summary>
/// Canonical entity type identifiers returned by Merchello's backoffice global search API
/// and matched by Umbraco's <c>searchResultItem</c> manifests.
/// </summary>
public static class BackofficeGlobalSearchEntityTypes
{
    public const string Product = "merchello-product";
    public const string Order = "merchello-order";
    public const string Customer = "merchello-customer";
    public const string Discount = "merchello-discount";
    public const string DraftOrder = "merchello-draft-order";

    public static readonly IReadOnlyList<string> All =
    [
        Product,
        Order,
        Customer,
        Discount,
        DraftOrder
    ];
}
