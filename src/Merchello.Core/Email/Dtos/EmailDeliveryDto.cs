using Merchello.Core.Shared.Models.Enums;

namespace Merchello.Core.Email.Dtos;

/// <summary>
/// DTO for email outbound delivery list items.
/// </summary>
public class EmailDeliveryDto
{
    public Guid Id { get; set; }
    public Guid ConfigurationId { get; set; }
    public string? ConfigurationName { get; set; }
    public string Topic { get; set; } = string.Empty;
    public Guid? EntityId { get; set; }
    public string? EntityType { get; set; }
    public OutboundDeliveryStatus Status { get; set; }
    public string StatusDisplay { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public string? EmailRecipients { get; set; }
    public string? EmailSubject { get; set; }
    public string? EmailFrom { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime DateCreated { get; set; }
    public DateTime? DateSent { get; set; }
    public DateTime? DateCompleted { get; set; }
    public DateTime? NextRetryUtc { get; set; }
    public int DurationMs { get; set; }
    public int AttemptNumber { get; set; }
    public int AttachmentCount { get; set; }
    public bool CanRetry => Status is OutboundDeliveryStatus.Failed or OutboundDeliveryStatus.Abandoned;
}
