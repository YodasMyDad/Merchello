using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// DHL Express MyDHL API POST /rates request payload.
/// </summary>
public class DhlRateRequest
{
    [JsonPropertyName("customerDetails")]
    public DhlCustomerDetails CustomerDetails { get; set; } = null!;

    [JsonPropertyName("accounts")]
    public List<DhlAccount> Accounts { get; set; } = [];

    [JsonPropertyName("payerCountryCode")]
    public string? PayerCountryCode { get; set; }

    [JsonPropertyName("plannedShippingDateAndTime")]
    public string PlannedShippingDateAndTime { get; set; } = null!;

    [JsonPropertyName("unitOfMeasurement")]
    public string UnitOfMeasurement { get; set; } = "metric";

    [JsonPropertyName("isCustomsDeclarable")]
    public bool IsCustomsDeclarable { get; set; }

    [JsonPropertyName("monetaryAmount")]
    public List<DhlMonetaryAmount>? MonetaryAmount { get; set; }

    [JsonPropertyName("estimatedDeliveryDate")]
    public DhlEstimatedDeliveryDateRequest? EstimatedDeliveryDate { get; set; }

    [JsonPropertyName("nextBusinessDay")]
    public bool? NextBusinessDay { get; set; }

    [JsonPropertyName("packages")]
    public List<DhlPackage> Packages { get; set; } = [];
}
