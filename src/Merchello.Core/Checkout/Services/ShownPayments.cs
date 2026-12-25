using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// The payments and refunds of an order and what the customer still has to pay, for the confirmation and order status pages.
/// </summary>
internal sealed record ShownPayments(List<ShownPaymentDto> Payments, string? PaymentMethod, decimal Refunded, decimal AmountDue)
{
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
        return new ShownPayments(
            payments,
            methods.Length > 0 ? methods : null,
            (invoice.Payments ?? [])
                .Where(p => p is { PaymentType: PaymentType.Refund or PaymentType.PartialRefund, PaymentSuccess: true })
                .Sum(p => Math.Abs(p.Amount)),
            isSettled ? 0m : Math.Max(0m, status!.BalanceDue - status.TotalAuthorized));
    }
}
