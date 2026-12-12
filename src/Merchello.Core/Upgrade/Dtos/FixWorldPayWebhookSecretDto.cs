namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Request to save a WorldPay webhookSecret directly from the Upgrade Assistant.
/// </summary>
public class FixWorldPayWebhookSecretDto
{
    public string WebhookSecret { get; set; } = string.Empty;

    /// <summary>
    /// Optional explicit payment provider configuration ID to target (required when multiple store WorldPay rows exist in All Stores scope).
    /// </summary>
    public Guid? ProviderSettingId { get; set; }
}
