using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Models;

/// <summary>
/// Configuration for a platform capability entry in a UCP agent profile.
/// </summary>
public class UcpAgentCapabilityConfig
{
    /// <summary>
    /// Webhook URL for order lifecycle updates (on dev.ucp.shopping.order).
    /// </summary>
    [JsonPropertyName("webhook_url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WebhookUrl { get; set; }

    /// <summary>
    /// Whether the platform supports multiple fulfillment groups per method (on dev.ucp.shopping.fulfillment).
    /// Defaults to false per platform_fulfillment_config.json.
    /// </summary>
    [JsonPropertyName("supports_multi_group")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SupportsMultiGroup { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
}
