using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.TrueLayer.Models;

internal sealed class TrueLayerMerchantAccountsResponse
{
    [JsonPropertyName("items")]
    public List<TrueLayerMerchantAccount>? Items { get; set; }
}
