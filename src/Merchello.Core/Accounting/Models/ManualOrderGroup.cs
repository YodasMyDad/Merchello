using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Locality.Models;

namespace Merchello.Core.Accounting.Models;

/// <summary>The items of a manual order that leave one warehouse with one delivery option.</summary>
internal sealed record ManualOrderGroup
{
    public required Guid WarehouseId { get; init; }

    public Address? WarehouseAddress { get; init; }

    /// <summary>The delivery option, or an empty ID when staff chose no delivery.</summary>
    public Guid ShippingOptionId { get; init; }

    public decimal ShippingCost { get; init; }

    public string? ShippingProviderKey { get; init; }

    public string? ShippingServiceName { get; init; }

    public required List<AddCustomItemDto> Items { get; init; }
}
