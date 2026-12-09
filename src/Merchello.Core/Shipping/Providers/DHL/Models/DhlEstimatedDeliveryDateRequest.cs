using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// Estimated delivery date request options for DHL Express MyDHL API POST /rates.
/// </summary>
public class DhlEstimatedDeliveryDateRequest
{
    [JsonPropertyName("isRequested")]
    public bool IsRequested { get; set; } = true;

    /// <summary>
    /// QDDC = door-to-door committed delivery date; QDDF = fastest delivery date.
    /// </summary>
    [JsonPropertyName("typeCode")]
    public string TypeCode { get; set; } = "QDDC";
}
