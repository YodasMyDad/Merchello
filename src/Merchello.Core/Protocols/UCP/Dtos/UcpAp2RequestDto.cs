using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// AP2 mandate request payload per UCP v2026-08-25 payment_ap2_mandate.json.
/// </summary>
public class UcpAp2RequestDto
{
    [JsonPropertyName("checkout_mandate")]
    public string? CheckoutMandate { get; set; }
}
