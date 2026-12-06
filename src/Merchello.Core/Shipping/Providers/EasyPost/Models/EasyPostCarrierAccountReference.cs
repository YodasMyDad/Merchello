using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Carrier account reference used to restrict EasyPost rate queries to specific accounts.
/// </summary>
public class EasyPostCarrierAccountReference
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = null!;
}
