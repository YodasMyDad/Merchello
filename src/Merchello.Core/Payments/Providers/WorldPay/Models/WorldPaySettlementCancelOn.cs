using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.WorldPay.Models;

internal class WorldPaySettlementCancelOn
{
    [JsonPropertyName("cvcNotMatched")]
    public string? CvcNotMatched { get; set; }

    [JsonPropertyName("avsNotMatched")]
    public string? AvsNotMatched { get; set; }
}
