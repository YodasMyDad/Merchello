namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Public, cycle-free representation of a Merchello product filter group for Umbraco Content Delivery API responses.
/// </summary>
public class DeliveryApiFilterGroupDto
{
    public Guid Id { get; init; }

    public string? Name { get; init; }

    public int SortOrder { get; init; }

    public List<DeliveryApiFilterDto> Filters { get; init; } = [];
}
