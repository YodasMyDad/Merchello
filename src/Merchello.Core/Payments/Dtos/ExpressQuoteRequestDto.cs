namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request DTO for calculating live express-checkout shipping options and totals
/// (e.g. Apple Pay / Google Pay / Stripe Payment Request shippingaddresschange &amp; shippingoptionchange callbacks)
/// without mutating the persisted basket or checkout session.
/// </summary>
public class ExpressQuoteRequestDto
{
    /// <summary>
    /// ISO 3166-1 alpha-2 country code (e.g., "US", "GB").
    /// </summary>
    public string CountryCode { get; set; } = string.Empty;

    /// <summary>
    /// Optional state/province/region code (e.g., "CA", "NY").
    /// </summary>
    public string? RegionCode { get; set; }

    /// <summary>
    /// Optional postal/ZIP code for postcode shipping rules and tax estimation.
    /// </summary>
    public string? PostalCode { get; set; }

    /// <summary>
    /// Optional city/town name.
    /// </summary>
    public string? TownCity { get; set; }

    /// <summary>
    /// Optional selected shipping option key (e.g., "so:{guid}" or "dyn:fedex:GROUND")
    /// when a customer chooses a shipping method inside a single-shipment wallet sheet.
    /// </summary>
    public string? SelectedSelectionKey { get; set; }

    /// <summary>
    /// Optional per-group shipping option selections keyed by shipping GroupId.
    /// </summary>
    public Dictionary<Guid, string>? SelectedShippingOptions { get; set; }

    /// <summary>
    /// Optional payment provider alias initiating the quote (e.g., "stripe", "paypal").
    /// </summary>
    public string? ProviderAlias { get; set; }
}
