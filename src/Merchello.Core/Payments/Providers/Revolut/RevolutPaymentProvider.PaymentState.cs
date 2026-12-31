using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Revolut.Models;

namespace Merchello.Core.Payments.Providers.Revolut;

public partial class RevolutPaymentProvider
{
    /// <summary>
    /// The other types are refund, chargeback, chargeback_reversal and credit_reimbursement:
    /// https://github.com/revolut-engineering/revolut-openapi (merchant-2024-09-01.yaml)
    /// </summary>
    private static bool IsPaymentOrder(RevolutOrderResponse order) =>
        string.IsNullOrWhiteSpace(order.Type) || order.Type.Trim().ToLowerInvariant() is "payment" or "payment_request";

    /// <summary>
    /// The state of the order decides, because events are not sent in order and an order can be paid after an attempt was
    /// declined.
    /// </summary>
    private static (WebhookEventType EventType, bool IsAuthorizedOnly) ReadPaymentState(string? orderState, WebhookEventType eventType) =>
        orderState switch
        {
            "completed" => (WebhookEventType.PaymentCompleted, false),
            "authorised" or "authorized" => (WebhookEventType.PaymentCompleted, true),
            "processing" => (WebhookEventType.Unknown, false),
            "cancelled" or "canceled" => (WebhookEventType.PaymentCancelled, false),
            "failed" => (WebhookEventType.PaymentFailed, false),
            // Pending: the shopper can still pay, so only the attempt has ended
            _ => (eventType, false)
        };
}
