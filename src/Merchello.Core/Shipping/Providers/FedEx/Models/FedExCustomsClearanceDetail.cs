using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.FedEx.Models;

/// <summary>
/// Customs clearance metadata for international FedEx Rate API v1 quotes.
/// </summary>
public class FedExCustomsClearanceDetail
{
    [JsonPropertyName("commercialInvoice")]
    public FedExCommercialInvoice? CommercialInvoice { get; set; }

    [JsonPropertyName("dutiesPayment")]
    public FedExDutiesPayment? DutiesPayment { get; set; }

    [JsonPropertyName("commodities")]
    public List<FedExCommodity> Commodities { get; set; } = [];
}
