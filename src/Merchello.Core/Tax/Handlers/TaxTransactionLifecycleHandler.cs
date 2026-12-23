using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Tax.Handlers;

/// <summary>
/// Synchronizes external tax provider transaction lifecycles (commit/record on payment,
/// void/delete on cancellation, refund/reversal on refund) for providers implementing
/// <see cref="ITaxTransactionLifecycleProvider"/>.
/// Side-effect handler: logs and swallows errors so payment/cancellation/refund workflows never fail.
/// </summary>
[NotificationHandlerPriority(1850)]
public class TaxTransactionLifecycleHandler(
    IInvoiceService invoiceService,
    IPaymentService paymentService,
    ITaxProviderManager taxProviderManager,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ICurrencyService currencyService,
    ILogger<TaxTransactionLifecycleHandler> logger,
    IStoreContext? storeContext = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IWarehouseService? warehouseService = null,
    ITaxService? taxService = null,
    IMerchelloMultiStoreService? multiStoreService = null)
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<OrderStatusChangedNotification>,
      INotificationAsyncHandler<InvoiceAggregateChangedNotification>,
      INotificationAsyncHandler<InvoiceCancelledNotification>,
      INotificationAsyncHandler<PaymentRefundedNotification>
{
    private static readonly ConcurrentDictionary<Guid, InvoiceLockEntry> InvoiceLocks = new();
    private static readonly Lock InvoiceLockTableGuard = new();

    private sealed class InvoiceLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private sealed class InvoiceLockLease(Guid invoiceId, InvoiceLockEntry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                ReleaseInvoiceLockReference(invoiceId, entry, releaseSemaphore: true);
            }
        }
    }

    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken)
        => HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken)
        => HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    public async Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        if (notification.OldStatus != OrderStatus.OnHold ||
            notification.NewStatus is OrderStatus.OnHold or OrderStatus.Cancelled ||
            notification.Order.InvoiceId == Guid.Empty)
        {
            return;
        }

        await CommitInvoiceIfEligibleAsync(notification.Order.InvoiceId, cancellationToken);
    }

    public async Task HandleAsync(InvoiceAggregateChangedNotification notification, CancellationToken cancellationToken)
    {
        if (notification.ChangeType != AggregateChangeType.Updated ||
            notification.Source != AggregateChangeSource.Invoice ||
            notification.Invoice == null ||
            notification.Invoice.Id == Guid.Empty)
        {
            return;
        }

        await AmendCommittedInvoiceIfNeededAsync(notification.Invoice.Id, cancellationToken);
    }

    public async Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            using var invoiceLock = await AcquireInvoiceLockAsync(notification.Invoice.Id, cancellationToken);

            var invoice = await invoiceService.GetInvoiceAsync(notification.Invoice.Id, cancellationToken)
                ?? notification.Invoice;

            var providerAlias = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderAlias);
            if (string.IsNullOrWhiteSpace(providerAlias) ||
                string.Equals(providerAlias, "manual", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc)))
            {
                return;
            }

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, cancellationToken);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
            var lifecycleProvider = await ResolveLifecycleProviderAsync(providerAlias, cancellationToken);
            if (lifecycleProvider == null)
            {
                return;
            }

            var transactionId = GetEffectiveTransactionId(invoice);
            if (string.IsNullOrWhiteSpace(transactionId))
            {
                return;
            }

            var recordedRefundIds = ParseRecordedRefundIds(invoice);
            var payments = invoice.Payments?.ToList()
                ?? (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken))?.ToList()
                ?? [];
            var (totalPaid, totalRefunded, netPaid) = ResolvePaymentTotals(invoice, payments);
            var hasPriorRefunds = recordedRefundIds.Count > 0 || totalRefunded > 0m;

            if (hasPriorRefunds)
            {
                await HandleCancelledRefundedInvoiceAsync(
                    invoice,
                    providerAlias,
                    lifecycleProvider,
                    transactionId,
                    recordedRefundIds,
                    totalPaid,
                    totalRefunded,
                    netPaid,
                    notification.Reason,
                    cancellationToken);
                return;
            }

            var currentRevision = GetExtendedDataInt(invoice, TaxLifecycleExtendedDataKeys.AmendmentSequence);
            var result = await lifecycleProvider.VoidTransactionAsync(
                new TaxTransactionVoidRequest
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    TransactionId = transactionId,
                    Reason = notification.Reason,
                    ReferenceSuffix = currentRevision > 0 ? $"rev-{currentRevision}-cancel" : null
                },
                cancellationToken);

            if (!result.Success)
            {
                logger.LogWarning(
                    "External tax provider '{ProviderAlias}' failed to void transaction '{TransactionId}' for cancelled invoice {InvoiceId}: {Error}",
                    providerAlias,
                    transactionId,
                    invoice.Id,
                    result.ErrorMessage ?? "Unknown error");
                return;
            }

            if (result.Skipped)
            {
                return;
            }

            await PersistInvoiceExtendedDataAsync(
                invoice.Id,
                data =>
                {
                    data[Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                },
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error synchronizing tax transaction void for cancelled invoice {InvoiceId}.",
                notification.Invoice.Id);
        }
    }

    public async Task HandleAsync(PaymentRefundedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var refundPayment = notification.RefundPayment;
            var refundAmount = notification.RefundAmount;
            if (refundAmount <= 0m)
            {
                return;
            }

            using var invoiceLock = await AcquireInvoiceLockAsync(refundPayment.InvoiceId, cancellationToken);

            var invoice = await invoiceService.GetInvoiceAsync(refundPayment.InvoiceId, cancellationToken);
            if (invoice == null)
            {
                return;
            }

            var providerAlias = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderAlias);
            if (string.IsNullOrWhiteSpace(providerAlias) ||
                string.Equals(providerAlias, "manual", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var refundPaymentKey = refundPayment.Id.ToString("N");
            var recordedRefunds = ParseRecordedRefundIds(invoice);
            if (recordedRefunds.Contains(refundPaymentKey))
            {
                return;
            }

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, cancellationToken);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
            var lifecycleProvider = await ResolveLifecycleProviderAsync(providerAlias, cancellationToken);
            if (lifecycleProvider == null)
            {
                return;
            }

            var originalTransactionId = GetEffectiveTransactionId(invoice);
            if (string.IsNullOrWhiteSpace(originalTransactionId))
            {
                return;
            }

            var shippingPricesIncludeTax = await ResolveShippingPricesIncludeTaxAsync(invoice, cancellationToken);
            var summary = await BuildInvoiceTaxSummaryAsync(invoice, shippingPricesIncludeTax, cancellationToken);

            var payments = invoice.Payments?.ToList()
                ?? (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken))?.ToList()
                ?? [];
            var priorRefundPayments = payments
                .Where(p => p.Id != refundPayment.Id &&
                            p.PaymentSuccess &&
                            p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund or PaymentType.Chargeback)
                .ToList();
            var priorRefundedTotal = currencyService.Round(
                priorRefundPayments.Sum(p => Math.Abs(p.Amount)),
                invoice.CurrencyCode);
            var hasPriorRefunds = recordedRefunds.Count > 0 || priorRefundPayments.Count > 0;

            var providerBaseTotal = summary.ProviderCoveredTotal > 0m
                ? summary.ProviderCoveredTotal
                : invoice.Total;
            var remainingProviderCovered = providerBaseTotal > 0m
                ? Math.Max(0m, currencyService.Round(providerBaseTotal - priorRefundedTotal, invoice.CurrencyCode))
                : refundAmount;

            if (providerBaseTotal > 0m && remainingProviderCovered <= 0m)
            {
                logger.LogInformation(
                    "Skipping tax provider refund for invoice {InvoiceId} (refund payment {RefundPaymentId}): prior refunds already reversed the provider-covered balance ({ProviderCoveredTotal}).",
                    invoice.Id,
                    refundPayment.Id,
                    providerBaseTotal);

                await PersistInvoiceExtendedDataAsync(
                    invoice.Id,
                    data =>
                    {
                        var ids = ParseRecordedRefundIds(data);
                        ids.Add(refundPaymentKey);
                        data[Constants.ExtendedDataKeys.TaxProviderRefundedPaymentIds] = JsonSerializer.Serialize(ids);
                    },
                    CancellationToken.None);
                return;
            }

            var cappedRefundAmount = providerBaseTotal > 0m
                ? Math.Min(refundAmount, remainingProviderCovered)
                : refundAmount;
            var isFullRefund = !hasPriorRefunds && providerBaseTotal > 0m && refundAmount >= providerBaseTotal;
            var ratio = providerBaseTotal > 0m
                ? Math.Clamp(cappedRefundAmount / providerBaseTotal, 0m, 1m)
                : 0m;

            var refundTaxAmount = isFullRefund
                ? summary.ProviderTotalTax
                : currencyService.Round(summary.ProviderTotalTax * ratio, invoice.CurrencyCode);
            var refundShippingAmount = isFullRefund
                ? summary.NetShipping
                : currencyService.Round(summary.NetShipping * ratio, invoice.CurrencyCode);

            var shippingAddress = ResolveEffectiveDestinationAddress(invoice);
            var originAddress = await ResolveOriginAddressAsync(invoice, cancellationToken);
            var refundReference = $"{invoice.InvoiceNumber}-refund-{refundPaymentKey[..12]}";

            var result = await lifecycleProvider.RefundTransactionAsync(
                new TaxTransactionRefundRequest
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    OriginalTransactionId = originalTransactionId,
                    RefundReference = refundReference,
                    RefundDateUtc = refundPayment.DateCreated == default ? DateTime.UtcNow : refundPayment.DateCreated,
                    CurrencyCode = invoice.CurrencyCode,
                    RefundAmount = cappedRefundAmount,
                    OriginalInvoiceTotal = invoice.Total,
                    ProviderCoveredTotal = providerBaseTotal > 0m ? providerBaseTotal : null,
                    HasPriorRefunds = hasPriorRefunds,
                    RefundTaxAmount = refundTaxAmount,
                    RefundShippingAmount = refundShippingAmount,
                    IsFullRefund = isFullRefund,
                    ShippingAddress = shippingAddress,
                    OriginAddress = originAddress,
                    CustomerId = invoice.CustomerId == Guid.Empty ? null : invoice.CustomerId,
                    Reason = notification.RefundReason
                },
                cancellationToken);

            if (!result.Success)
            {
                logger.LogWarning(
                    "External tax provider '{ProviderAlias}' failed to record refund '{RefundReference}' for invoice {InvoiceId}: {Error}",
                    providerAlias,
                    refundReference,
                    invoice.Id,
                    result.ErrorMessage ?? "Unknown error");
                return;
            }

            if (result.Skipped)
            {
                return;
            }

            await PersistInvoiceExtendedDataAsync(
                invoice.Id,
                data =>
                {
                    var ids = ParseRecordedRefundIds(data);
                    ids.Add(refundPaymentKey);
                    data[Constants.ExtendedDataKeys.TaxProviderRefundedPaymentIds] = JsonSerializer.Serialize(ids);
                },
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error synchronizing tax transaction refund for invoice {InvoiceId} (refund payment {RefundPaymentId}).",
                notification.RefundPayment.InvoiceId,
                notification.RefundPayment.Id);
        }
    }

    private async Task HandleCancelledRefundedInvoiceAsync(
        Invoice invoice,
        string providerAlias,
        ITaxTransactionLifecycleProvider lifecycleProvider,
        string transactionId,
        HashSet<string> recordedRefundIds,
        decimal totalPaid,
        decimal totalRefunded,
        decimal netPaid,
        string? reason,
        CancellationToken cancellationToken)
    {
        var remainingUnrefundedBalance = totalPaid > 0m
            ? Math.Max(0m, currencyService.Round(netPaid, invoice.CurrencyCode))
            : (totalRefunded > 0m
                ? Math.Max(0m, currencyService.Round(invoice.Total - totalRefunded, invoice.CurrencyCode))
                : 0m);

        if (remainingUnrefundedBalance <= 0m)
        {
            logger.LogInformation(
                "Skipping tax provider void for cancelled invoice {InvoiceId} on '{ProviderAlias}': invoice already has full refund(s) recorded (net paid {NetPaid}).",
                invoice.Id,
                providerAlias,
                netPaid);

            await PersistInvoiceExtendedDataAsync(
                invoice.Id,
                data =>
                {
                    data[Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                },
                CancellationToken.None);
            return;
        }

        var cancelRemainderKey = invoice.Id.ToString("N");
        if (recordedRefundIds.Contains(cancelRemainderKey))
        {
            await PersistInvoiceExtendedDataAsync(
                invoice.Id,
                data =>
                {
                    data[Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                },
                CancellationToken.None);
            return;
        }

        var shippingPricesIncludeTax = await ResolveShippingPricesIncludeTaxAsync(invoice, cancellationToken);
        var summary = await BuildInvoiceTaxSummaryAsync(invoice, shippingPricesIncludeTax, cancellationToken);
        var providerBaseTotal = summary.ProviderCoveredTotal > 0m
            ? summary.ProviderCoveredTotal
            : invoice.Total;
        var remainingProviderCovered = providerBaseTotal > 0m
            ? Math.Max(0m, currencyService.Round(providerBaseTotal - totalRefunded, invoice.CurrencyCode))
            : remainingUnrefundedBalance;

        if (providerBaseTotal > 0m && remainingProviderCovered <= 0m)
        {
            logger.LogInformation(
                "Skipping tax provider cancel-remainder refund for invoice {InvoiceId} on '{ProviderAlias}': prior refunds already zeroed the provider-covered balance ({ProviderCoveredTotal}).",
                invoice.Id,
                providerAlias,
                providerBaseTotal);

            await PersistInvoiceExtendedDataAsync(
                invoice.Id,
                data =>
                {
                    data[Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                },
                CancellationToken.None);
            return;
        }

        var cancelRefundAmount = Math.Min(remainingUnrefundedBalance, remainingProviderCovered);
        var ratio = providerBaseTotal > 0m
            ? Math.Clamp(cancelRefundAmount / providerBaseTotal, 0m, 1m)
            : 0m;
        var refundTaxAmount = currencyService.Round(summary.ProviderTotalTax * ratio, invoice.CurrencyCode);
        var refundShippingAmount = currencyService.Round(summary.NetShipping * ratio, invoice.CurrencyCode);
        var cancelRemainderReference = $"{invoice.InvoiceNumber}-cancel-rem";
        var originAddress = await ResolveOriginAddressAsync(invoice, cancellationToken);

        var result = await lifecycleProvider.RefundTransactionAsync(
            new TaxTransactionRefundRequest
            {
                InvoiceId = invoice.Id,
                InvoiceNumber = invoice.InvoiceNumber,
                OriginalTransactionId = transactionId,
                RefundReference = cancelRemainderReference,
                RefundDateUtc = DateTime.UtcNow,
                CurrencyCode = invoice.CurrencyCode,
                RefundAmount = cancelRefundAmount,
                OriginalInvoiceTotal = invoice.Total,
                ProviderCoveredTotal = providerBaseTotal > 0m ? providerBaseTotal : null,
                HasPriorRefunds = true,
                RefundTaxAmount = refundTaxAmount,
                RefundShippingAmount = refundShippingAmount,
                IsFullRefund = false,
                ShippingAddress = ResolveEffectiveDestinationAddress(invoice),
                OriginAddress = originAddress,
                CustomerId = invoice.CustomerId == Guid.Empty ? null : invoice.CustomerId,
                Reason = reason
            },
            cancellationToken);

        if (!result.Success)
        {
            logger.LogWarning(
                "External tax provider '{ProviderAlias}' failed to record cancel-remainder refund '{RefundReference}' for partially refunded cancelled invoice {InvoiceId}: {Error}",
                providerAlias,
                cancelRemainderReference,
                invoice.Id,
                result.ErrorMessage ?? "Unknown error");
            return;
        }

        if (result.Skipped)
        {
            return;
        }

        await PersistInvoiceExtendedDataAsync(
            invoice.Id,
            data =>
            {
                var ids = ParseRecordedRefundIds(data);
                ids.Add(cancelRemainderKey);
                data[Constants.ExtendedDataKeys.TaxProviderRefundedPaymentIds] = JsonSerializer.Serialize(ids);
                data[Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            },
            CancellationToken.None);
    }

    private Task HandlePaymentSettledAsync(Payment payment, CancellationToken cancellationToken)
    {
        if (!payment.PaymentSuccess || payment.PaymentType != PaymentType.Payment)
        {
            return Task.CompletedTask;
        }

        return CommitInvoiceIfEligibleAsync(payment.InvoiceId, cancellationToken, payment.Id);
    }

    private async Task CommitInvoiceIfEligibleAsync(
        Guid invoiceId,
        CancellationToken cancellationToken,
        Guid? triggerPaymentId = null)
    {
        try
        {
            using var invoiceLock = await AcquireInvoiceLockAsync(invoiceId, cancellationToken);

            var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(invoiceId, cancellationToken);
            if (paymentStatus != InvoicePaymentStatus.Paid)
            {
                return;
            }

            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
            if (invoice == null || invoice.IsDeleted || invoice.IsCancelled)
            {
                return;
            }

            // Defer external tax commit while any order is OnHold (e.g. active post-purchase upsell window
            // or manual review hold) so the final post-upsell invoice is committed once when released.
            if (invoice.Orders?.Any(o => o.Status == OrderStatus.OnHold) == true)
            {
                logger.LogDebug(
                    "Deferring external tax commit for invoice {InvoiceId} while one or more orders remain OnHold.",
                    invoice.Id);
                return;
            }

            var providerAlias = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderAlias);
            if (string.IsNullOrWhiteSpace(providerAlias) ||
                string.Equals(providerAlias, "manual", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc)))
            {
                return;
            }

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, cancellationToken);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
            var lifecycleProvider = await ResolveLifecycleProviderAsync(providerAlias, cancellationToken);
            if (lifecycleProvider == null)
            {
                return;
            }

            var destinationAddress = ResolveEffectiveDestinationAddress(invoice);
            if (destinationAddress == null)
            {
                return;
            }

            var shippingPricesIncludeTax = await ResolveShippingPricesIncludeTaxAsync(invoice, cancellationToken);
            var summary = await BuildInvoiceTaxSummaryAsync(invoice, shippingPricesIncludeTax, cancellationToken);
            var originAddress = await ResolveOriginAddressAsync(invoice, cancellationToken);
            var isTaxExempt = GetExtendedDataBool(invoice, Constants.ExtendedDataKeys.IsTaxExempt);
            var taxExemptionNumber = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxExemptionNumber);
            var extendedData = ExtractTaxProviderExtendedData(invoice);
            var initialTransactionId = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderTransactionId);
            var fingerprint = BuildCommittedFingerprint(providerAlias, initialTransactionId, summary);

            var result = await lifecycleProvider.CommitTransactionAsync(
                new TaxTransactionCommitRequest
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    TransactionId = initialTransactionId,
                    CurrencyCode = invoice.CurrencyCode,
                    TransactionDateUtc = invoice.DateCreated == default ? DateTime.UtcNow : invoice.DateCreated,
                    SubTotal = summary.NetSubTotal,
                    ShippingAmount = summary.NetShipping,
                    TotalTax = summary.ProviderTotalTax,
                    ShippingAddress = destinationAddress,
                    BillingAddress = invoice.BillingAddress,
                    OriginAddress = originAddress,
                    CustomerId = invoice.CustomerId == Guid.Empty ? null : invoice.CustomerId,
                    CustomerEmail = invoice.BillingAddress?.Email,
                    IsTaxExempt = isTaxExempt,
                    TaxExemptionNumber = taxExemptionNumber,
                    LineItems = summary.LineItems,
                    ExtendedData = extendedData
                },
                cancellationToken);

            if (!result.Success)
            {
                logger.LogWarning(
                    "External tax provider '{ProviderAlias}' failed to commit/record transaction for paid invoice {InvoiceId}: {Error}",
                    providerAlias,
                    invoice.Id,
                    result.ErrorMessage ?? "Unknown error");
                return;
            }

            if (result.Skipped)
            {
                return;
            }

            await PersistInvoiceExtendedDataAsync(
                invoice.Id,
                data =>
                {
                    data[Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                    if (!string.IsNullOrWhiteSpace(result.TransactionId))
                    {
                        data[Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId] = result.TransactionId;
                    }
                    data[TaxLifecycleExtendedDataKeys.CommittedFingerprint] = fingerprint;
                    data.Remove(TaxLifecycleExtendedDataKeys.ReconciliationRequired);
                },
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error synchronizing tax transaction commit for paid invoice {InvoiceId} (trigger payment {PaymentId}).",
                invoiceId,
                triggerPaymentId);
        }
    }

    private async Task AmendCommittedInvoiceIfNeededAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        try
        {
            using var invoiceLock = await AcquireInvoiceLockAsync(invoiceId, cancellationToken);

            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
            if (invoice == null || invoice.IsDeleted || invoice.IsCancelled)
            {
                return;
            }

            if (invoice.Orders?.Any(o => o.Status == OrderStatus.OnHold) == true)
            {
                return;
            }

            var providerAlias = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderAlias);
            if (string.IsNullOrWhiteSpace(providerAlias) ||
                string.Equals(providerAlias, "manual", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc)) ||
                !string.IsNullOrWhiteSpace(GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc)))
            {
                return;
            }

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, cancellationToken);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
            var lifecycleProvider = await ResolveLifecycleProviderAsync(providerAlias, cancellationToken);
            if (lifecycleProvider == null)
            {
                return;
            }

            var destinationAddress = ResolveEffectiveDestinationAddress(invoice);
            if (destinationAddress == null)
            {
                return;
            }

            var shippingPricesIncludeTax = await ResolveShippingPricesIncludeTaxAsync(invoice, cancellationToken);
            var summary = await BuildInvoiceTaxSummaryAsync(invoice, shippingPricesIncludeTax, cancellationToken);
            var newTransactionId = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderTransactionId);
            var recordedTransactionId = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId);
            var currentFingerprint = BuildCommittedFingerprint(providerAlias, newTransactionId, summary);
            var previousFingerprint = GetExtendedDataString(invoice, TaxLifecycleExtendedDataKeys.CommittedFingerprint);

            if (!string.IsNullOrWhiteSpace(previousFingerprint) &&
                string.Equals(previousFingerprint, currentFingerprint, StringComparison.Ordinal))
            {
                return;
            }

            var recordedRefundIds = ParseRecordedRefundIds(invoice);
            var payments = invoice.Payments?.ToList()
                ?? (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken))?.ToList()
                ?? [];
            var (_, totalRefunded, _) = ResolvePaymentTotals(invoice, payments);
            if (recordedRefundIds.Count > 0 || totalRefunded > 0m)
            {
                logger.LogWarning(
                    "Committed invoice {InvoiceId} on tax provider '{ProviderAlias}' was edited after partial/full refund(s); manual tax reconciliation is required.",
                    invoice.Id,
                    providerAlias);
                await PersistInvoiceExtendedDataAsync(
                    invoice.Id,
                    data => data[TaxLifecycleExtendedDataKeys.ReconciliationRequired] = true,
                    CancellationToken.None);
                return;
            }

            var originAddress = await ResolveOriginAddressAsync(invoice, cancellationToken);
            var isTaxExempt = GetExtendedDataBool(invoice, Constants.ExtendedDataKeys.IsTaxExempt);
            var taxExemptionNumber = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxExemptionNumber);
            var extendedData = ExtractTaxProviderExtendedData(invoice);
            var currentRevision = GetExtendedDataInt(invoice, TaxLifecycleExtendedDataKeys.AmendmentSequence);
            var nextRevision = currentRevision + 1;

            var requiresReplaceViaVoidAndRecommit =
                !string.IsNullOrWhiteSpace(recordedTransactionId) &&
                !string.IsNullOrWhiteSpace(newTransactionId) &&
                !string.Equals(recordedTransactionId, newTransactionId, StringComparison.Ordinal);

            if (requiresReplaceViaVoidAndRecommit)
            {
                var voidResult = await lifecycleProvider.VoidTransactionAsync(
                    new TaxTransactionVoidRequest
                    {
                        InvoiceId = invoice.Id,
                        InvoiceNumber = invoice.InvoiceNumber,
                        TransactionId = recordedTransactionId!,
                        Reason = "Invoice edited",
                        ReferenceSuffix = $"rev-{nextRevision}"
                    },
                    cancellationToken);

                if (!voidResult.Success)
                {
                    logger.LogWarning(
                        "External tax provider '{ProviderAlias}' failed to void prior committed transaction '{RecordedTransactionId}' while amending edited invoice {InvoiceId}: {Error}",
                        providerAlias,
                        recordedTransactionId,
                        invoice.Id,
                        voidResult.ErrorMessage ?? "Unknown error");
                    await PersistInvoiceExtendedDataAsync(
                        invoice.Id,
                        data => data[TaxLifecycleExtendedDataKeys.ReconciliationRequired] = true,
                        CancellationToken.None);
                    return;
                }

                extendedData = extendedData != null
                    ? new Dictionary<string, string>(extendedData, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                extendedData[TaxLifecycleExtendedDataKeys.AmendmentSequence] = nextRevision.ToString(CultureInfo.InvariantCulture);
            }

            var commitResult = await lifecycleProvider.CommitTransactionAsync(
                new TaxTransactionCommitRequest
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    TransactionId = newTransactionId ?? recordedTransactionId,
                    CurrencyCode = invoice.CurrencyCode,
                    TransactionDateUtc = invoice.DateCreated == default ? DateTime.UtcNow : invoice.DateCreated,
                    SubTotal = summary.NetSubTotal,
                    ShippingAmount = summary.NetShipping,
                    TotalTax = summary.ProviderTotalTax,
                    ShippingAddress = destinationAddress,
                    BillingAddress = invoice.BillingAddress,
                    OriginAddress = originAddress,
                    CustomerId = invoice.CustomerId == Guid.Empty ? null : invoice.CustomerId,
                    CustomerEmail = invoice.BillingAddress?.Email,
                    IsTaxExempt = isTaxExempt,
                    TaxExemptionNumber = taxExemptionNumber,
                    LineItems = summary.LineItems,
                    ExtendedData = extendedData
                },
                cancellationToken);

            if (!commitResult.Success)
            {
                logger.LogWarning(
                    "External tax provider '{ProviderAlias}' failed to re-commit edited invoice {InvoiceId}: {Error}",
                    providerAlias,
                    invoice.Id,
                    commitResult.ErrorMessage ?? "Unknown error");
                await PersistInvoiceExtendedDataAsync(
                    invoice.Id,
                    data => data[TaxLifecycleExtendedDataKeys.ReconciliationRequired] = true,
                    CancellationToken.None);
                return;
            }

            if (commitResult.Skipped)
            {
                return;
            }

            await PersistInvoiceExtendedDataAsync(
                invoice.Id,
                data =>
                {
                    data[Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                    if (!string.IsNullOrWhiteSpace(commitResult.TransactionId))
                    {
                        data[Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId] = commitResult.TransactionId;
                    }
                    if (requiresReplaceViaVoidAndRecommit)
                    {
                        data[TaxLifecycleExtendedDataKeys.AmendmentSequence] = nextRevision;
                    }
                    data[TaxLifecycleExtendedDataKeys.CommittedFingerprint] = currentFingerprint;
                    data.Remove(TaxLifecycleExtendedDataKeys.ReconciliationRequired);
                },
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error synchronizing tax transaction amendment for edited invoice {InvoiceId}.",
                invoiceId);
        }
    }

    private async Task<ITaxTransactionLifecycleProvider?> ResolveLifecycleProviderAsync(
        string providerAlias,
        CancellationToken cancellationToken)
    {
        var providers = await taxProviderManager.GetProvidersAsync(cancellationToken);
        var match = providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Alias, providerAlias, StringComparison.OrdinalIgnoreCase));

        return match?.Provider as ITaxTransactionLifecycleProvider;
    }

    private async Task<bool> ResolveShippingPricesIncludeTaxAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        var storeShippingPricesIncludeTax = false;
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            if (runtime != null)
            {
                storeShippingPricesIncludeTax = runtime.Merchello.ShippingPricesIncludeTax;
            }
        }

        return InvoiceTaxShippingHelper.ResolveLockedInvoiceShippingPricesIncludeTax(
            invoice.ExtendedData,
            storeShippingPricesIncludeTax);
    }

    private async Task<Address?> ResolveOriginAddressAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        var originWarehouseId = invoice.Orders?.FirstOrDefault(o => o.WarehouseId != Guid.Empty)?.WarehouseId;

        if (!originWarehouseId.HasValue && storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            if (runtime?.DefaultWarehouseId is { } defaultWarehouseId && defaultWarehouseId != Guid.Empty)
            {
                originWarehouseId = defaultWarehouseId;
            }
        }

        if (warehouseService != null)
        {
            if (originWarehouseId.HasValue && originWarehouseId.Value != Guid.Empty)
            {
                var warehouse = await warehouseService.GetWarehouseByIdAsync(originWarehouseId.Value, cancellationToken);
                if (!string.IsNullOrWhiteSpace(warehouse?.Address?.CountryCode))
                {
                    return warehouse.Address;
                }
            }

            var warehouses = await warehouseService.GetWarehouses(cancellationToken);
            var firstWithCountry = warehouses.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.Address?.CountryCode));
            if (firstWithCountry?.Address != null)
            {
                return firstWithCountry.Address;
            }

            return null;
        }

        if (originWarehouseId.HasValue && originWarehouseId.Value != Guid.Empty)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var warehouse = await scope.ExecuteWithContextAsync(async db =>
                await db.Warehouses
                    .AsNoTracking()
                    .FirstOrDefaultAsync(w => w.Id == originWarehouseId.Value, cancellationToken));
            scope.Complete();
            return !string.IsNullOrWhiteSpace(warehouse?.Address?.CountryCode)
                ? warehouse.Address
                : null;
        }

        return null;
    }

    private (decimal TotalPaid, decimal TotalRefunded, decimal NetPaid) ResolvePaymentTotals(
        Invoice invoice,
        IReadOnlyCollection<Payment> payments)
    {
        if (payments.Count == 0)
        {
            return (0m, 0m, 0m);
        }

        var statusDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });

        if (statusDetails != null)
        {
            return (statusDetails.TotalPaid, statusDetails.TotalRefunded, statusDetails.NetPayment);
        }

        var totalPaid = currencyService.Round(
            payments
                .Where(p => p.PaymentSuccess &&
                            p.PaymentType == PaymentType.Payment &&
                            p.CaptureStatus == PaymentCaptureStatus.Captured)
                .Sum(p => p.Amount),
            invoice.CurrencyCode);
        var totalRefunded = currencyService.Round(
            payments
                .Where(p => p.PaymentSuccess &&
                            p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
                .Sum(p => Math.Abs(p.Amount)),
            invoice.CurrencyCode);
        var netPaid = currencyService.Round(totalPaid - totalRefunded, invoice.CurrencyCode);
        return (totalPaid, totalRefunded, netPaid);
    }

    private async Task<InvoiceTaxSummary> BuildInvoiceTaxSummaryAsync(
        Invoice invoice,
        bool shippingPricesIncludeTax,
        CancellationToken cancellationToken)
    {
        var currencyCode = invoice.CurrencyCode;
        var allLineItems = invoice.Orders?
            .SelectMany(o => o.LineItems ?? [])
            .ToList() ?? [];
        var isTaxExempt = GetExtendedDataBool(invoice, Constants.ExtendedDataKeys.IsTaxExempt);

        var enableCrossBorderDynamicVat = false;
        Dictionary<Guid, decimal>? homeTaxRatesByGroup = null;
        decimal? homeShippingTaxRate = null;
        if (invoice.PricesIncludeTax || shippingPricesIncludeTax)
        {
            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, cancellationToken);
            using var summaryStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            string homeCountry = Constants.FallbackCountryCode;
            if (storeSettingsService != null)
            {
                try
                {
                    var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
                    enableCrossBorderDynamicVat = runtime.Merchello.EnableCrossBorderDynamicVat;
                    homeCountry = !string.IsNullOrWhiteSpace(runtime.Merchello.HomeTaxCountryCode)
                        ? runtime.Merchello.HomeTaxCountryCode
                        : (runtime.Merchello.DefaultShippingCountry ?? Constants.FallbackCountryCode);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogDebug(ex, "Unable to read store settings while building tax lifecycle summary for invoice {InvoiceId}.", invoice.Id);
                }
            }

            if (isTaxExempt || enableCrossBorderDynamicVat)
            {
                if (taxService != null)
                {
                    var groupIds = allLineItems
                        .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon &&
                                     li.TaxGroupId.HasValue && li.TaxGroupId.Value != Guid.Empty)
                        .Select(li => li.TaxGroupId!.Value)
                        .Distinct()
                        .ToList();
                    if (groupIds.Count > 0)
                    {
                        homeTaxRatesByGroup = new Dictionary<Guid, decimal>(groupIds.Count);
                        foreach (var groupId in groupIds)
                        {
                            homeTaxRatesByGroup[groupId] = await taxService.GetApplicableRateAsync(groupId, homeCountry, null, cancellationToken);
                        }
                    }
                }

                if (shippingPricesIncludeTax && isTaxExempt)
                {
                    var homeShipConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(homeCountry, null, cancellationToken);
                    homeShippingTaxRate = HomeShippingTaxRateHelper.ResolveHomeShippingTaxRate(homeShipConfig);
                }
            }
        }

        var giftCardTotal = currencyService.Round(
            allLineItems
                .Where(li => li.LineItemType == LineItemType.GiftCard)
                .Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity))),
            currencyCode);

        var paymentFeeTax = CalculatePaymentFeeTax(invoice, allLineItems, isTaxExempt, currencyCode);

        var providerTotalTax = TryGetExtendedDataDecimal(invoice, TaxLifecycleExtendedDataKeys.ProviderTotalTax, out var persistedProviderTax)
            ? Math.Max(0m, currencyService.Round(persistedProviderTax, currencyCode))
            : (isTaxExempt ? 0m : Math.Max(0m, currencyService.Round(invoice.Tax - paymentFeeTax, currencyCode)));

        var rawShippingTotal = currencyService.Round(invoice.Orders?.Sum(o => o.ShippingCost) ?? 0m, currencyCode);
        var shippingDiscountApplied = LineItemTaxCalculationExtensions.CalculateShippingDiscountApplied(
            allLineItems,
            rawShippingTotal,
            currencyService,
            currencyCode);
        var effectiveShipping = currencyService.Round(Math.Max(0m, rawShippingTotal - shippingDiscountApplied), currencyCode);

        decimal netShipping;
        decimal shippingTax;

        if (TryGetExtendedDataDecimal(invoice, TaxLifecycleExtendedDataKeys.ProviderNetShipping, out var persistedNetShipping) &&
            TryGetExtendedDataDecimal(invoice, TaxLifecycleExtendedDataKeys.ProviderShippingTax, out var persistedShippingTax))
        {
            netShipping = Math.Max(0m, currencyService.Round(persistedNetShipping, currencyCode));
            shippingTax = isTaxExempt
                ? 0m
                : Math.Clamp(currencyService.Round(persistedShippingTax, currencyCode), 0m, providerTotalTax);
        }
        else if (effectiveShipping <= 0m)
        {
            netShipping = 0m;
            shippingTax = 0m;
        }
        else if (isTaxExempt)
        {
            shippingTax = 0m;
            if (shippingPricesIncludeTax)
            {
                var shippingRate = homeShippingTaxRate is > 0m
                    ? homeShippingTaxRate
                    : ResolveEffectiveShippingRateForFallback(invoice, allLineItems, allowProductRateFallback: true, homeTaxRatesByGroup);
                netShipping = shippingRate is > 0m
                    ? currencyService.Round(effectiveShipping / (1m + (shippingRate.Value / 100m)), currencyCode)
                    : effectiveShipping;
            }
            else
            {
                netShipping = effectiveShipping;
            }
        }
        else
        {
            if (shippingPricesIncludeTax)
            {
                var shippingRate = ResolveEffectiveShippingRateForFallback(invoice, allLineItems, allowProductRateFallback: true);
                if (shippingRate is > 0m)
                {
                    var backedOutNetShipping = currencyService.Round(
                        effectiveShipping / (1m + (shippingRate.Value / 100m)),
                        currencyCode);
                    shippingTax = Math.Clamp(
                        currencyService.Round(effectiveShipping - backedOutNetShipping, currencyCode),
                        0m,
                        providerTotalTax);
                    netShipping = Math.Max(0m, currencyService.Round(effectiveShipping - shippingTax, currencyCode));
                }
                else
                {
                    netShipping = effectiveShipping;
                    shippingTax = 0m;
                }
            }
            else
            {
                netShipping = effectiveShipping;
                var explicitShippingRate = ResolveEffectiveShippingRateForFallback(invoice, allLineItems, allowProductRateFallback: false);
                if (explicitShippingRate is > 0m)
                {
                    shippingTax = Math.Clamp(
                        currencyService.Round(netShipping * (explicitShippingRate.Value / 100m), currencyCode),
                        0m,
                        providerTotalTax);
                }
                else
                {
                    // When EffectiveShippingTaxRate is absent under exclusive pricing, infer shipping tax
                    // only from positive residual tax above calculated discounted product line taxes.
                    var estimatedProductLineTax = EstimateProductLineTax(allLineItems, invoice.PricesIncludeTax, currencyCode);
                    shippingTax = estimatedProductLineTax > 0m
                        ? Math.Clamp(
                            currencyService.Round(providerTotalTax - estimatedProductLineTax, currencyCode),
                            0m,
                            providerTotalTax)
                        : 0m;
                }
            }
        }

        var providerLineTax = Math.Max(0m, currencyService.Round(providerTotalTax - shippingTax, currencyCode));

        var netSubTotal = invoice.PricesIncludeTax
            ? Math.Max(0m, currencyService.Round(invoice.AdjustedSubTotal - giftCardTotal - providerLineTax, currencyCode))
            : Math.Max(0m, currencyService.Round(invoice.AdjustedSubTotal - giftCardTotal, currencyCode));

        var lineItems = BuildLifecycleLineItems(
            invoice,
            allLineItems,
            isTaxExempt,
            enableCrossBorderDynamicVat,
            homeTaxRatesByGroup,
            netSubTotal,
            providerLineTax,
            currencyCode);

        var providerCoveredTotal = TryGetExtendedDataDecimal(invoice, TaxLifecycleExtendedDataKeys.ProviderCoveredTotal, out var persistedCoveredTotal) &&
                                   persistedCoveredTotal > 0m
            ? currencyService.Round(persistedCoveredTotal, currencyCode)
            : currencyService.Round(netSubTotal + netShipping + providerTotalTax, currencyCode);

        return new InvoiceTaxSummary(
            NetSubTotal: netSubTotal,
            NetShipping: netShipping,
            ShippingTax: shippingTax,
            ProviderTotalTax: providerTotalTax,
            ProviderCoveredTotal: providerCoveredTotal,
            LineItems: lineItems);
    }

    private decimal CalculatePaymentFeeTax(
        Invoice invoice,
        List<LineItem> allLineItems,
        bool isTaxExempt,
        string currencyCode)
    {
        var paymentFee = invoice.PaymentFee is > 0m ? invoice.PaymentFee.Value : 0m;
        if (isTaxExempt || paymentFee <= 0m)
        {
            return 0m;
        }

        var feeLines = allLineItems
            .Where(li => li.LineItemType == LineItemType.PaymentFee && li.IsTaxable && li.TaxRate > 0m)
            .ToList();
        if (feeLines.Count == 0)
        {
            return 0m;
        }

        var grossFeeTotal = allLineItems
            .Where(li => li.LineItemType == LineItemType.PaymentFee)
            .Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity)));
        if (grossFeeTotal <= 0m)
        {
            return 0m;
        }

        var weightedFeeRate = feeLines.Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity)) * li.TaxRate) / grossFeeTotal;
        return currencyService.Round(paymentFee * (weightedFeeRate / 100m), currencyCode);
    }

    private decimal EstimateProductLineTax(List<LineItem> allLineItems, bool pricesIncludeTax, string currencyCode)
    {
        var discountedLines = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
            allLineItems,
            currencyService,
            currencyCode,
            pricesIncludeTax);
        if (discountedLines.Count == 0)
        {
            return 0m;
        }

        var lineRatesById = new Dictionary<Guid, decimal>();
        foreach (var li in allLineItems)
        {
            if (li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            {
                lineRatesById[li.Id] = li.IsTaxable && li.TaxRate > 0m ? li.TaxRate : 0m;
            }
        }

        var sum = 0m;
        foreach (var item in discountedLines)
        {
            if (!item.IsTaxable || item.Quantity <= 0 || !item.LineItemId.HasValue)
            {
                continue;
            }

            if (lineRatesById.TryGetValue(item.LineItemId.Value, out var rate) && rate > 0m)
            {
                var lineTotal = currencyService.Round(item.Amount * item.Quantity, currencyCode);
                sum += item.PricesIncludeTax == true
                    ? lineTotal - currencyService.Round(lineTotal / (1m + (rate / 100m)), currencyCode)
                    : currencyService.Round(lineTotal * (rate / 100m), currencyCode);
            }
        }

        return currencyService.Round(sum, currencyCode);
    }

    private static decimal? ResolveEffectiveShippingRateForFallback(
        Invoice invoice,
        List<LineItem> allLineItems,
        bool allowProductRateFallback,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup = null)
    {
        if (homeTaxRatesByGroup == null &&
            TryGetExtendedDataDecimal(invoice, Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var explicitRate) &&
            explicitRate > 0m)
        {
            return explicitRate;
        }

        if (!allowProductRateFallback)
        {
            return null;
        }

        var sellable = allLineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon && li.Quantity > 0)
            .ToList();
        if (sellable.Count == 0)
        {
            return null;
        }

        var totalWeight = 0m;
        var weightedRateSum = 0m;
        foreach (var li in sellable)
        {
            var lineTotal = Math.Max(0m, li.Amount * li.Quantity);
            var rate = li.IsTaxable
                ? (homeTaxRatesByGroup != null &&
                   li.TaxGroupId.HasValue &&
                   homeTaxRatesByGroup.TryGetValue(li.TaxGroupId.Value, out var homeRate) &&
                   homeRate > 0m
                    ? homeRate
                    : (li.TaxRate > 0m ? li.TaxRate : 0m))
                : 0m;
            var weight = li.GetPricesIncludeTax(invoice.PricesIncludeTax) && rate > 0m
                ? lineTotal / (1m + (rate / 100m))
                : lineTotal;
            totalWeight += weight;
            weightedRateSum += weight * rate;
        }

        return totalWeight > 0m && weightedRateSum > 0m
            ? weightedRateSum / totalWeight
            : (TryGetExtendedDataDecimal(invoice, Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var fallbackExplicit) && fallbackExplicit > 0m
                ? fallbackExplicit
                : null);
    }

    private List<TaxTransactionLifecycleLineItem> BuildLifecycleLineItems(
        Invoice invoice,
        List<LineItem> allLineItems,
        bool isTaxExempt,
        bool enableCrossBorderDynamicVat,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup,
        decimal targetNetSubTotal,
        decimal targetLineTax,
        string currencyCode)
    {
        var productLines = allLineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon && li.Quantity > 0)
            .ToList();

        if (productLines.Count == 0)
        {
            return [];
        }

        var discountedLines = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
            allLineItems,
            currencyService,
            currencyCode,
            invoice.PricesIncludeTax);
        var discountedById = new Dictionary<Guid, TaxableLineItem>();
        foreach (var discounted in discountedLines)
        {
            if (discounted.LineItemId.HasValue)
            {
                discountedById[discounted.LineItemId.Value] = discounted;
            }
        }

        var drafts = new List<LifecycleLineDraft>(productLines.Count);
        foreach (var line in productLines)
        {
            var grossOriginalTotal = currencyService.Round(line.Amount * line.Quantity, currencyCode);
            var discountedUnitAmount = discountedById.TryGetValue(line.Id, out var discountedItem)
                ? discountedItem.Amount
                : line.Amount;
            var discountedTotal = currencyService.Round(discountedUnitAmount * line.Quantity, currencyCode);

            var lineIncludesTax = line.GetPricesIncludeTax(invoice.PricesIncludeTax);

            // Under PricesIncludeTax with TaxExempt or EnableCrossBorderDynamicVat, catalog line.Amount embeds
            // the store's home VAT rate even when destination line.TaxRate is 0% or a different foreign VAT rate.
            decimal embeddedVatRate = 0m;
            if (lineIncludesTax && line.IsTaxable)
            {
                if ((isTaxExempt || enableCrossBorderDynamicVat) &&
                    line.TaxGroupId.HasValue &&
                    homeTaxRatesByGroup != null &&
                    homeTaxRatesByGroup.TryGetValue(line.TaxGroupId.Value, out var resolvedHomeRate) &&
                    resolvedHomeRate > 0m)
                {
                    embeddedVatRate = resolvedHomeRate;
                }
                else if (line.TaxRate > 0m)
                {
                    embeddedVatRate = line.TaxRate;
                }
            }

            decimal netLineTotal;
            decimal lineTax;
            if (lineIncludesTax)
            {
                if (isTaxExempt)
                {
                    netLineTotal = embeddedVatRate > 0m
                        ? currencyService.Round(discountedTotal / (1m + (embeddedVatRate / 100m)), currencyCode)
                        : discountedTotal;
                    lineTax = 0m;
                }
                else if (enableCrossBorderDynamicVat)
                {
                    netLineTotal = embeddedVatRate > 0m
                        ? currencyService.Round(discountedTotal / (1m + (embeddedVatRate / 100m)), currencyCode)
                        : discountedTotal;
                    lineTax = line.IsTaxable && line.TaxRate > 0m
                        ? currencyService.Round(netLineTotal * (line.TaxRate / 100m), currencyCode)
                        : 0m;
                }
                else if (embeddedVatRate > 0m)
                {
                    netLineTotal = currencyService.Round(discountedTotal / (1m + (embeddedVatRate / 100m)), currencyCode);
                    lineTax = Math.Max(0m, currencyService.Round(discountedTotal - netLineTotal, currencyCode));
                }
                else
                {
                    netLineTotal = discountedTotal;
                    lineTax = 0m;
                }
            }
            else
            {
                netLineTotal = discountedTotal;
                lineTax = !isTaxExempt && line.IsTaxable && line.TaxRate > 0m
                    ? currencyService.Round(netLineTotal * (line.TaxRate / 100m), currencyCode)
                    : 0m;
            }

            var undiscountedNetUnitPrice = lineIncludesTax && embeddedVatRate > 0m
                ? currencyService.Round(line.Amount / (1m + (embeddedVatRate / 100m)), currencyCode)
                : line.Amount;

            drafts.Add(new LifecycleLineDraft(
                line: line,
                hasDiscount: discountedTotal < grossOriginalTotal,
                undiscountedNetUnitPrice: undiscountedNetUnitPrice)
            {
                NetLineTotal = netLineTotal,
                LineTax = lineTax
            });
        }

        // Reconcile sum(NetLineTotal) to targetNetSubTotal (accounts for rounding, exempt home VAT stripping, or order-level adjustments).
        ReconcileLineNetTotals(drafts, targetNetSubTotal, currencyCode);

        // Reconcile sum(LineTax) to targetLineTax (providerTotalTax - shippingTax).
        ReconcileLineTaxes(drafts, targetLineTax, currencyCode);

        var results = new List<TaxTransactionLifecycleLineItem>(drafts.Count);
        foreach (var draft in drafts)
        {
            var line = draft.Line;
            var undiscountedNetTotal = currencyService.Round(draft.UndiscountedNetUnitPrice * line.Quantity, currencyCode);
            decimal unitPrice;
            decimal discount;

            if (draft.HasDiscount || undiscountedNetTotal > draft.NetLineTotal)
            {
                if (undiscountedNetTotal >= draft.NetLineTotal)
                {
                    unitPrice = draft.UndiscountedNetUnitPrice;
                    discount = currencyService.Round(undiscountedNetTotal - draft.NetLineTotal, currencyCode);
                }
                else
                {
                    unitPrice = line.Quantity == 1
                        ? draft.NetLineTotal
                        : Math.Round(draft.NetLineTotal / line.Quantity, 6, MidpointRounding.AwayFromZero);
                    discount = 0m;
                }
            }
            else
            {
                discount = 0m;
                unitPrice = line.Quantity == 1
                    ? draft.NetLineTotal
                    : (undiscountedNetTotal == draft.NetLineTotal
                        ? draft.UndiscountedNetUnitPrice
                        : Math.Round(draft.NetLineTotal / line.Quantity, 6, MidpointRounding.AwayFromZero));
            }

            results.Add(new TaxTransactionLifecycleLineItem
            {
                LineItemId = line.Id,
                Sku = string.IsNullOrWhiteSpace(line.Sku) ? line.Id.ToString("N") : line.Sku,
                Name = string.IsNullOrWhiteSpace(line.Name) ? "Item" : line.Name,
                Quantity = line.Quantity,
                UnitPrice = unitPrice,
                Discount = discount,
                TaxAmount = draft.LineTax,
                TaxGroupId = line.TaxGroupId,
                IsTaxable = line.IsTaxable
            });
        }

        return results;
    }

    private void ReconcileLineNetTotals(List<LifecycleLineDraft> drafts, decimal targetNetSubTotal, string currencyCode)
    {
        if (drafts.Count == 0)
        {
            return;
        }

        var currentSum = currencyService.Round(drafts.Sum(d => d.NetLineTotal), currencyCode);
        var diff = currencyService.Round(targetNetSubTotal - currentSum, currencyCode);
        if (diff == 0m)
        {
            return;
        }

        if (targetNetSubTotal <= 0m)
        {
            foreach (var draft in drafts)
            {
                draft.NetLineTotal = 0m;
            }
            return;
        }

        if (currentSum > 0m && Math.Abs(diff) > 0.05m * drafts.Count)
        {
            var allocated = 0m;
            for (var i = 0; i < drafts.Count; i++)
            {
                if (i == drafts.Count - 1)
                {
                    drafts[i].NetLineTotal = Math.Max(0m, currencyService.Round(targetNetSubTotal - allocated, currencyCode));
                }
                else
                {
                    var scaled = currencyService.Round(targetNetSubTotal * (drafts[i].NetLineTotal / currentSum), currencyCode);
                    drafts[i].NetLineTotal = Math.Max(0m, scaled);
                    allocated += drafts[i].NetLineTotal;
                }
            }
            return;
        }

        var targetDraft = drafts.OrderByDescending(d => d.NetLineTotal).First();
        targetDraft.NetLineTotal = Math.Max(0m, currencyService.Round(targetDraft.NetLineTotal + diff, currencyCode));
    }

    private void ReconcileLineTaxes(List<LifecycleLineDraft> drafts, decimal targetLineTax, string currencyCode)
    {
        if (drafts.Count == 0)
        {
            return;
        }

        if (targetLineTax <= 0m)
        {
            foreach (var draft in drafts)
            {
                draft.LineTax = 0m;
            }
            return;
        }

        var currentTaxSum = currencyService.Round(drafts.Sum(d => d.LineTax), currencyCode);
        var taxDiff = currencyService.Round(targetLineTax - currentTaxSum, currencyCode);
        if (taxDiff == 0m)
        {
            return;
        }

        var candidates = drafts.Where(d => d.Line.IsTaxable && d.NetLineTotal > 0m).ToList();
        if (candidates.Count == 0)
        {
            candidates = drafts.Where(d => d.NetLineTotal > 0m).ToList();
        }

        if (candidates.Count == 0)
        {
            candidates = drafts;
        }

        if (currentTaxSum > 0m && Math.Abs(taxDiff) <= 0.05m * candidates.Count)
        {
            var largest = candidates.OrderByDescending(d => d.LineTax).ThenByDescending(d => d.NetLineTotal).First();
            largest.LineTax = Math.Max(0m, currencyService.Round(largest.LineTax + taxDiff, currencyCode));
            return;
        }

        var weightBase = currentTaxSum > 0m
            ? candidates.Sum(d => d.LineTax)
            : candidates.Sum(d => d.NetLineTotal);

        var allocated = 0m;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (i == candidates.Count - 1)
            {
                candidates[i].LineTax = Math.Max(0m, currencyService.Round(targetLineTax - allocated, currencyCode));
            }
            else
            {
                var weight = currentTaxSum > 0m ? candidates[i].LineTax : candidates[i].NetLineTotal;
                var portion = weightBase > 0m ? weight / weightBase : (1m / candidates.Count);
                var computed = Math.Max(0m, currencyService.Round(targetLineTax * portion, currencyCode));
                candidates[i].LineTax = computed;
                allocated += computed;
            }
        }
    }

    private async Task PersistInvoiceExtendedDataAsync(
        Guid invoiceId,
        Action<Dictionary<string, object>> mutate,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var persisted = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);
            if (persisted == null)
            {
                return false;
            }

            var updated = persisted.ExtendedData != null
                ? new Dictionary<string, object>(persisted.ExtendedData)
                : new Dictionary<string, object>();

            mutate(updated);
            persisted.ExtendedData = updated;
            persisted.DateUpdated = DateTime.UtcNow;

            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();
    }

    private static Dictionary<string, string>? ExtractTaxProviderExtendedData(Invoice invoice)
    {
        var exemptionType = GetExtendedDataString(invoice, TaxLifecycleExtendedDataKeys.TaxJarExemptionType);
        if (string.IsNullOrWhiteSpace(exemptionType))
        {
            return null;
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [TaxLifecycleExtendedDataKeys.TaxJarExemptionType] = exemptionType
        };
    }

    private static Address? ResolveEffectiveDestinationAddress(Invoice invoice)
    {
        if (!string.IsNullOrWhiteSpace(invoice.ShippingAddress?.CountryCode))
        {
            return invoice.ShippingAddress;
        }

        if (!string.IsNullOrWhiteSpace(invoice.BillingAddress?.CountryCode))
        {
            return invoice.BillingAddress;
        }

        return null;
    }

    private static string? GetEffectiveTransactionId(Invoice invoice)
    {
        var recorded = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId);
        if (!string.IsNullOrWhiteSpace(recorded))
        {
            return recorded;
        }

        var initial = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderTransactionId);
        return string.IsNullOrWhiteSpace(initial) ? null : initial;
    }

    private static string? GetExtendedDataString(Invoice invoice, string key)
    {
        if (invoice.ExtendedData == null || !invoice.ExtendedData.TryGetValue(key, out var raw))
        {
            return null;
        }

        var unwrapped = raw?.UnwrapJsonElement()?.ToString();
        return string.IsNullOrWhiteSpace(unwrapped) ? null : unwrapped.Trim();
    }

    private static bool GetExtendedDataBool(Invoice invoice, string key)
        => TryGetExtendedDataBool(invoice, key, out var value) && value;

    private static bool TryGetExtendedDataBool(Invoice invoice, string key, out bool value)
    {
        value = false;
        if (invoice.ExtendedData == null || !invoice.ExtendedData.TryGetValue(key, out var raw))
        {
            return false;
        }

        var unwrapped = raw?.UnwrapJsonElement();
        switch (unwrapped)
        {
            case bool b:
                value = b;
                return true;
            case string s when bool.TryParse(s, out var parsed):
                value = parsed;
                return true;
            default:
                return false;
        }
    }

    private static bool TryGetExtendedDataDecimal(Invoice invoice, string key, out decimal value)
    {
        value = 0m;
        if (invoice.ExtendedData == null || !invoice.ExtendedData.TryGetValue(key, out var raw))
        {
            return false;
        }

        var unwrapped = raw?.UnwrapJsonElement();
        switch (unwrapped)
        {
            case decimal d:
                value = d;
                return true;
            case int i:
                value = i;
                return true;
            case long l:
                value = l;
                return true;
            case double dbl:
                value = Convert.ToDecimal(dbl, CultureInfo.InvariantCulture);
                return true;
            case string s when decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed):
                value = parsed;
                return true;
            default:
                return false;
        }
    }

    private static async Task<IDisposable> AcquireInvoiceLockAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        InvoiceLockEntry entry;
        lock (InvoiceLockTableGuard)
        {
            entry = InvoiceLocks.GetOrAdd(invoiceId, _ => new InvoiceLockEntry());
            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
            return new InvoiceLockLease(invoiceId, entry);
        }
        catch
        {
            ReleaseInvoiceLockReference(invoiceId, entry, releaseSemaphore: false);
            throw;
        }
    }

    private static void ReleaseInvoiceLockReference(Guid invoiceId, InvoiceLockEntry entry, bool releaseSemaphore)
    {
        var shouldDispose = false;
        lock (InvoiceLockTableGuard)
        {
            if (releaseSemaphore)
            {
                entry.Semaphore.Release();
            }

            entry.RefCount--;
            if (entry.RefCount == 0 && InvoiceLocks.TryGetValue(invoiceId, out var current) && ReferenceEquals(current, entry))
            {
                InvoiceLocks.TryRemove(invoiceId, out _);
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            entry.Semaphore.Dispose();
        }
    }

    private static string BuildCommittedFingerprint(
        string providerAlias,
        string? transactionId,
        InvoiceTaxSummary summary)
    {
        return FormattableString.Invariant(
            $"{providerAlias.Trim().ToLowerInvariant()}|{transactionId ?? string.Empty}|{summary.NetSubTotal:F4}|{summary.NetShipping:F4}|{summary.ProviderTotalTax:F4}|{summary.LineItems.Count}");
    }

    private static int GetExtendedDataInt(Invoice invoice, string key)
    {
        if (invoice.ExtendedData == null || !invoice.ExtendedData.TryGetValue(key, out var raw))
        {
            return 0;
        }

        var unwrapped = raw?.UnwrapJsonElement();
        return unwrapped switch
        {
            int i => i,
            long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
            decimal d => (int)d,
            string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0
        };
    }

    private static HashSet<string> ParseRecordedRefundIds(Invoice invoice)
        => ParseRecordedRefundIds(invoice.ExtendedData);

    private static HashSet<string> ParseRecordedRefundIds(Dictionary<string, object>? extendedData)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (extendedData == null ||
            !extendedData.TryGetValue(Constants.ExtendedDataKeys.TaxProviderRefundedPaymentIds, out var raw))
        {
            return set;
        }

        var json = raw?.UnwrapJsonElement()?.ToString();
        if (string.IsNullOrWhiteSpace(json))
        {
            return set;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(json);
            if (parsed != null)
            {
                foreach (var item in parsed)
                {
                    if (!string.IsNullOrWhiteSpace(item))
                    {
                        set.Add(item.Trim());
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed history list and allow idempotency tracking to recover cleanly.
        }

        return set;
    }

    private sealed record InvoiceTaxSummary(
        decimal NetSubTotal,
        decimal NetShipping,
        decimal ShippingTax,
        decimal ProviderTotalTax,
        decimal ProviderCoveredTotal,
        List<TaxTransactionLifecycleLineItem> LineItems);

    private sealed class LifecycleLineDraft(LineItem line, bool hasDiscount, decimal undiscountedNetUnitPrice)
    {
        public LineItem Line { get; } = line;
        public bool HasDiscount { get; } = hasDiscount;
        public decimal UndiscountedNetUnitPrice { get; } = undiscountedNetUnitPrice;
        public decimal NetLineTotal { get; set; }
        public decimal LineTax { get; set; }
    }
}
