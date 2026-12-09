using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Accounting.Models;

/// <summary>
/// Merchant-defined custom order sub-status / workflow label mapped onto a canonical <see cref="OrderStatus"/>.
/// Preserves core state-machine integrity while allowing rich operational workflow stages.
/// </summary>
public class CustomOrderStatus
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid? StoreId { get; set; }

    /// <summary>
    /// Unique machine-readable alias (e.g., "awaiting-engraving", "vip-qc").
    /// </summary>
    public string Alias { get; set; } = string.Empty;

    /// <summary>
    /// Display name shown in Backoffice badges and switchers.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Hex color for compact status badges (e.g., "#3544B1").
    /// </summary>
    public string ColorHex { get; set; } = "#3544B1";

    /// <summary>
    /// Underlying canonical OrderStatus this sub-status maps to.
    /// </summary>
    public OrderStatus MappedOrderStatus { get; set; } = OrderStatus.Pending;

    /// <summary>
    /// Display sort order in Backoffice dropdowns and tables.
    /// </summary>
    public int SortOrder { get; set; }

    /// <summary>
    /// Whether this custom status is active and selectable for orders.
    /// </summary>
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// Optional email topic triggered when an order enters this custom status.
    /// </summary>
    public string? TriggerEmailTopic { get; set; }

    /// <summary>
    /// Optional webhook topic triggered when an order enters this custom status.
    /// </summary>
    public string? TriggerWebhookTopic { get; set; }

    public DateTime DateCreated { get; set; } = DateTime.UtcNow;

    public DateTime DateUpdated { get; set; } = DateTime.UtcNow;
}
