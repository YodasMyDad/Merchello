namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Result DTO returned after queuing/sending a resent transactional order email.
/// </summary>
public class ResendOrderEmailResultDto
{
    public string Topic { get; set; } = string.Empty;
    public int QueuedCount { get; set; }
    public int DeliveredCount { get; set; }
    public List<OrderEmailDeliveryDto> Deliveries { get; set; } = [];
}
