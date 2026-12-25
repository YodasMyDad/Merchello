namespace Merchello.Core.Products.Services.Parameters;

/// <summary>
/// Items that leave stock together with others.
/// </summary>
public class AllocateStockItem
{
    public required Guid ProductId { get; init; }

    /// <summary>
    /// How many leave the warehouse.
    /// </summary>
    public required int Quantity { get; init; }

    /// <summary>
    /// How many of <see cref="Quantity"/> have no reservation. They come from stock that nobody else has reserved.
    /// </summary>
    public int UnreservedQuantity { get; init; }
}
