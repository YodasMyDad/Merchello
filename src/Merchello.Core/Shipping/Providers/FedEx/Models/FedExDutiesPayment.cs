using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.FedEx.Models;

/// <summary>
/// Duties payment configuration for FedEx international customs clearance.
/// </summary>
public class FedExDutiesPayment
{
    [JsonPropertyName("paymentType")]
    public string PaymentType { get; set; } = "SENDER";

    [JsonPropertyName("payor")]
    public FedExPayor? Payor { get; set; }
}
