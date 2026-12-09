using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Authorization.Services;

/// <summary>
/// Evaluates refund requests against a backoffice user's effective store-currency refund cap.
/// </summary>
public sealed class RefundAuthorizationService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloPermissionEvaluator permissionEvaluator,
    ICurrencyService currencyService,
    IExchangeRateCache exchangeRateCache,
    IOptions<MerchelloSettings> merchelloSettings,
    IOptionsMonitor<MerchelloAuthorizationOptions> authorizationOptions,
    ILogger<RefundAuthorizationService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null) : IRefundAuthorizationService
{
    public async Task<RefundAuthorizationDecision> AuthorizeRefundAsync(
        AuthorizeRefundParameters parameters,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(parameters.User);

        var authOptions = authorizationOptions.CurrentValue;
        var explicitCap = permissionEvaluator.GetExplicitRefundCap(parameters.User);
        var runtimeSettings = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;
        var defaultStoreCurrency = !string.IsNullOrWhiteSpace(runtimeSettings?.Merchello.StoreCurrencyCode)
            ? runtimeSettings.Merchello.StoreCurrencyCode
            : merchelloSettings.Value.StoreCurrencyCode;

        Payment? originalPayment;
        Invoice? invoice;
        List<Payment> invoiceRefunds;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (originalPayment, invoice, invoiceRefunds) = await scope.ExecuteWithContextAsync(async db =>
            {
                var payment = await db.Payments
                    .AsNoTracking()
                    .Include(p => p.Refunds)
                    .FirstOrDefaultAsync(p => p.Id == parameters.PaymentId, ct);

                if (payment == null)
                {
                    return ((Payment?)null, (Invoice?)null, new List<Payment>());
                }

                var inv = await db.Invoices
                    .AsNoTracking()
                    .FirstOrDefaultAsync(i => i.Id == payment.InvoiceId, ct);

                var refunds = await db.Payments
                    .AsNoTracking()
                    .Where(p => p.InvoiceId == payment.InvoiceId &&
                                (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund) &&
                                (p.PaymentSuccess || p.CaptureStatus != PaymentCaptureStatus.Voided))
                    .ToListAsync(ct);

                return (payment, inv, refunds);
            });
            scope.Complete();
        }

        var storeCurrencyCode = !string.IsNullOrWhiteSpace(invoice?.StoreCurrencyCode)
            ? invoice.StoreCurrencyCode
            : defaultStoreCurrency;
        var storeCurrencySymbol = currencyService.GetCurrency(storeCurrencyCode).Symbol;

        if (!explicitCap.CanRefund)
        {
            if (authOptions.EnforcementMode == MerchelloAuthorizationEnforcementMode.AuditOnly)
            {
                logger.LogWarning(
                    "[AuditOnly] User {UserKey} ({UserName}) lacks '{Permission}' for payment {PaymentId}; allowing request in AuditOnly mode.",
                    parameters.User.Key,
                    parameters.User.Username,
                    MerchelloPermissions.Payments.Refund,
                    parameters.PaymentId);

                return new RefundAuthorizationDecision
                {
                    IsAllowed = true,
                    AllowedByAuditMode = true,
                    StoreCurrencyCode = storeCurrencyCode,
                    StoreCurrencySymbol = storeCurrencySymbol,
                    EffectiveCap = EffectiveRefundCap.Unlimited
                };
            }

            return new RefundAuthorizationDecision
            {
                IsAllowed = false,
                DenialReason = "You do not have permission to process refunds.",
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = explicitCap
            };
        }

        if (originalPayment == null)
        {
            // Payment not found will be handled as 404 by the downstream payment service/controller.
            return new RefundAuthorizationDecision
            {
                IsAllowed = true,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = explicitCap
            };
        }

        var paymentCurrency = string.IsNullOrWhiteSpace(originalPayment.CurrencyCode)
            ? storeCurrencyCode
            : originalPayment.CurrencyCode;

        var existingPaymentRefunds = currencyService.Round(
            originalPayment.Refunds?.Where(r => r.PaymentSuccess).Sum(r => Math.Abs(r.Amount)) ?? 0m,
            paymentCurrency);
        var refundableAmount = currencyService.Round(
            Math.Max(0m, originalPayment.Amount - existingPaymentRefunds),
            paymentCurrency);
        var requestedPresentmentAmount = currencyService.Round(
            parameters.RequestedAmount ?? refundableAmount,
            paymentCurrency);

        var requestedAmountInStoreCurrency = await CalculateRefundAmountInStoreCurrencyAsync(
            requestedPresentmentAmount,
            paymentCurrency,
            storeCurrencyCode,
            originalPayment,
            invoice,
            ct);

        var existingRefundedInStoreCurrency = await CalculateExistingInvoiceRefundsInStoreCurrencyAsync(
            invoiceRefunds,
            storeCurrencyCode,
            originalPayment,
            invoice,
            ct);

        if (explicitCap.IsUnlimited || !explicitCap.MaxRefundAmount.HasValue)
        {
            return new RefundAuthorizationDecision
            {
                IsAllowed = true,
                RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = explicitCap
            };
        }

        if (!requestedAmountInStoreCurrency.HasValue)
        {
            const string conversionFailure =
                "Unable to convert refund amount to store currency to verify your refund limit.";

            if (authOptions.EnforcementMode == MerchelloAuthorizationEnforcementMode.AuditOnly)
            {
                logger.LogWarning(
                    "[AuditOnly] User {UserKey} ({UserName}) refund cap check failed currency conversion ({PaymentCurrency} -> {StoreCurrency}) for payment {PaymentId}.",
                    parameters.User.Key,
                    parameters.User.Username,
                    paymentCurrency,
                    storeCurrencyCode,
                    parameters.PaymentId);

                return new RefundAuthorizationDecision
                {
                    IsAllowed = true,
                    AllowedByAuditMode = true,
                    DenialReason = conversionFailure,
                    ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency,
                    StoreCurrencyCode = storeCurrencyCode,
                    StoreCurrencySymbol = storeCurrencySymbol,
                    EffectiveCap = explicitCap
                };
            }

            return new RefundAuthorizationDecision
            {
                IsAllowed = false,
                DenialReason = conversionFailure,
                ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = explicitCap
            };
        }

        var maxCap = currencyService.Round(explicitCap.MaxRefundAmount.Value, storeCurrencyCode);
        var evaluatedAmount = explicitCap.EnforcePerInvoiceCumulative
            ? currencyService.Round(existingRefundedInStoreCurrency + requestedAmountInStoreCurrency.Value, storeCurrencyCode)
            : requestedAmountInStoreCurrency.Value;

        if (evaluatedAmount <= maxCap)
        {
            return new RefundAuthorizationDecision
            {
                IsAllowed = true,
                RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = explicitCap
            };
        }

        var formattedMaxCap = currencyService.FormatAmount(maxCap, storeCurrencyCode);
        var formattedRequested = currencyService.FormatAmount(requestedAmountInStoreCurrency.Value, storeCurrencyCode);
        var denialReason = explicitCap.EnforcePerInvoiceCumulative && existingRefundedInStoreCurrency > 0m
            ? $"Cumulative refunds on this invoice ({currencyService.FormatAmount(evaluatedAmount, storeCurrencyCode)}, including {currencyService.FormatAmount(existingRefundedInStoreCurrency, storeCurrencyCode)} already refunded) exceed your refund limit of {formattedMaxCap} ({storeCurrencyCode})."
            : $"Requested refund of {formattedRequested} ({storeCurrencyCode}) exceeds your refund limit of {formattedMaxCap} ({storeCurrencyCode}).";

        if (authOptions.EnforcementMode == MerchelloAuthorizationEnforcementMode.AuditOnly)
        {
            logger.LogWarning(
                "[AuditOnly] User {UserKey} ({UserName}) exceeded refund limit for payment {PaymentId}: {Reason}",
                parameters.User.Key,
                parameters.User.Username,
                parameters.PaymentId,
                denialReason);

            return new RefundAuthorizationDecision
            {
                IsAllowed = true,
                AllowedByAuditMode = true,
                DenialReason = denialReason,
                RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = explicitCap
            };
        }

        logger.LogInformation(
            "Denied refund for user {UserKey} ({UserName}) on payment {PaymentId}: {Reason}",
            parameters.User.Key,
            parameters.User.Username,
            parameters.PaymentId,
            denialReason);

        return new RefundAuthorizationDecision
        {
            IsAllowed = false,
            DenialReason = denialReason,
            RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
            ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency,
            StoreCurrencyCode = storeCurrencyCode,
            StoreCurrencySymbol = storeCurrencySymbol,
            EffectiveCap = explicitCap
        };
    }

    private async Task<decimal?> CalculateRefundAmountInStoreCurrencyAsync(
        decimal presentmentAmount,
        string paymentCurrency,
        string storeCurrencyCode,
        Payment originalPayment,
        Invoice? invoice,
        CancellationToken ct)
    {
        if (string.Equals(paymentCurrency, storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return currencyService.Round(presentmentAmount, storeCurrencyCode);
        }

        if (invoice?.PricingExchangeRate is > 0m)
        {
            return currencyService.Round(presentmentAmount * invoice.PricingExchangeRate.Value, storeCurrencyCode);
        }

        if (originalPayment.Amount > 0m && originalPayment.AmountInStoreCurrency.HasValue)
        {
            var impliedRate = originalPayment.AmountInStoreCurrency.Value / originalPayment.Amount;
            if (impliedRate > 0m)
            {
                return currencyService.Round(presentmentAmount * impliedRate, storeCurrencyCode);
            }
        }

        if (invoice is { Total: > 0m, TotalInStoreCurrency: > 0m })
        {
            var impliedInvoiceRate = invoice.TotalInStoreCurrency.Value / invoice.Total;
            if (impliedInvoiceRate > 0m)
            {
                return currencyService.Round(presentmentAmount * impliedInvoiceRate, storeCurrencyCode);
            }
        }

        var liveRate = await exchangeRateCache.GetRateAsync(paymentCurrency, storeCurrencyCode, ct);
        if (liveRate is > 0m)
        {
            return currencyService.Round(presentmentAmount * liveRate.Value, storeCurrencyCode);
        }

        return null;
    }

    private async Task<decimal> CalculateExistingInvoiceRefundsInStoreCurrencyAsync(
        List<Payment> invoiceRefunds,
        string storeCurrencyCode,
        Payment originalPayment,
        Invoice? invoice,
        CancellationToken ct)
    {
        if (invoiceRefunds.Count == 0)
        {
            return 0m;
        }

        var total = 0m;
        foreach (var refund in invoiceRefunds)
        {
            if (refund.AmountInStoreCurrency.HasValue)
            {
                total += Math.Abs(refund.AmountInStoreCurrency.Value);
                continue;
            }

            var refundCurrency = string.IsNullOrWhiteSpace(refund.CurrencyCode)
                ? storeCurrencyCode
                : refund.CurrencyCode;
            var converted = await CalculateRefundAmountInStoreCurrencyAsync(
                Math.Abs(refund.Amount),
                refundCurrency,
                storeCurrencyCode,
                originalPayment,
                invoice,
                ct);

            if (converted.HasValue)
            {
                total += converted.Value;
            }
        }

        return currencyService.Round(total, storeCurrencyCode);
    }
}
