using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Applies the rules of <see cref="LatePaymentHandler.GetPaymentHold"/> to payment links, with an explanation for staff.
/// </summary>
internal static class PaymentLinkHolds
{
    /// <param name="basketInvoices">The invoice and the others of its basket, with their payments.</param>
    /// <param name="nowUtc">The current time.</param>
    internal static PaymentLinkHold? Get(IReadOnlyCollection<Invoice> basketInvoices, DateTime nowUtc)
    {
        var invoices = basketInvoices.Where(i => !i.IsDeleted && !WaitsOnlyForPurchaseOrder(i)).ToList();
        if (LatePaymentHandler.GetPaymentHold(invoices, nowUtc) is not { } hold)
        {
            return null;
        }

        var reason = hold.MessageKey switch
        {
            "checkout.paymentAlreadyReceived" => PaymentLinkHoldReason.PaidElsewhere,
            "checkout.paymentNeedsCheck" => PaymentLinkHoldReason.NeedsCheck,
            _ => hold.CanPayAnotherWay ? PaymentLinkHoldReason.Unconfirmed : PaymentLinkHoldReason.InProgress
        };
        var invoice = invoices.FirstOrDefault(i => reason switch
        {
            PaymentLinkHoldReason.PaidElsewhere => i.IsCancelled && LatePaymentHandler.GetHeldGatewayMoney(i.Payments) > 0m,
            PaymentLinkHoldReason.NeedsCheck => PaymentAttempts.IsUnsettled(i),
            _ => InFlightPayment.IsMarked(i) || PaymentAttempts.HasUnresolved(i)
        });
        var provider = reason == PaymentLinkHoldReason.PaidElsewhere
            ? invoice?.Payments?.FirstOrDefault(p => p.PaymentSuccess)?.PaymentProviderAlias
            : invoice == null ? null : InFlightPayment.GetProviderAlias(invoice);
        return new PaymentLinkHold
        {
            HoldId = CreateId(invoices),
            Reason = reason,
            ProviderAlias = provider,
            InvoiceNumber = invoice?.InvoiceNumber,
            Message = Describe(reason, provider ?? "The payment provider", invoice?.InvoiceNumber)
        };
    }

    /// <summary>
    /// Lets the order be paid again although an earlier payment was never confirmed, because a member of staff says so.
    /// </summary>
    /// <returns>The hold that remains, or null.</returns>
    internal static PaymentLinkHold? Release(IReadOnlyCollection<Invoice> basketInvoices, Guid? staffId, string staffName, DateTime nowUtc)
    {
        var noteCounts = basketInvoices.ToDictionary(i => i, i => i.Notes.Count);
        if (LatePaymentHandler.ReleasePaymentHold(basketInvoices, nowUtc) != null)
        {
            return Get(basketInvoices, nowUtc);
        }

        // Those notes say that the customer chose this
        foreach (var note in basketInvoices.SelectMany(i => i.Notes.Skip(noteCounts[i])))
        {
            note.AuthorId = staffId;
            note.Author = staffName;
            note.Description = note.Description?.Replace("so the customer chose to pay another way", $"and {staffName} allowed another payment", StringComparison.Ordinal);
        }

        return null;
    }

    /// <summary>
    /// Whether the only payment in flight is a purchase order. The marker keeps the basket from being ordered twice, but
    /// no provider is charging anything: the customer pays later, for example with a link.
    /// </summary>
    private static bool WaitsOnlyForPurchaseOrder(Invoice invoice) =>
        invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.AcceptedWithoutPayment) &&
        string.Equals(InFlightPayment.GetProviderAlias(invoice), Constants.PaymentProviders.Aliases.Manual, StringComparison.OrdinalIgnoreCase) &&
        !PaymentAttempts.HasOpenElsewhere(invoice, Constants.PaymentProviders.Aliases.Manual) &&
        !(invoice.IsCancelled && LatePaymentHandler.GetHeldGatewayMoney(invoice.Payments) > 0m);

    private static string CreateId(IEnumerable<Invoice> invoices)
    {
        var parts = invoices
            .OrderBy(i => i.Id)
            .Select(i => string.Join('|', (object?[])
            [
                i.Id,
                i.ExtendedData.GetValueOrDefault(PaymentAttempts.Key)?.UnwrapJsonElement(),
                i.ExtendedData.GetValueOrDefault(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc)?.UnwrapJsonElement(),
                i.ExtendedData.GetValueOrDefault(Constants.ExtendedDataKeys.PendingPaymentTransactionId)?.UnwrapJsonElement()
            ]));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))))[..32];
    }

    private static string Describe(PaymentLinkHoldReason reason, string provider, string? invoiceNumber) => reason switch
    {
        PaymentLinkHoldReason.PaidElsewhere =>
            $"The same basket was already paid on order {invoiceNumber}, which is cancelled. Refund that payment first, or the customer pays twice.",
        PaymentLinkHoldReason.NeedsCheck =>
            $"{provider} took a payment for order {invoiceNumber} that could not be matched. Check it there, then record it or refund it.",
        PaymentLinkHoldReason.Unconfirmed =>
            $"A payment via {provider} for order {invoiceNumber} was never confirmed, so the customer could pay twice. Check {provider} first. If it was not paid there, allow another payment.",
        _ =>
            $"A payment via {provider} for order {invoiceNumber} is still being processed. Wait 15 minutes, then look again."
    };
}
