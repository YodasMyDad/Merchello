using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Quickpay.Models;

namespace Merchello.Core.Payments.Providers.Quickpay;

public partial class QuickpayPaymentProvider : IPaymentCaptureProvider
{
    /// <remarks>Quickpay documents no key: https://learn.quickpay.net/tech-talk/api/services/</remarks>
    public TimeSpan? CaptureKeyLifetime => null;

    /// <inheritdoc />
    public async Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (_config is not { BasicAuthCredentials: { } credentials })
        {
            return PaymentCaptureLookup.Unknown;
        }

        var (payment, _, _, _) = await FetchPaymentAsync(request.TransactionId, credentials, cancellationToken);
        var currency = string.IsNullOrWhiteSpace(payment?.Currency) ? request.CurrencyCode : payment.Currency;
        if (payment?.Operations is not { Count: > 0 } operations || string.IsNullOrWhiteSpace(currency))
        {
            return PaymentCaptureLookup.Unknown;
        }

        var sent = operations
            .Where(operation => string.Equals(operation.Type, "capture", StringComparison.OrdinalIgnoreCase))
            .OrderBy(operation => operation.Id)
            .ToList();
        var captures = sent
            .Where(operation => operation.Pending || string.Equals(operation.QpStatusCode, ApprovedStatusCode, StringComparison.Ordinal))
            .ToList();
        return captures.Count == 0
            ? sent.All(IsRefusedOperation) ? PaymentCaptureLookup.Nothing : PaymentCaptureLookup.Unknown
            : PaymentCaptureLookup.Captured(
                currencyService.FromMinorUnits(captures.Sum(operation => operation.Amount), currency.Trim().ToUpperInvariant()),
                $"{request.TransactionId}:{captures[^1].Id}",
                captures.Any(operation => operation.Pending));
    }

    /// <summary>
    /// 4xxxx is a refusal. 5xxxx is an error at Quickpay or at the bank, which may have captured already.
    /// See https://learn.quickpay.net/tech-talk/appendixes/errors/
    /// </summary>
    private static bool IsRefusedOperation(QuickpayOperation operation) =>
        operation.QpStatusCode?.StartsWith('4') == true;
}
