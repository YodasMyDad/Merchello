using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// DTO representing a merchant-defined custom order sub-status.
/// </summary>
public class CustomOrderStatusDto
{
    public Guid Id { get; set; }
    public string Alias { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#3b82f6";
    public OrderStatus MappedOrderStatus { get; set; }
    public string MappedOrderStatusLabel { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public string? TriggerEmailTopic { get; set; }
    public string? TriggerWebhookTopic { get; set; }
    public DateTime DateCreated { get; set; }
    public DateTime DateUpdated { get; set; }
}
