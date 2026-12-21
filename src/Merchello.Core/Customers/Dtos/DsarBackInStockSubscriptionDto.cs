namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Back-in-Stock Waitlist subscription entry included in a GDPR Art. 15/20 DSAR export.
/// </summary>
public class DsarBackInStockSubscriptionDto
{
    public Guid Id { get; set; }
    public Guid ProductId { get; set; }
    public string? ProductName { get; set; }
    public string? Sku { get; set; }
    public string Email { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Culture { get; set; }
    public DateTime DateCreatedUtc { get; set; }
    public DateTime? NotifiedAtUtc { get; set; }
    public DateTime? UnsubscribedAtUtc { get; set; }
    public DateTime? ExpiredAtUtc { get; set; }
}
