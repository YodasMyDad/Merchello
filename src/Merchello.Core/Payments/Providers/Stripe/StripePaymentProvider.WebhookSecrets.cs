using Stripe;

namespace Merchello.Core.Payments.Providers.Stripe;

public partial class StripePaymentProvider
{
    /// <summary>
    /// Every Stripe webhook endpoint has its own signing secret, and a replaced secret can overlap with the new one, so the
    /// setting can hold several: https://docs.stripe.com/webhooks#verify-official-libraries
    /// </summary>
    private static string[] ReadWebhookSecrets(string? setting) =>
        (setting ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Reads an event that was signed with one of the secrets.
    /// </summary>
    /// <exception cref="StripeException">None of them signed it, or it is too old.</exception>
    private static Event ReadSignedEvent(string payload, string signature, IReadOnlyList<string> secrets)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                return EventUtility.ConstructEvent(payload, signature, secrets[i], throwOnApiVersionMismatch: false);
            }
            catch (StripeException) when (i < secrets.Count - 1)
            {
                // Another endpoint's secret can still match
            }
        }
    }
}
