using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.UPS.Models;

/// <summary>
/// UPS pickup type specification for rate calculation.
/// Valid codes: 01 = Daily Pickup, 03 = Customer Counter, 06 = One Time Pickup, 19 = Letter Center, 20 = Air Service Center.
/// </summary>
public class UpsPickupType
{
    [JsonPropertyName("Code")]
    public string Code { get; set; } = "01";

    [JsonPropertyName("Description")]
    public string? Description { get; set; }
}
