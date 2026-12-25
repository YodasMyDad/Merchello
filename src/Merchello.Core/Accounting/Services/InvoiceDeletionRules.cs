using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Which invoices must not be deleted, because the customer's money would no longer be visible to staff.
/// </summary>
internal static class InvoiceDeletionRules
{
    /// <param name="payments">All payments of the invoice, with the refunds.</param>
    /// <returns>Why the invoice cannot be deleted and what to do first, or null.</returns>
    internal static string? GetRefusal(IEnumerable<Payment>? payments)
    {
        var successful = (payments ?? []).Where(p => p.PaymentSuccess && p.CaptureStatus != PaymentCaptureStatus.Voided).ToList();
        if (successful.FirstOrDefault(p => p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Authorized) is { } authorized)
        {
            return $"A payment via {authorized.PaymentProviderAlias} is authorized but not captured. Void it on the order first. If the payment provider no longer accepts that, the order lets you confirm that you voided it yourself.";
        }

        var held = successful.Sum(p => p.PaymentType == PaymentType.Payment ? p.Amount : -Math.Abs(p.Amount));
        return held > 0m
            ? "The order has a payment that was not refunded. Refund it first. For a test order, a mistake, or money you gave back yourself, choose a manual refund: that only records it."
            : null;
    }

    internal static string DescribeStillLive(IEnumerable<PaymentLinkReference> links) =>
        $"The customer could still pay with a payment link, because {string.Join(", ", links.Select(l => l.ProviderDisplayName ?? l.ProviderAlias).Distinct())} did not close it. Close it there, confirm that on the order, then delete the order.";
}
