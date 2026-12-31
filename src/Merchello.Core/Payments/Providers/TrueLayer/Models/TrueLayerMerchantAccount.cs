using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.TrueLayer.Models;

internal sealed class TrueLayerMerchantAccount
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("account_holder_name")]
    public string? AccountHolderName { get; set; }

    [JsonPropertyName("available_balance_in_minor")]
    public long? AvailableBalanceInMinor { get; set; }

    [JsonPropertyName("current_balance_in_minor")]
    public long? CurrentBalanceInMinor { get; set; }
}
