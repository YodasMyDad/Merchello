using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// Payment container per UCP v2026-08-25 payment.json.
/// </summary>
public class UcpPaymentRequestDto
{
    [JsonPropertyName("instruments")]
    public List<UcpPaymentInstrumentDto>? Instruments { get; set; }
}
