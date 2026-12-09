namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request to create a PaymentIntent for express checkout.
/// </summary>
public class ExpressPaymentIntentRequestDto
{
    /// <summary>
    /// The payment provider alias (e.g., "stripe").
    /// </summary>
    public required string ProviderAlias { get; set; }

    /// <summary>
    /// The payment method alias (e.g., "applepay", "googlepay").
    /// </summary>
    public string? MethodAlias { get; set; }

    /// <summary>
    /// Optional amount override (otherwise uses basket total).
    /// </summary>
    public decimal? Amount { get; set; }

    /// <summary>
    /// Optional currency override (otherwise uses basket currency).
    /// </summary>
    public string? Currency { get; set; }

    /// <summary>
    /// Optional selected shipping option key from express wallet shipping selection.
    /// </summary>
    public string? SelectedShippingKey { get; set; }

    /// <summary>
    /// Optional shipping country code from express wallet address.
    /// </summary>
    public string? CountryCode { get; set; }

    /// <summary>
    /// Optional shipping region/state code from express wallet address.
    /// </summary>
    public string? RegionCode { get; set; }

    /// <summary>
    /// Optional shipping postal code from express wallet address.
    /// </summary>
    public string? PostalCode { get; set; }

    /// <summary>
    /// Optional return URL for headless/SPA storefronts overriding the default /checkout/confirmation path.
    /// </summary>
    public string? ReturnUrl { get; set; }

    /// <summary>
    /// Optional cancel URL for headless/SPA storefronts overriding the default /checkout path.
    /// </summary>
    public string? CancelUrl { get; set; }

    /// <summary>
    /// Whether the customer accepted store order terms (enforced server-side when required).
    /// </summary>
    public bool? AcceptedTerms { get; set; }

    /// <summary>
    /// Whether the customer authorized recurring billing (enforced server-side when order contains subscriptions).
    /// </summary>
    public bool? AcceptedRecurringBilling { get; set; }
}
