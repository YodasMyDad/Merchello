using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// The payments and refunds of an order and what the customer still has to pay, for the confirmation and order status pages,
/// the order e-mails and the invoice documents.
/// </summary>
internal sealed record ShownPayments(List<ShownPaymentDto> Payments, string? PaymentMethod, decimal Refunded, decimal AmountDue)
{
    /// <summary>One ordinary payment needs no rows while nothing is due: it is the total. The two pages have the same rule.</summary>
    public bool HasRows => Payments.Count > 1 || Payments.Any(p => p.IsGiftCard) || (Payments.Count > 0 && AmountDue > 0m);

    /// <summary>The same, for callers that have not asked for the payment status yet.</summary>
    public static ShownPayments For(Invoice invoice, IPaymentService? paymentService, string currencyCode, Func<decimal, string> format) =>
        For(
            invoice,
            paymentService?.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = invoice.Payments ?? [],
                InvoiceTotal = invoice.Total,
                CurrencyCode = currencyCode
            }),
            format);

    /// <param name="invoice">The invoice with its payments.</param>
    /// <param name="status">What <c>CalculatePaymentStatus</c> says about them, or null when it cannot be asked.</param>
    /// <param name="format">Writes an amount in the currency of the invoice.</param>
    public static ShownPayments For(Invoice invoice, PaymentStatusDetails? status, Func<decimal, string> format)
    {
        var payments = (invoice.Payments ?? [])
            .Where(p => p is { PaymentType: PaymentType.Payment, PaymentSuccess: true, Amount: > 0m } &&
                        p.CaptureStatus != PaymentCaptureStatus.Voided)
            .OrderBy(p => p.DateCreated)
            .Select(p =>
            {
                var isGiftCard = string.Equals(p.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase);
                return new ShownPaymentDto
                {
                    Label = !string.IsNullOrWhiteSpace(p.PaymentMethod) ? p.PaymentMethod : isGiftCard ? "Gift Card" : p.PaymentProviderAlias ?? string.Empty,
                    Amount = p.Amount,
                    FormattedAmount = format(p.Amount),
                    IsGiftCard = isGiftCard
                };
            })
            .ToList();
        var methods = string.Join(", ", payments.Select(p => p.Label).Where(l => l.Length > 0).Distinct());

        // An approved amount that the shop has yet to capture is not asked for again
        var isSettled = invoice.IsCancelled || status == null || InvoiceBalanceRule.IsSettled(status);
        var amountDue = isSettled ? 0m : Math.Max(0m, status!.BalanceDue - status.TotalAuthorized);
        var refunded = (invoice.Payments ?? [])
            .Where(p => p is { PaymentType: PaymentType.Refund or PaymentType.PartialRefund, PaymentSuccess: true })
            .Sum(p => Math.Abs(p.Amount));
        if (amountDue > 0m)
        {
            // A refund that the customer need not pay back is not in the amount due, and the rows have to lead to that amount
            refunded = Math.Max(0m, refunded - status!.RefundedNotOwed);
        }

        return new ShownPayments(payments, methods.Length > 0 ? methods : null, refunded, amountDue);
    }
}
