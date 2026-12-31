using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.TrueLayer.Models;

internal sealed class TrueLayerBeneficiaryRequest
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "merchant_account";

    [JsonPropertyName("merchant_account_id")]
    public required string MerchantAccountId { get; set; }

    [JsonPropertyName("account_holder_name")]
    public string? AccountHolderName { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("statement_reference")]
    public string? StatementReference { get; set; }
}
