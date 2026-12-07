namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Public, cycle-free representation of a Merchello product type for Umbraco Content Delivery API responses.
/// </summary>
public class DeliveryApiProductTypeDto
{
    public Guid Id { get; init; }

    public string? Name { get; init; }

    public string? Alias { get; init; }
}
