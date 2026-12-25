using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Quickpay.Models;

namespace Merchello.Core.Payments.Providers.Quickpay;

public partial class QuickpayPaymentProvider
{
    /// <summary>"Authorization expired": https://learn.quickpay.net/tech-talk/appendixes/errors/</summary>
    private const string AuthorizationExpiredStatusCode = "40002";

    /// <summary>
    /// What became of the payment after all its operations, or null when nothing was ever approved. A callback has every
    /// operation so far: https://learn.quickpay.net/tech-talk/api/callback/
    /// </summary>
    private (WebhookEventType EventType, decimal Amount, bool IsAuthorizedOnly)? ReadPaymentState(QuickpayPaymentResponse payment, string currency)
    {
        var operations = payment.Operations?.Where(o => !o.Pending).ToList() ?? [];
        var captured = operations.Where(o => IsOperation(o, "capture") && IsApproved(o)).Sum(o => o.Amount);
        if (captured > 0)
        {
            return (WebhookEventType.PaymentCompleted, currencyService.FromMinorUnits(captured, currency), false);
        }

        if (operations.LastOrDefault(o => IsOperation(o, "authorize") && IsApproved(o)) is not { } authorization)
        {
            return null;
        }

        var hasEnded = operations.Any(o =>
            (IsOperation(o, "cancel") && IsApproved(o)) ||
            (IsOperation(o, "capture") && o.QpStatusCode == AuthorizationExpiredStatusCode));
        return (
            hasEnded ? WebhookEventType.PaymentCancelled : WebhookEventType.PaymentCompleted,
            currencyService.FromMinorUnits(authorization.Amount, currency),
            !hasEnded);
    }

    private static bool IsOperation(QuickpayOperation operation, string type) =>
        string.Equals(operation.Type?.Trim(), type, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Quickpay documents no message for the end of a chargeback, so staff have to look there. This is shown with the hold.
    /// </summary>
    private static string DescribeChargeback(string? message) =>
        $"{(string.IsNullOrWhiteSpace(message) ? null : $"{message.Trim()}. ")}Quickpay does not tell the shop how a chargeback ends. Look it up in the Quickpay manager.";

    private static bool IsApproved(QuickpayOperation operation) =>
        string.Equals(operation.QpStatusCode, ApprovedStatusCode, StringComparison.Ordinal);
}
