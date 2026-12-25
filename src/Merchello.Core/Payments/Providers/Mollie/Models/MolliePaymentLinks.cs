using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Hypermedia links collection returned on Mollie payment and payment link resources.
/// </summary>
internal sealed class MolliePaymentLinks
{
    [JsonPropertyName("self")]
    public MollieLink? Self { get; set; }

    [JsonPropertyName("checkout")]
    public MollieLink? Checkout { get; set; }

    [JsonPropertyName("paymentLink")]
    public MollieLink? PaymentLink { get; set; }

    /// <summary>Only there when the payment has chargebacks, also when they were reversed.</summary>
    [JsonPropertyName("chargebacks")]
    public MollieLink? Chargebacks { get; set; }
}
