namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Request to save a WorldPay webhookSecret directly from the Upgrade Assistant.
/// </summary>
public class FixWorldPayWebhookSecretDto
{
    public string WebhookSecret { get; set; } = string.Empty;
}
