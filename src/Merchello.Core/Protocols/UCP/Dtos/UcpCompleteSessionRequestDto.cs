using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// Request payload for POST /api/v1/checkout-sessions/{id}/complete per UCP v2026-08-25 checkout.json.
/// </summary>
public class UcpCompleteSessionRequestDto
{
    [JsonPropertyName("payment")]
    public UcpPaymentRequestDto? Payment { get; set; }

    [JsonPropertyName("buyer")]
    public UcpBuyerInfoDto? Buyer { get; set; }

    [JsonPropertyName("signals")]
    public UcpCartSignalsDto? Signals { get; set; }

    [JsonPropertyName("ap2")]
    public UcpAp2RequestDto? Ap2 { get; set; }

    /// <summary>
    /// Request-scoped idempotency key injected from the HTTP Idempotency-Key header.
    /// </summary>
    [JsonIgnore]
    public string? IdempotencyKey { get; set; }
}
