namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// DSAR representation of a product offer the customer saw, clicked or bought.
/// </summary>
public class DsarUpsellEventDto
{
    public Guid Id { get; set; }

    public string EventType { get; set; } = string.Empty;

    public string? OfferName { get; set; }

    public string DisplayLocation { get; set; } = string.Empty;

    public Guid? ProductId { get; set; }

    public Guid? InvoiceId { get; set; }

    public decimal? Amount { get; set; }

    public DateTime DateCreatedUtc { get; set; }
}
