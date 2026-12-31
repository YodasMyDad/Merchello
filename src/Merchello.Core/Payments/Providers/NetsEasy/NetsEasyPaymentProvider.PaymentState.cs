using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Providers.NetsEasy;

public partial class NetsEasyPaymentProvider
{
    /// <summary>
    /// Events about the payment itself. They arrive in any order and more than once, and each has the amount of one
    /// charge, so the summary of the payment is asked for:
    /// https://developer.nexigroup.com/nexi-checkout/en-EU/docs/track-events-using-webhooks/
    /// </summary>
    private static bool IsPaymentStateEvent(string eventName) => eventName is
        "payment.charge.created" or "payment.charge.failed" or
        "payment.reservation.created" or "payment.reservation.failed" or
        "payment.checkout.completed" or
        "payment.cancel.created";

    /// <summary>Version 2 of an event means the same and only has other fields.</summary>
    private static string NormalizeEventName(string eventName)
    {
        var name = eventName.Trim().ToLowerInvariant();
        return name.EndsWith(".v2", StringComparison.Ordinal) ? name[..^3] : name;
    }

    private static bool IsHandledEvent(string eventName) =>
        IsPaymentStateEvent(eventName) || eventName is "payment.refund.completed" or "payment.refund.failed";

    /// <returns>Null when nothing was ever reserved or charged.</returns>
    private (WebhookEventType EventType, decimal? Amount, bool IsAuthorizedOnly)? ReadPaymentState(NetsEasyPaymentSummary summary, string currency)
    {
        if (summary.ChargedAmount > 0)
        {
            return (WebhookEventType.PaymentCompleted, currencyService.FromMinorUnits(summary.ChargedAmount, currency), false);
        }

        if (summary.ReservedAmount > summary.CancelledAmount)
        {
            return (WebhookEventType.PaymentCompleted, currencyService.FromMinorUnits(summary.ReservedAmount - summary.CancelledAmount, currency), true);
        }

        return summary.CancelledAmount > 0
            ? (WebhookEventType.PaymentCancelled, currencyService.FromMinorUnits(summary.CancelledAmount, currency), false)
            : null;
    }
}
