using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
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
    IStoreContext? storeContext = null)
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<InvoiceCancelledNotification>,
      INotificationAsyncHandler<PaymentRefundedNotification>
{
    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken)
        => HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken)
        => HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    public async Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken cancellationToken)
    {
        try
        {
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

            using var storeScope = BeginInvoiceStoreScope(invoice);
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

            var result = await lifecycleProvider.VoidTransactionAsync(
                new TaxTransactionVoidRequest
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    TransactionId = transactionId,
                    Reason = notification.Reason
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
                cancellationToken);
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

            using var storeScope = BeginInvoiceStoreScope(invoice);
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

            var totalShipping = invoice.Orders?.Sum(o => o.ShippingCost) ?? 0m;
            var isFullRefund = invoice.Total > 0m && refundAmount >= invoice.Total;
            var ratio = invoice.Total > 0m
                ? Math.Clamp(refundAmount / invoice.Total, 0m, 1m)
                : 0m;

            var refundTaxAmount = isFullRefund
                ? invoice.Tax
                : currencyService.Round(invoice.Tax * ratio, invoice.CurrencyCode);
            var refundShippingAmount = isFullRefund
                ? totalShipping
                : currencyService.Round(totalShipping * ratio, invoice.CurrencyCode);

            var shippingAddress = ResolveEffectiveDestinationAddress(invoice);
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
                    RefundAmount = refundAmount,
                    OriginalInvoiceTotal = invoice.Total,
                    RefundTaxAmount = refundTaxAmount,
                    RefundShippingAmount = refundShippingAmount,
                    IsFullRefund = isFullRefund,
                    ShippingAddress = shippingAddress,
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
                cancellationToken);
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

    private async Task HandlePaymentSettledAsync(Payment payment, CancellationToken cancellationToken)
    {
        if (!payment.PaymentSuccess || payment.PaymentType != PaymentType.Payment)
        {
            return;
        }

        try
        {
            var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(payment.InvoiceId, cancellationToken);
            if (paymentStatus != InvoicePaymentStatus.Paid)
            {
                return;
            }

            var invoice = await invoiceService.GetInvoiceAsync(payment.InvoiceId, cancellationToken);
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

            if (!string.IsNullOrWhiteSpace(GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc)))
            {
                return;
            }

            using var storeScope = BeginInvoiceStoreScope(invoice);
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

            var lineItems = BuildLifecycleLineItems(invoice);
            var shippingTotal = invoice.Orders?.Sum(o => o.ShippingCost) ?? 0m;
            var isTaxExempt = GetExtendedDataBool(invoice, Constants.ExtendedDataKeys.IsTaxExempt);
            var taxExemptionNumber = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxExemptionNumber);

            var result = await lifecycleProvider.CommitTransactionAsync(
                new TaxTransactionCommitRequest
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    TransactionId = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderTransactionId),
                    CurrencyCode = invoice.CurrencyCode,
                    TransactionDateUtc = invoice.DateCreated == default ? DateTime.UtcNow : invoice.DateCreated,
                    SubTotal = invoice.AdjustedSubTotal,
                    ShippingAmount = shippingTotal,
                    TotalTax = invoice.Tax,
                    ShippingAddress = destinationAddress,
                    BillingAddress = invoice.BillingAddress,
                    CustomerId = invoice.CustomerId == Guid.Empty ? null : invoice.CustomerId,
                    CustomerEmail = invoice.BillingAddress?.Email,
                    IsTaxExempt = isTaxExempt,
                    TaxExemptionNumber = taxExemptionNumber,
                    LineItems = lineItems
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
                },
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error synchronizing tax transaction commit for paid invoice {InvoiceId} after payment {PaymentId}.",
                payment.InvoiceId,
                payment.Id);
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

    private IDisposable? BeginInvoiceStoreScope(Invoice invoice)
    {
        if (storeContext == null || !invoice.StoreId.HasValue || invoice.StoreId.Value == Guid.Empty)
        {
            return null;
        }

        if (storeContext.CurrentStoreId == invoice.StoreId.Value)
        {
            return null;
        }

        return storeContext.BeginScope(invoice.StoreId.Value);
    }

    private async Task PersistInvoiceExtendedDataAsync(
        Guid invoiceId,
        Action<Dictionary<string, object>> mutate,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync(async db =>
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

    private List<TaxTransactionLifecycleLineItem> BuildLifecycleLineItems(Invoice invoice)
    {
        var results = new List<TaxTransactionLifecycleLineItem>();
        var orderLines = invoice.Orders?
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        if (orderLines == null || orderLines.Count == 0)
        {
            return results;
        }

        foreach (var line in orderLines)
        {
            if (line.Quantity <= 0)
            {
                continue;
            }

            var lineSubtotal = currencyService.Round(line.Amount * line.Quantity, invoice.CurrencyCode);
            decimal lineTax;
            decimal netUnitPrice;

            if (invoice.PricesIncludeTax && line.IsTaxable && line.TaxRate > 0m)
            {
                var lineNet = currencyService.Round(lineSubtotal / (1m + (line.TaxRate / 100m)), invoice.CurrencyCode);
                lineTax = Math.Max(0m, currencyService.Round(lineSubtotal - lineNet, invoice.CurrencyCode));
                netUnitPrice = currencyService.Round(lineNet / line.Quantity, invoice.CurrencyCode);
            }
            else
            {
                lineTax = line.IsTaxable && line.TaxRate > 0m
                    ? currencyService.Round(lineSubtotal * (line.TaxRate / 100m), invoice.CurrencyCode)
                    : 0m;
                netUnitPrice = line.Amount;
            }

            results.Add(new TaxTransactionLifecycleLineItem
            {
                LineItemId = line.Id,
                Sku = string.IsNullOrWhiteSpace(line.Sku) ? line.Id.ToString("N") : line.Sku,
                Name = string.IsNullOrWhiteSpace(line.Name) ? "Item" : line.Name,
                Quantity = line.Quantity,
                UnitPrice = netUnitPrice,
                TaxAmount = lineTax,
                TaxGroupId = line.TaxGroupId,
                IsTaxable = line.IsTaxable
            });
        }

        return results;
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
    {
        if (invoice.ExtendedData == null || !invoice.ExtendedData.TryGetValue(key, out var raw))
        {
            return false;
        }

        var unwrapped = raw?.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => false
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
}
