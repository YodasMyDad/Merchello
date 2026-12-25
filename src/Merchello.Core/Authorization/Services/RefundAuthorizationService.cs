using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models.Membership;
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
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IRefundAuthorizationService
{
    /// <inheritdoc />
    public bool HasRefundLimit(IUser user) =>
        authorizationOptions.CurrentValue.EnforcementMode != MerchelloAuthorizationEnforcementMode.AuditOnly &&
        permissionEvaluator.GetExplicitRefundCap(user) is { IsUnlimited: false };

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
        List<Payment> invoicePayments;
        List<Payment> invoiceRefunds;
        List<Return> storeCreditReturns;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (originalPayment, invoice, invoicePayments, invoiceRefunds, storeCreditReturns) = await scope.ExecuteWithContextAsync(async db =>
            {
                var payment = await db.Payments
                    .AsNoTracking()
                    .Include(p => p.Refunds)
                    .FirstOrDefaultAsync(p => p.Id == parameters.PaymentId, ct);

                if (payment == null)
                {
                    return ((Payment?)null, (Invoice?)null, new List<Payment>(), new List<Payment>(), new List<Return>());
                }

                var inv = await db.Invoices
                    .AsNoTracking()
                    .FirstOrDefaultAsync(i => i.Id == payment.InvoiceId, ct);

                var allInvPayments = await db.Payments
                    .AsNoTracking()
                    .Where(p => p.InvoiceId == payment.InvoiceId &&
                                (p.PaymentSuccess || p.CaptureStatus != PaymentCaptureStatus.Voided))
                    .ToListAsync(ct);

                var refunds = allInvPayments
                    .Where(p => p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund)
                    .ToList();

                var creditReturns = await db.Returns
                    .AsNoTracking()
                    .Where(r => r.InvoiceId == payment.InvoiceId &&
                                r.Status == ReturnStatus.Completed &&
                                r.GiftCardId != null &&
                                r.RefundPaymentId == null)
                    .ToListAsync(ct);

                return (payment, inv, allInvPayments, refunds, creditReturns);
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
        // A refund without a clear answer counts as made
        var openRefunds = RefundAttempts.GetOpen(invoice).Where(a => a.Key != parameters.ExceptRefundKey).ToList();
        var paymentRefundable = currencyService.Round(
            Math.Max(0m, originalPayment.Amount - existingPaymentRefunds - openRefunds.Where(a => a.PaymentId == originalPayment.Id).Sum(a => a.Amount)),
            paymentCurrency);

        // Mirror PaymentService.CalculateRefundableCeilingAsync so null RequestedAmount (full remaining refund)
        // never double-counts completed Store Credit RMAs or invoice-level reversals against refund caps.
        var refundableAmount = paymentRefundable;
        var invoiceCurrency = invoice?.CurrencyCode;
        var sameCurrency = string.IsNullOrWhiteSpace(invoiceCurrency) ||
                           string.Equals(invoiceCurrency, paymentCurrency, StringComparison.OrdinalIgnoreCase);
        if (paymentRefundable > 0m && sameCurrency && invoicePayments.Count > 0)
        {
            var invoiceTotalPaid = currencyService.Round(
                invoicePayments
                    .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Captured)
                    .Sum(p => p.Amount),
                paymentCurrency);
            if (invoiceTotalPaid > 0m)
            {
                var invoiceTotalReversed = currencyService.Round(
                    invoicePayments
                        .Where(p => p.PaymentSuccess && p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund or PaymentType.Chargeback)
                        .Sum(p => Math.Abs(p.Amount)),
                    paymentCurrency);
                var priorStoreCreditSettled = currencyService.Round(
                    storeCreditReturns.Sum(r => r.RefundAmount),
                    paymentCurrency);
                var invoiceNetRemaining = currencyService.Round(
                    Math.Max(0m, invoiceTotalPaid - invoiceTotalReversed - priorStoreCreditSettled - openRefunds.Sum(a => a.Amount)),
                    paymentCurrency);
                refundableAmount = Math.Min(paymentRefundable, invoiceNetRemaining);
            }
        }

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
            storeCreditReturns,
            [.. openRefunds, .. RefundAttempts.GetStatedNotMade(invoice, parameters.User.Key)],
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
                ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency ?? 0m,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = explicitCap
            };
        }

        var defaultCapCurrency = await ResolveDefaultCapCurrencyAsync(defaultStoreCurrency, ct);
        var resolvedCap = await ResolveEffectiveCapInStoreCurrencyAsync(
            explicitCap,
            defaultCapCurrency,
            storeCurrencyCode,
            ct);

        if (resolvedCap == null)
        {
            var sourceCapCurrency = !string.IsNullOrWhiteSpace(explicitCap.CurrencyCode)
                ? explicitCap.CurrencyCode.Trim().ToUpperInvariant()
                : defaultCapCurrency;
            var capConversionFailure =
                $"Unable to convert your refund limit from {sourceCapCurrency} to store currency ({storeCurrencyCode}).";

            if (authOptions.EnforcementMode == MerchelloAuthorizationEnforcementMode.AuditOnly)
            {
                logger.LogWarning(
                    "[AuditOnly] User {UserKey} ({UserName}) refund cap currency conversion ({CapCurrency} -> {StoreCurrency}) failed for payment {PaymentId}.",
                    parameters.User.Key,
                    parameters.User.Username,
                    sourceCapCurrency,
                    storeCurrencyCode,
                    parameters.PaymentId);

                return new RefundAuthorizationDecision
                {
                    IsAllowed = true,
                    AllowedByAuditMode = true,
                    DenialReason = capConversionFailure,
                    RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                    ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency ?? 0m,
                    StoreCurrencyCode = storeCurrencyCode,
                    StoreCurrencySymbol = storeCurrencySymbol,
                    EffectiveCap = explicitCap
                };
            }

            return new RefundAuthorizationDecision
            {
                IsAllowed = false,
                DenialReason = capConversionFailure,
                RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency ?? 0m,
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
                    ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency ?? 0m,
                    StoreCurrencyCode = storeCurrencyCode,
                    StoreCurrencySymbol = storeCurrencySymbol,
                    EffectiveCap = resolvedCap
                };
            }

            return new RefundAuthorizationDecision
            {
                IsAllowed = false,
                DenialReason = conversionFailure,
                ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency ?? 0m,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = resolvedCap
            };
        }

        if (resolvedCap.EnforcePerInvoiceCumulative && !existingRefundedInStoreCurrency.HasValue)
        {
            const string historicalConversionFailure =
                "Unable to convert existing refunds on this invoice to store currency to verify your cumulative refund limit.";

            if (authOptions.EnforcementMode == MerchelloAuthorizationEnforcementMode.AuditOnly)
            {
                logger.LogWarning(
                    "[AuditOnly] User {UserKey} ({UserName}) cumulative refund cap check failed converting existing refunds to {StoreCurrency} for payment {PaymentId}.",
                    parameters.User.Key,
                    parameters.User.Username,
                    storeCurrencyCode,
                    parameters.PaymentId);

                return new RefundAuthorizationDecision
                {
                    IsAllowed = true,
                    AllowedByAuditMode = true,
                    DenialReason = historicalConversionFailure,
                    RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                    ExistingRefundedInStoreCurrency = 0m,
                    StoreCurrencyCode = storeCurrencyCode,
                    StoreCurrencySymbol = storeCurrencySymbol,
                    EffectiveCap = resolvedCap
                };
            }

            return new RefundAuthorizationDecision
            {
                IsAllowed = false,
                DenialReason = historicalConversionFailure,
                RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                ExistingRefundedInStoreCurrency = 0m,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = resolvedCap
            };
        }

        var existingRefundedAmount = existingRefundedInStoreCurrency ?? 0m;
        var maxCap = currencyService.Round(resolvedCap.MaxRefundAmount!.Value, storeCurrencyCode);
        var evaluatedAmount = resolvedCap.EnforcePerInvoiceCumulative
            ? currencyService.Round(existingRefundedAmount + requestedAmountInStoreCurrency.Value, storeCurrencyCode)
            : requestedAmountInStoreCurrency.Value;

        if (evaluatedAmount <= maxCap)
        {
            return new RefundAuthorizationDecision
            {
                IsAllowed = true,
                RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                ExistingRefundedInStoreCurrency = existingRefundedAmount,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = resolvedCap
            };
        }

        var formattedMaxCap = currencyService.FormatAmount(maxCap, storeCurrencyCode);
        var formattedRequested = currencyService.FormatAmount(requestedAmountInStoreCurrency.Value, storeCurrencyCode);
        var denialReason = resolvedCap.EnforcePerInvoiceCumulative && existingRefundedAmount > 0m
            ? $"Cumulative refunds on this invoice ({currencyService.FormatAmount(evaluatedAmount, storeCurrencyCode)}, including {currencyService.FormatAmount(existingRefundedAmount, storeCurrencyCode)} already refunded) exceed your refund limit of {formattedMaxCap} ({storeCurrencyCode})."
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
                ExistingRefundedInStoreCurrency = existingRefundedAmount,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = resolvedCap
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
            ExistingRefundedInStoreCurrency = existingRefundedAmount,
            StoreCurrencyCode = storeCurrencyCode,
            StoreCurrencySymbol = storeCurrencySymbol,
            EffectiveCap = resolvedCap
        };
    }

    public async Task<RefundAuthorizationDecision> AuthorizeInvoiceSettlementAsync(
        AuthorizeInvoiceSettlementParameters parameters,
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

        Invoice? invoice;
        List<Payment> invoiceRefunds;
        List<Return> storeCreditReturns;
        Payment? referencePayment;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (invoice, invoiceRefunds, storeCreditReturns, referencePayment) = await scope.ExecuteWithContextAsync(async db =>
            {
                var inv = await db.Invoices
                    .AsNoTracking()
                    .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, ct);

                if (inv == null)
                {
                    return ((Invoice?)null, new List<Payment>(), new List<Return>(), (Payment?)null);
                }

                var refunds = await db.Payments
                    .AsNoTracking()
                    .Where(p => p.InvoiceId == inv.Id &&
                                (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund) &&
                                (p.PaymentSuccess || p.CaptureStatus != PaymentCaptureStatus.Voided))
                    .ToListAsync(ct);

                var creditReturns = await db.Returns
                    .AsNoTracking()
                    .Where(r => r.InvoiceId == inv.Id &&
                                r.Status == ReturnStatus.Completed &&
                                r.GiftCardId != null &&
                                r.RefundPaymentId == null)
                    .ToListAsync(ct);

                var refPay = await db.Payments
                    .AsNoTracking()
                    .Where(p => p.InvoiceId == inv.Id && p.PaymentType == PaymentType.Payment && p.PaymentSuccess)
                    .OrderByDescending(p => p.DateCreated)
                    .FirstOrDefaultAsync(ct);

                return (inv, refunds, creditReturns, refPay);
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
                    "[AuditOnly] User {UserKey} ({UserName}) lacks '{Permission}' for invoice {InvoiceId}; allowing settlement in AuditOnly mode.",
                    parameters.User.Key,
                    parameters.User.Username,
                    MerchelloPermissions.Payments.Refund,
                    parameters.InvoiceId);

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
                DenialReason = "You do not have permission to process refunds or store credit settlements.",
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = explicitCap
            };
        }

        var settlementCurrency = !string.IsNullOrWhiteSpace(parameters.CurrencyCode)
            ? parameters.CurrencyCode.Trim().ToUpperInvariant()
            : (!string.IsNullOrWhiteSpace(invoice?.CurrencyCode) ? invoice.CurrencyCode : storeCurrencyCode);

        var requestedPresentmentAmount = currencyService.Round(Math.Max(0m, parameters.RequestedAmount), settlementCurrency);
        var requestedAmountInStoreCurrency = await CalculateRefundAmountInStoreCurrencyAsync(
            requestedPresentmentAmount,
            settlementCurrency,
            storeCurrencyCode,
            referencePayment,
            invoice,
            ct);

        var existingRefundedInStoreCurrency = await CalculateExistingInvoiceRefundsInStoreCurrencyAsync(
            invoiceRefunds,
            storeCreditReturns,
            // The caller adds what returns may have refunded
            [
                .. RefundAttempts.GetOpen(invoice).Where(a => !RefundAttempts.IsReturnRefund(a.Key)),
                .. RefundAttempts.GetStatedNotMade(invoice, parameters.User.Key)
            ],
            storeCurrencyCode,
            referencePayment,
            invoice,
            ct);

        if (explicitCap.IsUnlimited || !explicitCap.MaxRefundAmount.HasValue)
        {
            return new RefundAuthorizationDecision
            {
                IsAllowed = true,
                RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency ?? 0m,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = explicitCap
            };
        }

        var defaultCapCurrency = await ResolveDefaultCapCurrencyAsync(defaultStoreCurrency, ct);
        var resolvedCap = await ResolveEffectiveCapInStoreCurrencyAsync(
            explicitCap,
            defaultCapCurrency,
            storeCurrencyCode,
            ct);

        if (resolvedCap == null)
        {
            var sourceCapCurrency = !string.IsNullOrWhiteSpace(explicitCap.CurrencyCode)
                ? explicitCap.CurrencyCode.Trim().ToUpperInvariant()
                : defaultCapCurrency;
            var capConversionFailure =
                $"Unable to convert your refund limit from {sourceCapCurrency} to store currency ({storeCurrencyCode}).";

            if (authOptions.EnforcementMode == MerchelloAuthorizationEnforcementMode.AuditOnly)
            {
                return new RefundAuthorizationDecision
                {
                    IsAllowed = true,
                    AllowedByAuditMode = true,
                    DenialReason = capConversionFailure,
                    RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                    ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency ?? 0m,
                    StoreCurrencyCode = storeCurrencyCode,
                    StoreCurrencySymbol = storeCurrencySymbol,
                    EffectiveCap = explicitCap
                };
            }

            return new RefundAuthorizationDecision
            {
                IsAllowed = false,
                DenialReason = capConversionFailure,
                RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency ?? 0m,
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
                return new RefundAuthorizationDecision
                {
                    IsAllowed = true,
                    AllowedByAuditMode = true,
                    DenialReason = conversionFailure,
                    ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency ?? 0m,
                    StoreCurrencyCode = storeCurrencyCode,
                    StoreCurrencySymbol = storeCurrencySymbol,
                    EffectiveCap = resolvedCap
                };
            }

            return new RefundAuthorizationDecision
            {
                IsAllowed = false,
                DenialReason = conversionFailure,
                ExistingRefundedInStoreCurrency = existingRefundedInStoreCurrency ?? 0m,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = resolvedCap
            };
        }

        if (resolvedCap.EnforcePerInvoiceCumulative && !existingRefundedInStoreCurrency.HasValue)
        {
            const string historicalConversionFailure =
                "Unable to convert existing refunds on this invoice to store currency to verify your cumulative refund limit.";

            if (authOptions.EnforcementMode == MerchelloAuthorizationEnforcementMode.AuditOnly)
            {
                return new RefundAuthorizationDecision
                {
                    IsAllowed = true,
                    AllowedByAuditMode = true,
                    DenialReason = historicalConversionFailure,
                    RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                    ExistingRefundedInStoreCurrency = 0m,
                    StoreCurrencyCode = storeCurrencyCode,
                    StoreCurrencySymbol = storeCurrencySymbol,
                    EffectiveCap = resolvedCap
                };
            }

            return new RefundAuthorizationDecision
            {
                IsAllowed = false,
                DenialReason = historicalConversionFailure,
                RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                ExistingRefundedInStoreCurrency = 0m,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = resolvedCap
            };
        }

        var existingRefundedAmount = existingRefundedInStoreCurrency ?? 0m;
        var maxCap = currencyService.Round(resolvedCap.MaxRefundAmount!.Value, storeCurrencyCode);
        var evaluatedAmount = resolvedCap.EnforcePerInvoiceCumulative
            ? currencyService.Round(existingRefundedAmount + requestedAmountInStoreCurrency.Value, storeCurrencyCode)
            : requestedAmountInStoreCurrency.Value;

        if (evaluatedAmount <= maxCap)
        {
            return new RefundAuthorizationDecision
            {
                IsAllowed = true,
                RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                ExistingRefundedInStoreCurrency = existingRefundedAmount,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = resolvedCap
            };
        }

        var formattedMaxCap = currencyService.FormatAmount(maxCap, storeCurrencyCode);
        var formattedRequested = currencyService.FormatAmount(requestedAmountInStoreCurrency.Value, storeCurrencyCode);
        var denialReason = resolvedCap.EnforcePerInvoiceCumulative && existingRefundedAmount > 0m
            ? $"Cumulative refunds and store credits on this invoice ({currencyService.FormatAmount(evaluatedAmount, storeCurrencyCode)}, including {currencyService.FormatAmount(existingRefundedAmount, storeCurrencyCode)} already settled) exceed your refund limit of {formattedMaxCap} ({storeCurrencyCode})."
            : $"Requested settlement of {formattedRequested} ({storeCurrencyCode}) exceeds your refund limit of {formattedMaxCap} ({storeCurrencyCode}).";

        if (authOptions.EnforcementMode == MerchelloAuthorizationEnforcementMode.AuditOnly)
        {
            return new RefundAuthorizationDecision
            {
                IsAllowed = true,
                AllowedByAuditMode = true,
                DenialReason = denialReason,
                RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
                ExistingRefundedInStoreCurrency = existingRefundedAmount,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                EffectiveCap = resolvedCap
            };
        }

        logger.LogInformation(
            "Denied invoice settlement for user {UserKey} ({UserName}) on invoice {InvoiceId}: {Reason}",
            parameters.User.Key,
            parameters.User.Username,
            parameters.InvoiceId,
            denialReason);

        return new RefundAuthorizationDecision
        {
            IsAllowed = false,
            DenialReason = denialReason,
            RequestedAmountInStoreCurrency = requestedAmountInStoreCurrency,
            ExistingRefundedInStoreCurrency = existingRefundedAmount,
            StoreCurrencyCode = storeCurrencyCode,
            StoreCurrencySymbol = storeCurrencySymbol,
            EffectiveCap = resolvedCap
        };
    }

    private async Task<string> ResolveDefaultCapCurrencyAsync(string fallbackCurrency, CancellationToken ct)
    {
        if (multiStoreService != null)
        {
            var defaultStoreTask = multiStoreService.GetDefaultStoreAsync(ct);
            var defaultStore = defaultStoreTask != null ? await defaultStoreTask : null;
            if (!string.IsNullOrWhiteSpace(defaultStore?.StoreCurrencyCode))
            {
                return defaultStore.StoreCurrencyCode.Trim().ToUpperInvariant();
            }
        }

        return string.IsNullOrWhiteSpace(fallbackCurrency)
            ? "USD"
            : fallbackCurrency.Trim().ToUpperInvariant();
    }

    private async Task<EffectiveRefundCap?> ResolveEffectiveCapInStoreCurrencyAsync(
        EffectiveRefundCap explicitCap,
        string defaultCapCurrency,
        string storeCurrencyCode,
        CancellationToken ct)
    {
        var candidates = explicitCap.GroupCaps is { Count: > 0 }
            ? explicitCap.GroupCaps
            : [explicitCap];

        EffectiveRefundCap? best = null;
        foreach (var candidate in candidates)
        {
            if (!candidate.MaxRefundAmount.HasValue)
            {
                continue;
            }

            var capCurrency = !string.IsNullOrWhiteSpace(candidate.CurrencyCode)
                ? candidate.CurrencyCode.Trim().ToUpperInvariant()
                : defaultCapCurrency;

            decimal convertedAmount;
            if (string.Equals(capCurrency, storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                convertedAmount = currencyService.Round(candidate.MaxRefundAmount.Value, storeCurrencyCode);
            }
            else
            {
                var rate = await exchangeRateCache.GetRateAsync(capCurrency, storeCurrencyCode, ct);
                if (rate is not > 0m)
                {
                    continue;
                }

                convertedAmount = currencyService.Round(candidate.MaxRefundAmount.Value * rate.Value, storeCurrencyCode);
            }

            if (best == null || convertedAmount > best.MaxRefundAmount.GetValueOrDefault())
            {
                best = new EffectiveRefundCap
                {
                    CanRefund = true,
                    IsUnlimited = false,
                    MaxRefundAmount = convertedAmount,
                    EnforcePerInvoiceCumulative = candidate.EnforcePerInvoiceCumulative,
                    CurrencyCode = storeCurrencyCode
                };
            }
            else if (convertedAmount == best.MaxRefundAmount.GetValueOrDefault() &&
                     !candidate.EnforcePerInvoiceCumulative)
            {
                best = best with { EnforcePerInvoiceCumulative = false };
            }
        }

        return best;
    }

    private async Task<decimal?> CalculateRefundAmountInStoreCurrencyAsync(
        decimal presentmentAmount,
        string paymentCurrency,
        string storeCurrencyCode,
        Payment? originalPayment,
        Invoice? invoice,
        CancellationToken ct)
    {
        if (string.Equals(paymentCurrency, storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return currencyService.Round(presentmentAmount, storeCurrencyCode);
        }

        var matchesInvoiceCurrency = invoice != null &&
            !string.IsNullOrWhiteSpace(invoice.CurrencyCode) &&
            string.Equals(paymentCurrency, invoice.CurrencyCode, StringComparison.OrdinalIgnoreCase);

        if (matchesInvoiceCurrency && invoice!.PricingExchangeRate is > 0m)
        {
            return currencyService.Round(presentmentAmount * invoice.PricingExchangeRate.Value, storeCurrencyCode);
        }

        var matchesOriginalPaymentCurrency = originalPayment != null &&
            !string.IsNullOrWhiteSpace(originalPayment.CurrencyCode) &&
            string.Equals(paymentCurrency, originalPayment.CurrencyCode, StringComparison.OrdinalIgnoreCase);

        if (matchesOriginalPaymentCurrency && originalPayment!.Amount > 0m && originalPayment.AmountInStoreCurrency.HasValue)
        {
            var impliedRate = originalPayment.AmountInStoreCurrency.Value / originalPayment.Amount;
            if (impliedRate > 0m)
            {
                return currencyService.Round(presentmentAmount * impliedRate, storeCurrencyCode);
            }
        }

        if (matchesInvoiceCurrency && invoice is { Total: > 0m, TotalInStoreCurrency: > 0m })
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

    private async Task<decimal?> CalculateExistingInvoiceRefundsInStoreCurrencyAsync(
        List<Payment> invoiceRefunds,
        List<Return> storeCreditReturns,
        List<RefundAttempt> openRefunds,
        string storeCurrencyCode,
        Payment? originalPayment,
        Invoice? invoice,
        CancellationToken ct)
    {
        if (invoiceRefunds.Count == 0 && storeCreditReturns.Count == 0 && openRefunds.Count == 0)
        {
            return 0m;
        }

        var total = 0m;
        foreach (var openRefund in openRefunds)
        {
            var converted = await CalculateRefundAmountInStoreCurrencyAsync(
                openRefund.Amount,
                string.IsNullOrWhiteSpace(originalPayment?.CurrencyCode) ? storeCurrencyCode : originalPayment.CurrencyCode,
                storeCurrencyCode,
                originalPayment,
                invoice,
                ct);
            if (!converted.HasValue)
            {
                return null;
            }

            total += converted.Value;
        }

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

            if (!converted.HasValue)
            {
                return null;
            }

            total += converted.Value;
        }

        foreach (var creditRet in storeCreditReturns)
        {
            if (creditRet.RefundAmount <= 0m)
            {
                continue;
            }

            if (creditRet.RefundAmountInStoreCurrency.HasValue)
            {
                total += Math.Abs(creditRet.RefundAmountInStoreCurrency.Value);
                continue;
            }

            var creditCurrency = string.IsNullOrWhiteSpace(creditRet.CurrencyCode)
                ? storeCurrencyCode
                : creditRet.CurrencyCode;
            var converted = await CalculateRefundAmountInStoreCurrencyAsync(
                Math.Abs(creditRet.RefundAmount),
                creditCurrency,
                storeCurrencyCode,
                originalPayment,
                invoice,
                ct);

            if (!converted.HasValue)
            {
                return null;
            }

            total += converted.Value;
        }

        return currencyService.Round(total, storeCurrencyCode);
    }
}
