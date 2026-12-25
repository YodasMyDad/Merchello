using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// What screens, statements and reports say about the balance of an invoice.
/// </summary>
internal static class InvoiceBalanceRule
{
    /// <summary>Whether nothing is asked for any more.</summary>
    internal static bool IsSettled(PaymentStatusDetails status) =>
        status.Status is InvoicePaymentStatus.Paid or InvoicePaymentStatus.Refunded or InvoicePaymentStatus.ChargedBack ||
        status.TotalChargedBack > 0m ||
        status.BalanceDue <= 0m;

    /// <summary>Whether the due date has passed and money is still asked for.</summary>
    internal static bool IsOverdue(Invoice invoice, PaymentStatusDetails status) =>
        !invoice.IsCancelled && invoice.DueDate < DateTime.UtcNow && !IsSettled(status);

    /// <returns>The classification, its CSS class, and the label of the balance row (empty: no row).</returns>
    internal static (string Status, string CssClass, string Label) Describe(Invoice invoice, PaymentStatusDetails status) =>
        invoice.IsCancelled ? ("Cancelled", "balanced", "")
        : status.Status == InvoicePaymentStatus.ChargedBack ? (Constants.StatusLabels.Payment.ChargedBack, "balanced", "")
        : status.Status == InvoicePaymentStatus.Refunded ? ("Refunded", "balanced", "")
        : status.CreditDue > 0m ? ("Overpaid", "overpaid", "Credit Due")
        : IsSettled(status) ? ("Balanced", "balanced", "")
        : ("Underpaid", "underpaid", "Balance Due");
}
