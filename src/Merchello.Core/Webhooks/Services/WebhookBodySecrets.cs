using System.Text.RegularExpressions;

namespace Merchello.Core.Webhooks.Services;

/// <summary>
/// Finds the links in a webhook body that let anyone who has them download, pay or open a saved basket.
/// </summary>
internal static partial class WebhookBodySecrets
{
    private const string HiddenValue = "[hidden]";

    [GeneratedRegex(
        """("(?:recoveryLink|unsubscribeLink|downloadUrl|paymentLinkUrl|paymentLinkLandingUrl|paymentLinkToken|resetUrl|resetToken|activationUrl|activationToken|confirmationUrl|confirmationToken)"\s*:\s*)"(?:[^"\\]|\\.)+["]""",
        RegexOptions.IgnoreCase)]
    private static partial Regex SecretProperty();

    public static bool HasSecret(string body) => SecretProperty().IsMatch(body);

    public static string Hide(string body) => SecretProperty().Replace(body, $"$1\"{HiddenValue}\"");
}
