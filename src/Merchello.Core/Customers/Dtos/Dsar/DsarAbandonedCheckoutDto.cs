using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Dtos;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Abandoned checkout entry in a DSAR export (never exposes raw <c>RecoveryToken</c>).
/// </summary>
public class DsarAbandonedCheckoutDto
{
    public Guid Id { get; set; }

    public string Status { get; set; } = string.Empty;

    public string? Email { get; set; }

    public string? CustomerName { get; set; }

    public bool AcceptsMarketing { get; set; }

    public bool IsUnsubscribed { get; set; }

    public DateTime? DateUnsubscribedUtc { get; set; }

    public decimal BasketTotal { get; set; }

    public string? CurrencyCode { get; set; }

    public int ItemCount { get; set; }

    public int RecoveryEmailsSent { get; set; }

    public DateTime DateCreatedUtc { get; set; }

    public DateTime LastActivityUtc { get; set; }

    public DateTime? DateAbandonedUtc { get; set; }

    public DateTime? DateRecoveredUtc { get; set; }

    public DateTime? DateConvertedUtc { get; set; }

    public AddressDto? BillingAddress { get; set; }

    public AddressDto? ShippingAddress { get; set; }

    public List<AbandonedCheckoutLineItemSnapshot> LineItems { get; set; } = [];
}
