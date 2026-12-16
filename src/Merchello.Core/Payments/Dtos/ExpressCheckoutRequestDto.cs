namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request to process an express checkout payment from the frontend.
/// </summary>
public class ExpressCheckoutRequestDto
{
    /// <summary>
    /// The payment provider alias (e.g., "stripe", "paypal").
    /// </summary>
    public required string ProviderAlias { get; set; }

    /// <summary>
    /// The payment method alias (e.g., "applepay", "googlepay").
    /// </summary>
    public string? MethodAlias { get; set; }

    /// <summary>
    /// Payment token or authorization from the provider SDK.
    /// </summary>
    public required string PaymentToken { get; set; }

    /// <summary>
    /// Customer data returned by the express checkout provider.
    /// </summary>
    public required ExpressCheckoutCustomerDataDto CustomerData { get; set; }

    /// <summary>
    /// Optional provider-specific data from the SDK callback.
    /// </summary>
    public Dictionary<string, string>? ProviderData { get; set; }

    /// <summary>
    /// Whether the customer accepted store order terms (enforced server-side when required).
    /// </summary>
    public bool? AcceptedTerms { get; set; }

    /// <summary>
    /// Whether the customer authorized recurring billing (enforced server-side when basket contains subscriptions).
    /// </summary>
    public bool? AcceptedRecurringBilling { get; set; }

    /// <summary>
    /// Optional explicit marketing consent captured prior to or during express checkout.
    /// Null preserves any existing checkout session / customer preference without overwriting it.
    /// </summary>
    public bool? AcceptsMarketing { get; set; }
}
