namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Public, cycle-free representation of a Merchello product filter for Umbraco Content Delivery API responses.
/// </summary>
public class DeliveryApiFilterDto
{
    public Guid Id { get; init; }

    public string? Name { get; init; }

    public int SortOrder { get; init; }

    public string? HexColour { get; init; }

    public Guid? Image { get; init; }

    public string? ImageUrl { get; init; }

    public Guid ProductFilterGroupId { get; init; }
}
