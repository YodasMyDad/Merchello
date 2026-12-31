using System.Text.Json.Serialization;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// DTO to update warehouse stock for a variant.
/// Only the values that are supplied change; anything left out keeps its current value.
/// </summary>
public class UpdateWarehouseStockDto
{
    private int? _reorderPoint;
    private int? _reorderQuantity;

    public Guid WarehouseId { get; set; }

    /// <summary>
    /// New stock figure. Leave out to keep the live figure.
    /// </summary>
    public int? Stock { get; set; }

    /// <summary>
    /// The stock figure the caller was looking at when <see cref="Stock"/> was entered. When supplied and the live
    /// figure has moved since, the update is refused so that sales or deliveries made in between are not lost.
    /// </summary>
    public int? ExpectedStock { get; set; }

    /// <summary>
    /// New reorder point. An explicit null clears it; leave out to keep the current value.
    /// </summary>
    public int? ReorderPoint
    {
        get => _reorderPoint;
        set
        {
            _reorderPoint = value;
            HasReorderPoint = true;
        }
    }

    /// <summary>
    /// New reorder quantity. An explicit null clears it; leave out to keep the current value.
    /// </summary>
    public int? ReorderQuantity
    {
        get => _reorderQuantity;
        set
        {
            _reorderQuantity = value;
            HasReorderQuantity = true;
        }
    }

    /// <summary>
    /// Whether stock is tracked. Leave out to keep the current setting; a new stock record is tracked by default.
    /// </summary>
    public bool? TrackStock { get; set; }

    public bool? AllowBackorder { get; set; }
    public int? BackorderLimit { get; set; }
    public bool ClearBackorderLimit { get; set; }

    /// <summary>
    /// True when <see cref="ReorderPoint"/> was supplied, including as an explicit null.
    /// </summary>
    [JsonIgnore]
    public bool HasReorderPoint { get; private set; }

    /// <summary>
    /// True when <see cref="ReorderQuantity"/> was supplied, including as an explicit null.
    /// </summary>
    [JsonIgnore]
    public bool HasReorderQuantity { get; private set; }
}
