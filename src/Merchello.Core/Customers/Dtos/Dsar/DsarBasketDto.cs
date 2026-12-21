using Merchello.Core.Locality.Dtos;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Active basket summary in a DSAR export.
/// </summary>
public class DsarBasketDto
{
    public Guid Id { get; set; }

    public string? Currency { get; set; }

    public decimal SubTotal { get; set; }

    public decimal Tax { get; set; }

    public decimal Total { get; set; }

    public int ItemCount { get; set; }

    public List<DsarLineItemDto> LineItems { get; set; } = [];

    public Dictionary<string, string>? CustomProperties { get; set; }

    public AddressDto? BillingAddress { get; set; }

    public AddressDto? ShippingAddress { get; set; }

    public string? CustomerNote { get; set; }

    public string? DeliveryInstructions { get; set; }

    public bool IsGift { get; set; }

    public string? GiftMessage { get; set; }

    public string? UtmSource { get; set; }

    public string? UtmMedium { get; set; }

    public string? UtmCampaign { get; set; }

    public string? UtmTerm { get; set; }

    public string? UtmContent { get; set; }

    public string? ClickId { get; set; }

    public string? ReferringSite { get; set; }

    public string? LandingPage { get; set; }

    public DateTime DateCreatedUtc { get; set; }

    public DateTime DateUpdatedUtc { get; set; }
}
