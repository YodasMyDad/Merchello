using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.TrueLayer.Models;

internal sealed class TrueLayerPaymentMethodRequest
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "bank_transfer";

    [JsonPropertyName("provider_selection")]
    public required TrueLayerProviderSelectionRequest ProviderSelection { get; set; }

    [JsonPropertyName("beneficiary")]
    public required TrueLayerBeneficiaryRequest Beneficiary { get; set; }
}
