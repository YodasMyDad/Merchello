using Merchello.Core.Webhooks.Models.Enums;

namespace Merchello.Core.Webhooks.Services.Parameters;

/// <summary>
/// Parameters for creating a new webhook subscription.
/// </summary>
public class CreateWebhookSubscriptionParameters
{
    public string Name { get; set; } = string.Empty;
    public string Topic { get; set; } = string.Empty;
    public string TargetUrl { get; set; } = string.Empty;
    public WebhookAuthType AuthType { get; set; } = WebhookAuthType.HmacSha256;
    public string? AuthHeaderName { get; set; }
    public string? AuthHeaderValue { get; set; }
    public int TimeoutSeconds { get; set; } = 30;
    public string? FilterExpression { get; set; }
    public Dictionary<string, string> Headers { get; set; } = [];

    /// <summary>
    /// Optional explicit target store ID (required when creating under All Stores scope).
    /// </summary>
    public Guid? StoreId { get; set; }
}
