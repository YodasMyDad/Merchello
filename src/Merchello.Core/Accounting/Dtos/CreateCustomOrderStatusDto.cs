using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// DTO for creating a merchant-defined custom order sub-status.
/// </summary>
public class CreateCustomOrderStatusDto
{
    public string Alias { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#3b82f6";
    public OrderStatus MappedOrderStatus { get; set; } = OrderStatus.Processing;
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public string? TriggerEmailTopic { get; set; }
    public string? TriggerWebhookTopic { get; set; }
}
