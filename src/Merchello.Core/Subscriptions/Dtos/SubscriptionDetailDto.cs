using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Dtos;

public class SubscriptionDetailDto : SubscriptionListItemDto
{
    public string? ProviderCustomerId { get; set; }
    public string? ProviderPlanId { get; set; }
    public Guid? SavedPaymentMethodId { get; set; }
    public DateTime? CancelledAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public string? CancellationReason { get; set; }
    public DateTime? PausedAt { get; set; }
    public DateTime? ResumeAt { get; set; }
    public DateTime? LastPaymentFailedAtUtc { get; set; }
    public string? LastPaymentFailureReason { get; set; }
    public string? ProductName { get; set; }
    public string? ProductSku { get; set; }
    public DateTime DateUpdated { get; set; }
    public List<SubscriptionInvoiceDto> Invoices { get; set; } = [];
}
