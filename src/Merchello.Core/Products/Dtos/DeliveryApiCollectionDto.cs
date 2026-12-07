namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Public, cycle-free representation of a Merchello product collection for Umbraco Content Delivery API responses.
/// </summary>
public class DeliveryApiCollectionDto
{
    public Guid Id { get; init; }

    public string? Name { get; init; }
}
