using Merchello.Core.Accounting.Services.Interfaces;

namespace Merchello.Services;

/// <summary>
/// Staff can cancel an order in the moment its shopper pays. A gateway payment is refused then, but gift cards and a free
/// order go through no gateway, so checkout asks here afterwards. Otherwise the shopper hears that a cancelled order is placed.
/// </summary>
internal static class OrderCancelledWhilePaying
{
    internal const string Message =
        "The store changed or cancelled this order while you were paying. You haven't been charged. Please reload the page, or open your payment link again.";

    /// <summary>
    /// Makes a redemption fail when it paid the whole order and that was cancelled meanwhile. The caller then gives the gift
    /// cards their money back. When something is left to pay, the payment itself is refused.
    /// </summary>
    internal static async Task<(bool Success, decimal RemainingBalanceDue, string? ErrorMessage)> UnlessCancelledAsync(
        this Task<(bool Success, decimal RemainingBalanceDue, string? ErrorMessage)> redemption,
        IInvoiceService invoiceService,
        Guid invoiceId)
    {
        var outcome = await redemption;
        return outcome is { Success: true, RemainingBalanceDue: <= 0m } && await IsCancelledAsync(invoiceService, invoiceId)
            ? (false, outcome.RemainingBalanceDue, Message)
            : outcome;
    }

    internal static async Task<bool> IsCancelledAsync(IInvoiceService invoiceService, Guid invoiceId) =>
        await invoiceService.GetInvoiceAsync(invoiceId, CancellationToken.None) is { IsCancelled: true };
}
