using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// Fulfillment method in a checkout request per UCP v2026-08-25 fulfillment_method.json.
/// </summary>
public class UcpFulfillmentMethodRequestDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("line_item_ids")]
    public List<string>? LineItemIds { get; set; }

    [JsonPropertyName("destinations")]
    public List<UcpFulfillmentDestinationDto>? Destinations { get; set; }

    [JsonPropertyName("selected_destination_id")]
    public string? SelectedDestinationId { get; set; }

    [JsonPropertyName("groups")]
    public List<UcpFulfillmentGroupSelectionDto>? Groups { get; set; }
}
