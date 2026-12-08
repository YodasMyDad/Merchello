using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Platform;

/// <summary>
/// Safe digital product delivery output. Intentionally excludes signed HMAC download tokens and raw URLs.
/// </summary>
public sealed class DigitalProductDeliveredTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public int LinkCount { get; init; }
    public IReadOnlyList<string> FileNames { get; init; } = [];
    public DateTime? EarliestExpiryUtc { get; init; }
    public DateTime DeliveredAtUtc { get; init; }
}
