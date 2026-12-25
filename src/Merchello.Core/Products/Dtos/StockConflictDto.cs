namespace Merchello.Core.Products.Dtos;

/// <summary>
/// A stock figure that was not saved because the live figure moved after the caller loaded it.
/// </summary>
public class StockConflictDto
{
    public Guid VariantId { get; set; }

    public Guid WarehouseId { get; set; }

    /// <summary>
    /// The figure the caller expected to replace.
    /// </summary>
    public int ExpectedStock { get; set; }

    /// <summary>
    /// The figure now. Send it as the expected stock to confirm the change.
    /// </summary>
    public int LiveStock { get; set; }
}
