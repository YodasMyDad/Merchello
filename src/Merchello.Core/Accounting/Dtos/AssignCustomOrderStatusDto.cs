namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// DTO for assigning or clearing a custom order sub-status on an order.
/// </summary>
public class AssignCustomOrderStatusDto
{
    /// <summary>
    /// Custom order status ID to assign, or null to clear.
    /// </summary>
    public Guid? CustomOrderStatusId { get; set; }

    /// <summary>
    /// Optional alias lookup alternative when CustomOrderStatusId is not provided.
    /// </summary>
    public string? CustomOrderStatusAlias { get; set; }

    /// <summary>
    /// Optional reason recorded on the invoice timeline.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>
    /// When true and a custom status is assigned, also updates the order's core <see cref="Models.OrderStatus"/>
    /// to <see cref="Models.CustomOrderStatus.MappedOrderStatus"/>.
    /// </summary>
    public bool SyncMappedOrderStatus { get; set; }
}
