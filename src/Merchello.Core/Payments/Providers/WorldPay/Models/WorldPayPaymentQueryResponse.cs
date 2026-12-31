using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.WorldPay.Models;

internal class WorldPayPaymentQueryResponse
{
    [JsonPropertyName("_embedded")]
    public WorldPayPaymentQueryResults? Embedded { get; set; }
}
