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
    /// The total the wallet shows, in <see cref="Currency"/>. The server works out the amount to charge itself, and refuses
    /// when that is more.
    /// </summary>
    public decimal? Amount { get; set; }

    /// <summary>
    /// The currency (ISO 4217) of <see cref="Amount"/>.
    /// </summary>
    public string? Currency { get; set; }

    /// <summary>
    /// What the shopper entered in the wallet. With it the order exists before the wallet takes the money, so the payment is
    /// recorded also when the browser closes right after it. Then confirm the payment with the return URL
    /// <c>/checkout/return?invoiceId={InvoiceId}&amp;provider={ProviderAlias}</c>, and send the shopper there afterwards.
    /// </summary>
    public ExpressCheckoutCustomerDataDto? CustomerData { get; set; }

    /// <summary>
    /// Optional explicit marketing consent. Null preserves any existing preference.
    /// </summary>
    public bool? AcceptsMarketing { get; set; }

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
