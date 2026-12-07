namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Public, cycle-free representation of a Merchello product variant for Umbraco Content Delivery API responses.
/// Excludes internal merchant fields (such as cost of goods, supplier SKUs, and warehouse internals).
/// </summary>
public class DeliveryApiProductDto
{
    public Guid Id { get; init; }

    public Guid ProductRootId { get; init; }

    public string? Name { get; init; }

    public string? RootName { get; init; }

    public string? Sku { get; init; }

    public decimal Price { get; init; }

    public bool OnSale { get; init; }

    public decimal? PreviousPrice { get; init; }

    public bool AvailableForPurchase { get; init; }

    public bool CanPurchase { get; init; }

    public bool Default { get; init; }

    public bool IsDigitalProduct { get; init; }

    public string? Url { get; init; }

    public string? RootUrl { get; init; }

    public List<string> Images { get; init; } = [];
}
