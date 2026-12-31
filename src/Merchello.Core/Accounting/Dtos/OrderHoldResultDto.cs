using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// The order after a hold was placed or released.
/// </summary>
public class OrderHoldResultDto
{
    /// <summary>
    /// The order that changed.
    /// </summary>
    public Guid OrderId { get; set; }

    /// <summary>
    /// The status the order has now.
    /// </summary>
    public OrderStatus Status { get; set; }

    /// <summary>
    /// Human-readable label of <see cref="Status"/>.
    /// </summary>
    public string StatusLabel { get; set; } = string.Empty;
}
