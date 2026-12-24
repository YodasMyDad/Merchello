using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.WorldPay.Models;

internal class WorldPayPaymentQueryResults
{
    [JsonPropertyName("payments")]
    public List<WorldPayQueriedPayment>? Payments { get; set; }
}
