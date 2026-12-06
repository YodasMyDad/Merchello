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
}
