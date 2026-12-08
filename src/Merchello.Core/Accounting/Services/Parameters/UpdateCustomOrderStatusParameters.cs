using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Services.Parameters;

public class UpdateCustomOrderStatusParameters
{
    public required Guid Id { get; init; }
    public required string Alias { get; init; }
    public required string Name { get; init; }
    public string ColorHex { get; init; } = "#3b82f6";
    public OrderStatus MappedOrderStatus { get; init; } = OrderStatus.Processing;
    public int SortOrder { get; init; }
    public bool IsActive { get; init; } = true;
    public string? TriggerEmailTopic { get; init; }
    public string? TriggerWebhookTopic { get; init; }
}
