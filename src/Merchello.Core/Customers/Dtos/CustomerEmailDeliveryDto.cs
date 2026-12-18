using Merchello.Core.Shared.Models.Enums;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Outbound email delivery log entry associated with a customer.
/// </summary>
public class CustomerEmailDeliveryDto
{
    public Guid Id { get; set; }
    public string Topic { get; set; } = string.Empty;
    public string? EntityType { get; set; }
    public Guid? EntityId { get; set; }
    public string? EmailRecipients { get; set; }
    public string? EmailSubject { get; set; }
    public OutboundDeliveryStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
    public int AttemptNumber { get; set; }
    public DateTime DateCreated { get; set; }
    public DateTime? DateSent { get; set; }
    public DateTime? DateCompleted { get; set; }
}
