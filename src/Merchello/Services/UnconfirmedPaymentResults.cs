using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;

namespace Merchello.Services;

/// <summary>
/// Shared wording and results for payment attempts whose outcome the gateway never confirmed. The shopper may have
/// been charged, so these never read as a decline and callers keep split-tender gift card holds.
/// </summary>
internal static class UnconfirmedPaymentResults
{
    internal const string Status = "unconfirmed";

    internal const string Message =
        "We couldn't confirm your payment and you may have been charged. Please check your bank or email before trying again.";

    internal static bool IsUnconfirmed(Payment? result) =>
        result?.PaymentResult is { Success: false, IsTransientFailure: true };

    internal static ProcessPaymentResultDto Create(Guid invoiceId) => new()
    {
        Success = false,
        InvoiceId = invoiceId,
        Status = Status,
        ErrorMessage = Message
    };
}
