using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services;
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
/// Side-effect handler: logs and swallows errors so payment/cancellation/refund workflows never fail. What the provider
/// did not record is marked on the invoice, and <see cref="TaxTransactionRetryJob"/> sends it again. Every request goes
/// through <see cref="TaxProviderLedger"/>.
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
      INotificationAsyncHandler<PaymentRefundedNotification>,
      INotificationAsyncHandler<PaymentRefundFailedNotification>,
      INotificationAsyncHandler<ReturnRefundedNotification>
{
    private static readonly ConcurrentDictionary<Guid, InvoiceLockEntry> InvoiceLocks = new();
    private static readonly Lock InvoiceLockTableGuard = new();

    private const int MaxRetryPasses = 5;

    private enum CommitOutcome
    {
        NotRecorded,
        NotPaidInFull,
        AlreadyRecorded,
        Recorded
    }

    private enum RequestOutcome
    {
        /// <summary>Refused, not answered, or not sent because another server was first. A retry is set.</summary>
        NotRecorded,

        /// <summary>The provider does not keep such records.</summary>
        NotApplicable,
        Recorded
    }

    /// <summary>
    /// The order changed, or another server sent something, while this one was busy: compare the order again.
    /// </summary>
    private bool _isOutdated;

    // State of RetryAsync, which has an instance of its own
    private bool _isRetry;
    private bool _hasFailed;

    /// <summary>Something is due, but the order is on hold or the provider is switched off.</summary>
    private bool _isPostponed;

    /// <summary>
    /// The provider could not be loaded, or its settings cannot be read. Nothing is recorded until somebody solves that.
    /// </summary>
    private bool _isProviderMissing;
    private bool _requiresManualReconciliation;

    /// <summary>False when nothing was due.</summary>
    internal bool HasAskedProvider { get; private set; }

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
        => RunAsync(
            notification.Payment.InvoiceId,
            () => HandlePaymentSettledAsync(notification.Payment, cancellationToken),
            cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken)
        => RunAsync(
            notification.Payment.InvoiceId,
            () => HandlePaymentSettledAsync(notification.Payment, cancellationToken),
            cancellationToken);

    public async Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        if (notification.OldStatus != OrderStatus.OnHold ||
            notification.NewStatus is OrderStatus.OnHold or OrderStatus.Cancelled ||
            notification.Order.InvoiceId == Guid.Empty)
        {
            return;
        }

        await RunAsync(
            notification.Order.InvoiceId,
            async () =>
            {
                await CommitWithRefundsAsync(notification.Order.InvoiceId, cancellationToken);

                // A recorded sale that was changed during the hold
                await AmendCommittedInvoiceIfNeededAsync(notification.Order.InvoiceId, cancellationToken);
            },
            cancellationToken);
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

        await RunAsync(
            notification.Invoice.Id,
            () => AmendCommittedInvoiceIfNeededAsync(notification.Invoice.Id, cancellationToken),
            cancellationToken);
    }

    public Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken cancellationToken)
        => RunAsync(
            notification.Invoice.Id,
            () => RecordCancellationAsync(notification.Invoice, notification.Reason, cancellationToken),
            cancellationToken);

    public Task HandleAsync(PaymentRefundedNotification notification, CancellationToken cancellationToken)
        => RunAsync(
            notification.RefundPayment.InvoiceId,
            () => RecordRefundAsync(
                notification.RefundPayment.InvoiceId,
                new TaxRefund(
                    notification.RefundPayment.Id,
                    notification.RefundAmount,
                    notification.RefundPayment.DateCreated,
                    IsMade: true,
                    notification.RefundReason),
                cancellationToken),
            cancellationToken);

    /// <summary>Without the refund, an item that was added after it can be paid already. That item is then still to be recorded.</summary>
    public Task HandleAsync(PaymentRefundFailedNotification notification, CancellationToken cancellationToken)
        => RunAsync(
            notification.RefundPayment.InvoiceId,
            () => AmendCommittedInvoiceIfNeededAsync(notification.RefundPayment.InvoiceId, cancellationToken),
            cancellationToken);

    public async Task HandleAsync(ReturnRefundedNotification notification, CancellationToken cancellationToken)
    {
        // Money that went back has a notification of its own
        if (notification.RefundPayment != null || notification.GiftCard == null)
        {
            return;
        }

        var invoiceId = notification.Return.InvoiceId;
        await RunAsync(
            invoiceId,
            async () =>
            {
                var storeCredits = await LoadStoreCreditsAsync(invoiceId, cancellationToken);
                if (storeCredits.FirstOrDefault(c => c.Id == notification.Return.Id) is { } storeCredit)
                {
                    await RecordRefundAsync(invoiceId, storeCredit, cancellationToken);
                }
            },
            cancellationToken);
    }

    /// <summary>
    /// Handles a notification. A change that is made while the provider works on this one sends nothing itself, on any
    /// server, so what is still missing afterwards is sent here.
    /// </summary>
    private async Task RunAsync(Guid invoiceId, Func<Task> handle, CancellationToken cancellationToken)
    {
        try
        {
            _isOutdated = false;
            _isProviderMissing = false;
            await handle();
            if (_isProviderMissing && !_isOutdated)
            {
                await MarkProviderMissingAsync(invoiceId);
            }

            if (_isOutdated)
            {
                await new TaxTransactionLifecycleHandler(
                        invoiceService,
                        paymentService,
                        taxProviderManager,
                        efCoreScopeProvider,
                        currencyService,
                        logger,
                        storeContext,
                        storeSettingsService,
                        warehouseService,
                        taxService,
                        multiStoreService)
                    .RetryAsync(invoiceId, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            // The retry job goes on
            logger.LogError(ex, "Error bringing the tax provider's records of invoice {InvoiceId} up to date.", invoiceId);
        }
    }

    /// <summary>
    /// Brings the provider's records of an invoice up to date after an earlier failure: compares what the provider has
    /// confirmed with what the order is now, and sends the difference. A request without an answer goes first, then the sale
    /// or its change and the refunds in their order, or the cancellation. Use a new instance for each call.
    /// </summary>
    /// <remarks>
    /// While an invoice waits for its retry, the notifications of further changes send nothing. So the mark is only removed
    /// when the order did not change since it was compared.
    /// </remarks>
    /// <returns>True when nothing is left to send.</returns>
    internal async Task<bool> RetryAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        _isRetry = true;
        for (var pass = 0; pass < MaxRetryPasses; pass++)
        {
            _isPostponed = false;
            _isProviderMissing = false;
            _requiresManualReconciliation = false;

            var orderState = await ReadOrderStateAsync(invoiceId, cancellationToken);
            await SendDifferenceAsync(invoiceId, cancellationToken);
            if (_hasFailed || _isOutdated)
            {
                return false;
            }

            if (await FinishRetryAsync(invoiceId, orderState))
            {
                return !_isPostponed;
            }
        }

        // The order keeps changing. The mark is still there, so the next run goes on.
        return false;
    }

    private async Task SendDifferenceAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        await SettleOpenRequestAsync(invoiceId, cancellationToken);
        if (CannotGoOn())
        {
            return;
        }

        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
        if (invoice == null || invoice.IsDeleted)
        {
            return;
        }

        // Takes back the whole sale, so a refund that is not recorded yet does not matter any more
        if (invoice.IsCancelled)
        {
            await RecordCancellationAsync(invoice, invoice.CancellationReason ?? "Invoice cancelled", cancellationToken);
            return;
        }

        if (GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc) != null)
        {
            await AmendCommittedInvoiceIfNeededAsync(invoice.Id, cancellationToken);
        }
        else
        {
            await CommitInvoiceIfEligibleAsync(invoice.Id, cancellationToken);
        }

        if (!CannotGoOn())
        {
            await RecordMissingRefundsAsync(invoice.Id, cancellationToken);
        }

        bool CannotGoOn() => _hasFailed || _isPostponed || _isOutdated;
    }

    /// <summary>
    /// Sends the request that has no answer again, exactly as it was, also when it is no longer due. The provider then has
    /// it once, and we know that it has.
    /// </summary>
    private async Task SettleOpenRequestAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        using var invoiceLock = await AcquireInvoiceLockAsync(invoiceId, cancellationToken);
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
        if (invoice == null || TaxProviderLedger.GetOpenRequest(invoice.ExtendedData) is not { } request)
        {
            return;
        }

        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, cancellationToken);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
        var lifecycleProvider = await ResolveLifecycleProviderAsync(
            GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderAlias) ?? string.Empty,
            cancellationToken);
        if (lifecycleProvider == null)
        {
            _isPostponed = true;
            return;
        }

        var reason = invoice.Payments?.FirstOrDefault(p => p.Id.ToString("N") == request.ReturnKey)?.RefundReason
            ?? invoice.CancellationReason;
        await AskAsync(invoice, lifecycleProvider, request, reason, isRepeat: true, cancellationToken);
    }

    /// <summary>
    /// Stores a request and then sends it. All requests to the provider go through here.
    /// </summary>
    /// <param name="answers">The provider's answers that the request was made from, see <see cref="TaxProviderLedger.GetAnswers"/>.</param>
    /// <param name="isStillDue">Asked in the transaction that stores the request, when it depends on more than the answers.</param>
    /// <returns>The outcome, and the provider's answers with this one.</returns>
    private async Task<(RequestOutcome Outcome, string Answers)> SendAsync(
        Invoice invoice,
        ITaxTransactionLifecycleProvider lifecycleProvider,
        TaxProviderRequest request,
        string answers,
        string? reason,
        CancellationToken cancellationToken,
        Func<MerchelloDbContext, Task<bool>>? isStillDue = null)
    {
        var isOpen = false;
        await PersistInvoiceAsync(
            invoice.Id,
            (_, data) => isOpen = TaxProviderLedger.TryOpen(data, answers, request, DateTime.UtcNow),
            cancellationToken,
            isStillDue);
        if (!isOpen)
        {
            _isOutdated = true;
            return (RequestOutcome.NotRecorded, answers);
        }

        return await AskAsync(invoice, lifecycleProvider, request, reason, isRepeat: false, cancellationToken);
    }

    /// <summary>
    /// Writes a change that the provider does not have to be told, unless another server has sent something meanwhile.
    /// </summary>
    private Task RecordWithoutRequestAsync(Invoice invoice, Action<Dictionary<string, object>> mutate)
    {
        var answers = TaxProviderLedger.GetAnswers(invoice.ExtendedData);
        return PersistInvoiceExtendedDataAsync(
            invoice.Id,
            data =>
            {
                if (TaxProviderLedger.IsCurrent(data, answers, DateTime.UtcNow))
                {
                    mutate(data);
                }
                else
                {
                    _isOutdated = true;
                }
            },
            CancellationToken.None);
    }

    private async Task<(RequestOutcome Outcome, string Answers)> AskAsync(
        Invoice invoice,
        ITaxTransactionLifecycleProvider lifecycleProvider,
        TaxProviderRequest request,
        string? reason,
        bool isRepeat,
        CancellationToken cancellationToken)
    {
        TaxTransactionLifecycleResult result;
        try
        {
            result = await CallProviderAsync(invoice, lifecycleProvider, request, reason, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The tax provider's answer to {Subject} of invoice {InvoiceId} was lost.", request.Subject, invoice.Id);
            result = TaxTransactionLifecycleResult.Failed(ex.Message);
        }

        // A repeated request that the provider refuses, or does not want, says nothing about the first one
        if (!result.Success || (result.Skipped && isRepeat))
        {
            logger.LogWarning(
                "The tax provider '{ProviderAlias}' did not record {Subject} of invoice {InvoiceId} ({Kind} {TransactionId}): {Error}",
                GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderAlias),
                request.Subject,
                invoice.Id,
                request.Kind,
                request.TransactionId,
                result.ErrorMessage ?? "it is not set to record transactions");
            await RecordFailureAsync(
                invoice.Id,
                request.Subject,
                canBeRecorded: true,
                cancellationToken,
                request,
                isAnswer: result.IsRefused && !isRepeat);
            return (RequestOutcome.NotRecorded, string.Empty);
        }

        var isClosed = false;
        var answers = string.Empty;
        await PersistInvoiceAsync(
            invoice.Id,
            (persisted, data) =>
            {
                isClosed = TaxProviderLedger.TryClose(data, request.Id, out var closed);
                if (isClosed && !result.Skipped)
                {
                    // As it is stored now: part of the refund can have failed since it was sent
                    WriteAnswer(data, closed!, result.TransactionId);
                    TellStaffAboutOtherTax(persisted, closed!, result.ProviderTax);
                }
                else if (isClosed && request.Kind == TaxProviderRequestKind.Sale)
                {
                    // Nothing was missed, also when the shop lets its provider record sales later
                    data[TaxLifecycleExtendedDataKeys.NotRecordedByProvider] = true;
                }

                _isOutdated |= !isClosed || (closed?.HasOrderChanged == true && !_isRetry);
                answers = TaxProviderLedger.GetAnswers(data);
            },
            CancellationToken.None);
        return (
            !isClosed ? RequestOutcome.NotRecorded : result.Skipped ? RequestOutcome.NotApplicable : RequestOutcome.Recorded,
            answers);
    }

    private async Task<TaxTransactionLifecycleResult> CallProviderAsync(
        Invoice invoice,
        ITaxTransactionLifecycleProvider lifecycleProvider,
        TaxProviderRequest request,
        string? reason,
        CancellationToken cancellationToken)
    {
        HasAskedProvider = true;
        if (request.Kind == TaxProviderRequestKind.Void)
        {
            return await lifecycleProvider.VoidTransactionAsync(
                new TaxTransactionVoidRequest
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    TransactionId = request.TransactionId!,
                    Reason = request.IsCancellation ? reason : "Invoice edited",
                    ReferenceSuffix = request.Reference
                },
                cancellationToken);
        }

        var sale = request.Sale!;
        var customerId = invoice.CustomerId == Guid.Empty ? (Guid?)null : invoice.CustomerId;
        var originAddress = await ResolveOriginAddressAsync(invoice, cancellationToken);
        if (request.Kind == TaxProviderRequestKind.Return)
        {
            return await lifecycleProvider.RefundTransactionAsync(
                new TaxTransactionRefundRequest
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    OriginalTransactionId = request.TransactionId!,
                    RefundReference = request.Reference!,
                    RefundDateUtc = request.DateUtc,
                    CurrencyCode = invoice.CurrencyCode,
                    RefundAmount = request.Amount,
                    OriginalInvoiceTotal = sale.Total,
                    ProviderCoveredTotal = sale.Covered,
                    HasPriorRefunds = request.ReturnedBefore > 0m,
                    RefundTaxAmount = request.Tax,
                    RefundShippingAmount = request.Shipping,
                    IsFullRefund = request.IsFullReturn,
                    ShippingAddress = ResolveEffectiveDestinationAddress(invoice),
                    OriginAddress = originAddress,
                    CustomerId = customerId,
                    Reason = reason
                },
                cancellationToken);
        }

        var extendedData = ExtractTaxProviderExtendedData(invoice);
        if (request.Revision > 0)
        {
            extendedData ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            extendedData[TaxLifecycleExtendedDataKeys.AmendmentSequence] = request.Revision.ToString(CultureInfo.InvariantCulture);
        }

        return await lifecycleProvider.CommitTransactionAsync(
            new TaxTransactionCommitRequest
            {
                InvoiceId = invoice.Id,
                InvoiceNumber = invoice.InvoiceNumber,
                TransactionId = request.TransactionId,
                CurrencyCode = invoice.CurrencyCode,
                TransactionDateUtc = request.DateUtc,
                SubTotal = request.NetSubTotal,
                ShippingAmount = sale.Shipping,
                TotalTax = sale.Tax,
                ShippingAddress = ResolveEffectiveDestinationAddress(invoice) ?? new Address(),
                BillingAddress = invoice.BillingAddress,
                OriginAddress = originAddress,
                CustomerId = customerId,
                CustomerEmail = invoice.BillingAddress?.Email,
                IsTaxExempt = GetExtendedDataBool(invoice, Constants.ExtendedDataKeys.IsTaxExempt),
                TaxExemptionNumber = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxExemptionNumber),
                LineItems = request.LineItems,
                IsTaxCollectedWithoutProvider = request.IsTaxCollectedWithoutProvider,
                TaxAddress = request.IsTaxCollectedWithoutProvider && await IsTaxedByOriginAsync(cancellationToken) ? originAddress : null,
                ExtendedData = extendedData
            },
            cancellationToken);
    }

    /// <summary>
    /// Writes what the provider has now that it has confirmed a request.
    /// </summary>
    private void WriteAnswer(Dictionary<string, object> data, TaxProviderRequest request, string? transactionId)
    {
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        switch (request.Kind)
        {
            case TaxProviderRequestKind.Sale:
                data[Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc] = now;
                if (!string.IsNullOrWhiteSpace(transactionId))
                {
                    data[Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId] = transactionId;
                }

                if (request.Revision > 0)
                {
                    data[TaxLifecycleExtendedDataKeys.AmendmentSequence] = request.Revision;
                }

                data[TaxLifecycleExtendedDataKeys.CommittedFingerprint] = request.Fingerprint!;
                request.Sale!.Write(data);
                data.Remove(TaxLifecycleExtendedDataKeys.AmendmentVoidedTransactionId);
                data.Remove(TaxLifecycleExtendedDataKeys.PaidInPart);
                data.Remove(TaxLifecycleExtendedDataKeys.NotRecordedByProvider);
                if (!_isRetry)
                {
                    // A retry does this when nothing else is left to send
                    data.Remove(TaxLifecycleExtendedDataKeys.ReconciliationRequired);
                }

                break;
            case TaxProviderRequestKind.Return:
                AddRecordedReturn(data, [request.ReturnKey!, .. request.FailedPartKeys], request.ReturnedBefore + request.Amount);
                break;
            case TaxProviderRequestKind.Void when !request.IsCancellation:
                data[TaxLifecycleExtendedDataKeys.AmendmentVoidedTransactionId] = request.TransactionId!;
                break;
        }

        if (request.IsCancellation)
        {
            data[Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc] = now;
        }
    }

    /// <summary>
    /// Tells staff when the provider works out another tax for a sale than the customer paid. Each amount can be rounded in
    /// its own way, so two of the smallest units do not count.
    /// </summary>
    private void TellStaffAboutOtherTax(Invoice persisted, TaxProviderRequest request, decimal? providerTax)
    {
        if (request.Sale is not { } sale ||
            providerTax is not { } ownTax ||
            Math.Abs(ownTax - sale.Tax) <= 2m * GetSmallestUnit(persisted.CurrencyCode))
        {
            return;
        }

        var note = $"The customer paid {currencyService.FormatAmount(sale.Tax, persisted.CurrencyCode)} tax on this invoice, but the tax provider " +
                   $"works out {currencyService.FormatAmount(ownTax, persisted.CurrencyCode)}. Nothing was changed on the invoice or the payment. " +
                   $"Check the tax rates in Merchello and the sale {persisted.InvoiceNumber} at the tax provider.";
        if (persisted.Notes?.Any(n => n.Description == note) != true)
        {
            AddStaffNote(persisted, note);
        }
    }

    private decimal GetSmallestUnit(string currencyCode) => 1m / (decimal)Math.Pow(10, currencyService.GetDecimalPlaces(currencyCode));

    /// <summary>
    /// Leaves a change to whoever waits for the answer to an open request, or to the pending retry. They compare the order
    /// again before they finish.
    /// </summary>
    private async Task<bool> TryLeaveToRetryAsync(Invoice invoice)
    {
        if (_isRetry ||
            (!TaxTransactionRetrySchedule.IsPending(invoice.ExtendedData) &&
             TaxProviderLedger.GetOpenRequest(invoice.ExtendedData) == null))
        {
            return false;
        }

        var isLeft = false;
        await PersistInvoiceExtendedDataAsync(
            invoice.Id,
            data => isLeft = TaxProviderLedger.TryLeaveToOpenRequest(data, DateTime.UtcNow) || TaxTransactionRetrySchedule.IsPending(data),
            CancellationToken.None);
        return isLeft;
    }

    /// <summary>
    /// Removes the mark, or sets it for later when something could not be sent now.
    /// </summary>
    /// <returns>False when the order has changed since <paramref name="orderState"/>. Then nothing is written.</returns>
    private async Task<bool> FinishRetryAsync(Guid invoiceId, string? orderState)
    {
        using var invoiceLock = await AcquireInvoiceLockAsync(invoiceId, CancellationToken.None);
        return await PersistInvoiceAsync(
            invoiceId,
            (persisted, data) =>
            {
                if (_isPostponed)
                {
                    TaxTransactionRetrySchedule.Postpone(data, DateTime.UtcNow);
                    if (_isProviderMissing)
                    {
                        TellStaffProviderIsMissing(persisted, data);
                    }

                    return;
                }

                if (!persisted.IsDeleted && TaxProviderLedger.GetOpenRequest(data) != null)
                {
                    // Another server has just sent something. Its answer is still to come.
                    return;
                }

                TaxTransactionRetrySchedule.Clear(data);
                if (!_requiresManualReconciliation && data.Remove(TaxLifecycleExtendedDataKeys.ReconciliationRequired))
                {
                    AddStaffNote(persisted, "Nothing is left to send to the tax provider for this invoice.");
                }
            },
            CancellationToken.None,
            async db => await ReadOrderStateAsync(db, invoiceId, CancellationToken.None) == orderState);
    }

    /// <summary>
    /// Makes <see cref="TaxTransactionRetryJob"/> send a change that could not be sent because the provider was not there.
    /// </summary>
    private Task MarkProviderMissingAsync(Guid invoiceId) =>
        PersistInvoiceAsync(
            invoiceId,
            (persisted, data) =>
            {
                if (!TaxProviderLedger.TryLeaveToOpenRequest(data, DateTime.UtcNow) && !TaxTransactionRetrySchedule.IsPending(data))
                {
                    TaxTransactionRetrySchedule.Postpone(data, DateTime.UtcNow);
                }

                TellStaffProviderIsMissing(persisted, data);
            },
            CancellationToken.None);

    private static void TellStaffProviderIsMissing(Invoice persisted, Dictionary<string, object> data)
    {
        const string note = "The tax provider of this invoice could not be used: it could not be loaded, or its saved settings " +
                            "cannot be read. It records nothing until that is solved. Check it under Tax and enter its " +
                            "settings again if needed. Merchello looks every hour and then sends what is missing.";
        data[TaxLifecycleExtendedDataKeys.ReconciliationRequired] = true;
        if (persisted.Notes?.Any(n => n.Description == note) != true)
        {
            AddStaffNote(persisted, note);
        }
    }

    private async Task<string?> ReadOrderStateAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var state = await scope.ExecuteWithContextAsync(async db => await ReadOrderStateAsync(db, invoiceId, cancellationToken));
        scope.Complete();
        return state;
    }

    /// <summary>
    /// Everything about an order that decides what the tax provider has to know, as text to compare.
    /// </summary>
    private static async Task<string?> ReadOrderStateAsync(MerchelloDbContext db, Guid invoiceId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices
            .AsNoTracking()
            .Where(i => i.Id == invoiceId)
            .Select(i => new { i.IsCancelled, i.IsDeleted, i.Total, i.Tax, i.SubTotal, i.Discount, i.ExtendedData })
            .FirstOrDefaultAsync(cancellationToken);
        if (invoice == null)
        {
            return null;
        }

        var payments = await db.Payments
            .AsNoTracking()
            .Where(p => p.InvoiceId == invoiceId)
            .OrderBy(p => p.Id)
            .Select(p => new { p.Id, p.PaymentType, p.PaymentSuccess, p.CaptureStatus, p.Amount })
            .ToListAsync(cancellationToken);
        var storeCredits = await StoreCreditTaxReturn.LoadAsync(db, invoiceId, cancellationToken);
        var orders = await db.Orders
            .AsNoTracking()
            .Where(o => o.InvoiceId == invoiceId)
            .OrderBy(o => o.Id)
            .Select(o => new
            {
                o.Id,
                IsOnHold = o.Status == OrderStatus.OnHold,
                o.ShippingCost,
                Lines = o.LineItems!
                    .OrderBy(li => li.Id)
                    .Select(li => new { li.Id, li.Quantity, li.Amount, li.TaxRate, li.IsTaxable })
                    .ToList()
            })
            .AsSplitQuery()
            .ToListAsync(cancellationToken);

        invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.TaxProviderTransactionId, out var transactionId);
        return JsonSerializer.Serialize(new
        {
            invoice.IsCancelled,
            invoice.IsDeleted,
            invoice.Total,
            invoice.Tax,
            invoice.SubTotal,
            invoice.Discount,
            TransactionId = transactionId?.UnwrapJsonElement()?.ToString(),
            Payments = payments,
            StoreCredits = storeCredits,
            Orders = orders
        });
    }

    /// <summary>
    /// Records the refunds that were made while the sale itself was not recorded, or that failed.
    /// </summary>
    private async Task RecordMissingRefundsAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
        if (invoice == null ||
            GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc) == null ||
            GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc) != null)
        {
            return;
        }

        var recordedRefundIds = ParseRecordedRefundIds(invoice);
        var payments = invoice.Payments?.ToList()
            ?? (await paymentService.GetPaymentsForInvoiceAsync(invoiceId, cancellationToken))?.ToList()
            ?? [];
        var missingRefunds = (await GetRefundsAsync(invoiceId, payments, cancellationToken))
            .Where(r => r.IsMade && !recordedRefundIds.Contains(r.Key))
            .OrderBy(r => r.DateUtc)
            .ToList();

        foreach (var refund in missingRefunds)
        {
            await RecordRefundAsync(invoiceId, refund, cancellationToken);
            if (_hasFailed || _isOutdated)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Marks the invoice so that <see cref="TaxTransactionRetryJob"/> sends the change again. Never throws.
    /// </summary>
    /// <param name="canBeRecorded">
    /// False when the sale may never have been due to be recorded. Then only an invoice that the provider knows is marked.
    /// </param>
    /// <param name="request">The request that was sent.</param>
    /// <param name="isAnswer">True when the provider surely did not record it. Otherwise it stays open.</param>
    private async Task RecordFailureAsync(
        Guid invoiceId,
        string subject,
        bool canBeRecorded,
        CancellationToken cancellationToken,
        TaxProviderRequest? request = null,
        bool isAnswer = false)
    {
        _hasFailed = true;
        if (_isRetry && cancellationToken.IsCancellationRequested)
        {
            // The site is stopping: the provider did not refuse anything
            return;
        }

        try
        {
            await PersistInvoiceAsync(
                invoiceId,
                (persisted, data) =>
                {
                    if (request != null)
                    {
                        if (TaxProviderLedger.GetOpenRequest(data)?.Id != request.Id)
                        {
                            // Another server has had the answer
                            return;
                        }

                        if (isAnswer)
                        {
                            data.Remove(TaxLifecycleExtendedDataKeys.OpenRequest);
                        }
                    }

                    var isPending = TaxTransactionRetrySchedule.IsPending(data);
                    var providerAlias = GetExtendedDataString(persisted, Constants.ExtendedDataKeys.TaxProviderAlias);
                    if (providerAlias == null ||
                        string.Equals(providerAlias, "manual", StringComparison.OrdinalIgnoreCase) ||
                        (isPending && !_isRetry && request == null) ||
                        (!isPending && !canBeRecorded &&
                         GetExtendedDataString(persisted, Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc) == null))
                    {
                        return;
                    }

                    var attempts = TaxTransactionRetrySchedule.RecordFailure(data, DateTime.UtcNow);
                    if (attempts == 1)
                    {
                        AddStaffNote(persisted, $"The tax provider did not record {subject}. Merchello sends it again automatically.");
                    }
                    else if (attempts >= TaxTransactionRetrySchedule.MaxAttempts)
                    {
                        AddStaffNote(
                            persisted,
                            TaxProviderLedger.GetOpenRequest(data) is { } open
                                ? $"The tax provider did not confirm {subject} after {attempts} attempts, and Merchello has stopped trying. " +
                                  $"It may have recorded {Describe(persisted, open)}. Look for that at the tax provider. Merchello has not sent " +
                                  "any later change of this invoice. Find the reason in the log and correct the records at the tax provider."
                                : $"The tax provider did not record {subject} after {attempts} attempts, and Merchello has stopped trying. " +
                                  "Find the reason in the log and correct the records at the tax provider.");
                    }
                },
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not mark invoice {InvoiceId} for another tax provider attempt.", invoiceId);
        }
    }

    /// <summary>
    /// What staff have to look for at the provider.
    /// </summary>
    private string Describe(Invoice invoice, TaxProviderRequest request)
    {
        return request.Kind switch
        {
            TaxProviderRequestKind.Sale =>
                $"a sale of {Format(request.Sale!.Covered)} with {Format(request.Sale.Tax)} tax, reference " +
                (request.Revision > 0 ? $"{invoice.InvoiceNumber}-rev-{request.Revision}" : invoice.InvoiceNumber) +
                (string.IsNullOrWhiteSpace(request.TransactionId) ? "" : $" or {request.TransactionId}"),
            TaxProviderRequestKind.Return =>
                $"a refund of {Format(request.Amount)} with {Format(request.Tax)} tax, reference {request.Reference}, on sale {request.TransactionId}",
            _ => $"that sale {request.TransactionId} is void"
        };

        string Format(decimal amount) =>
            $"{amount.ToString("F" + currencyService.GetDecimalPlaces(invoice.CurrencyCode), CultureInfo.InvariantCulture)} {invoice.CurrencyCode}";
    }

    private static void AddStaffNote(Invoice invoice, string description) =>
        invoice.Notes =
        [
            .. invoice.Notes ?? [],
            new InvoiceNote
            {
                DateCreated = DateTime.UtcNow,
                Author = "System",
                Description = description,
                VisibleToCustomer = false
            }
        ];

    private async Task RecordCancellationAsync(Invoice cancelledInvoice, string? reason, CancellationToken cancellationToken)
    {
        try
        {
            using var invoiceLock = await AcquireInvoiceLockAsync(cancelledInvoice.Id, cancellationToken);

            var invoice = await invoiceService.GetInvoiceAsync(cancelledInvoice.Id, cancellationToken) ?? cancelledInvoice;

            var providerAlias = GetProviderAlias(invoice);
            if (string.IsNullOrWhiteSpace(providerAlias) ||
                string.Equals(providerAlias, "manual", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc)))
            {
                return;
            }

            if (await TryLeaveToRetryAsync(invoice))
            {
                return;
            }

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, cancellationToken);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
            var lifecycleProvider = await ResolveLifecycleProviderAsync(providerAlias, cancellationToken);
            if (lifecycleProvider == null)
            {
                _isPostponed = true;
                return;
            }

            var transactionId = GetEffectiveTransactionId(invoice);
            if (string.IsNullOrWhiteSpace(transactionId))
            {
                return;
            }

            var payments = invoice.Payments?.ToList()
                ?? (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken))?.ToList()
                ?? [];

            // With returns on it, a sale cannot be voided any more: what is left of it is returned. A sale that is not recorded
            // is voided too, because an Avalara calculation is a document of its own. Avalara and TaxJar accept a void of a
            // sale that they do not have.
            if (IsRecorded(invoice))
            {
                var shippingPricesIncludeTax = await ResolveShippingPricesIncludeTaxAsync(invoice, cancellationToken);
                var sale = RecordedTaxSale.Read(invoice.ExtendedData) ??
                           CreateSale(invoice, await BuildInvoiceTaxSummaryAsync(invoice, shippingPricesIncludeTax, cancellationToken));
                var returned = GetReturnedTotal(invoice, await GetRefundsAsync(invoice.Id, payments, cancellationToken), sale);
                if (returned > 0m)
                {
                    await HandleCancelledRefundedInvoiceAsync(
                        invoice,
                        providerAlias,
                        lifecycleProvider,
                        transactionId,
                        sale,
                        returned,
                        reason,
                        cancellationToken);
                    return;
                }
            }

            // Voided for a change whose new amounts were not sent, or refused: nothing is left at the provider
            if (string.Equals(
                    GetExtendedDataString(invoice, TaxLifecycleExtendedDataKeys.AmendmentVoidedTransactionId),
                    transactionId,
                    StringComparison.Ordinal))
            {
                await RecordWithoutRequestAsync(
                    invoice,
                    data => data[Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                return;
            }

            var currentRevision = GetExtendedDataInt(invoice, TaxLifecycleExtendedDataKeys.AmendmentSequence);
            await SendAsync(
                invoice,
                lifecycleProvider,
                new TaxProviderRequest
                {
                    Kind = TaxProviderRequestKind.Void,
                    Subject = "the cancellation",
                    IsCancellation = true,
                    TransactionId = transactionId,
                    Reference = currentRevision > 0 ? $"rev-{currentRevision}-cancel" : null
                },
                TaxProviderLedger.GetAnswers(invoice.ExtendedData),
                reason,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error synchronizing tax transaction void for cancelled invoice {InvoiceId}.",
                cancelledInvoice.Id);
            await RecordFailureAsync(cancelledInvoice.Id, "the cancellation", canBeRecorded: false, cancellationToken);
        }
    }

    private async Task RecordRefundAsync(Guid invoiceId, TaxRefund refund, CancellationToken cancellationToken)
    {
        try
        {
            var refundAmount = refund.Amount;
            if (refundAmount <= 0m)
            {
                return;
            }

            using var invoiceLock = await AcquireInvoiceLockAsync(invoiceId, cancellationToken);

            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
            if (invoice == null)
            {
                return;
            }

            var providerAlias = GetProviderAlias(invoice);
            if (string.IsNullOrWhiteSpace(providerAlias) ||
                string.Equals(providerAlias, "manual", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var recordedRefunds = ParseRecordedRefundIds(invoice);
            if (recordedRefunds.Contains(refund.Key))
            {
                return;
            }

            // A cancellation has already taken the whole sale back
            if (GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc) != null)
            {
                return;
            }

            if (await TryLeaveToRetryAsync(invoice))
            {
                return;
            }

            // The sale has to be recorded before its refund. When it is due, this records both. When the order is on hold,
            // its release does.
            if (!IsRecorded(invoice))
            {
                invoiceLock.Dispose();
                await CommitWithRefundsAsync(invoiceId, cancellationToken);
                return;
            }

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, cancellationToken);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
            var lifecycleProvider = await ResolveLifecycleProviderAsync(providerAlias, cancellationToken);
            if (lifecycleProvider == null)
            {
                _isPostponed = true;
                return;
            }

            var originalTransactionId = GetEffectiveTransactionId(invoice);
            if (string.IsNullOrWhiteSpace(originalTransactionId))
            {
                if (_isRetry)
                {
                    await RecordFailureAsync(invoice.Id, "a refund", canBeRecorded: true, cancellationToken);
                }

                return;
            }

            var shippingPricesIncludeTax = await ResolveShippingPricesIncludeTaxAsync(invoice, cancellationToken);
            var summary = await BuildInvoiceTaxSummaryAsync(invoice, shippingPricesIncludeTax, cancellationToken);

            var payments = invoice.Payments?.ToList()
                ?? (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken))?.ToList()
                ?? [];

            // It can have failed, in whole or in part, since the notification was made
            var refunds = await GetRefundsAsync(invoiceId, payments, cancellationToken);
            if (refunds.FirstOrDefault(r => r.Id == refund.Id) is { } current)
            {
                if (!current.IsMade)
                {
                    return;
                }

                refundAmount = current.Amount;
            }

            // What has to be returned after this refund, less what was returned before. Refunds that fail later stay in the
            // second part, so the next refund uses their return.
            var sale = RecordedTaxSale.Read(invoice.ExtendedData) ?? CreateSale(invoice, summary);
            var returned = GetReturnedTotal(invoice, refunds, sale);
            var refundedTotal = refundAmount + refunds
                .Where(r => r.Id != refund.Id &&
                            r.IsMade &&
                            // A later refund is not a prior one when this one is recorded late
                            (refund.DateUtc == default ||
                             r.DateUtc <= refund.DateUtc ||
                             recordedRefunds.Contains(r.Key)))
                .Sum(r => r.Amount);
            refundAmount = currencyService.Round(
                sale.GetReturnDue(GetPaidTotal(payments), refundedTotal) - returned,
                invoice.CurrencyCode);

            if (refundAmount <= 0m)
            {
                logger.LogInformation(
                    "Skipping tax provider refund for invoice {InvoiceId} (refund or return {RefundId}): it returns money above the invoice total, or {ReturnedTotal} of {ProviderCoveredTotal} was returned there already.",
                    invoice.Id,
                    refund.Id,
                    returned,
                    sale.Covered);

                await RecordWithoutRequestAsync(invoice, data => AddRecordedReturn(data, [refund.Key], returned));
                return;
            }

            var isFullRefund = returned == 0m && refundAmount >= sale.Covered;
            var ratio = Math.Clamp(refundAmount / sale.Covered, 0m, 1m);
            var refundTaxAmount = isFullRefund
                ? sale.Tax
                : currencyService.Round(sale.Tax * ratio, invoice.CurrencyCode);
            var refundShippingAmount = isFullRefund
                ? sale.Shipping
                : currencyService.Round(sale.Shipping * ratio, invoice.CurrencyCode);

            // Only a refund of money can still fail. Store credit is given at once and stays.
            var refundPayment = payments.FirstOrDefault(p => p.Id == refund.Id);
            await SendAsync(
                invoice,
                lifecycleProvider,
                new TaxProviderRequest
                {
                    Kind = TaxProviderRequestKind.Return,
                    Subject = "a refund",
                    TransactionId = originalTransactionId,
                    Reference = FailedRefundTaxReturn.GetReference(invoice.ExtendedData, invoice.InvoiceNumber, refund.Id, returned),
                    ReturnKey = refund.Key,
                    DateUtc = refund.DateUtc == default ? DateTime.UtcNow : refund.DateUtc,
                    Sale = sale,
                    Amount = refundAmount,
                    Tax = refundTaxAmount,
                    Shipping = refundShippingAmount,
                    IsFullReturn = isFullRefund,
                    ReturnedBefore = returned
                },
                TaxProviderLedger.GetAnswers(invoice.ExtendedData),
                refund.Reason,
                cancellationToken,
                refundPayment == null ? null : IsUnchangedAsync);

            async Task<bool> IsUnchangedAsync(MerchelloDbContext db)
            {
                var stored = await db.Payments
                    .AsNoTracking()
                    .Where(p => p.Id == refundPayment.Id)
                    .Select(p => new { p.PaymentSuccess, p.Amount })
                    .FirstOrDefaultAsync(cancellationToken);
                return stored is { PaymentSuccess: true } && stored.Amount == refundPayment.Amount;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error synchronizing tax transaction refund for invoice {InvoiceId} (refund or return {RefundId}).",
                invoiceId,
                refund.Id);
            await RecordFailureAsync(invoiceId, "a refund", canBeRecorded: false, cancellationToken);
        }
    }

    private async Task HandleCancelledRefundedInvoiceAsync(
        Invoice invoice,
        string providerAlias,
        ITaxTransactionLifecycleProvider lifecycleProvider,
        string transactionId,
        RecordedTaxSale sale,
        decimal returned,
        string? reason,
        CancellationToken cancellationToken)
    {
        var cancelRemainderKey = invoice.Id.ToString("N");
        var cancelRefundAmount = currencyService.Round(sale.Covered - returned, invoice.CurrencyCode);
        if (cancelRefundAmount <= 0m || ParseRecordedRefundIds(invoice).Contains(cancelRemainderKey))
        {
            logger.LogInformation(
                "Skipping tax provider void for cancelled invoice {InvoiceId} on '{ProviderAlias}': the whole sale of {ProviderCoveredTotal} was returned there already.",
                invoice.Id,
                providerAlias,
                sale.Covered);

            await RecordWithoutRequestAsync(
                invoice,
                data => data[Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            return;
        }

        var ratio = Math.Clamp(cancelRefundAmount / sale.Covered, 0m, 1m);
        await SendAsync(
            invoice,
            lifecycleProvider,
            new TaxProviderRequest
            {
                Kind = TaxProviderRequestKind.Return,
                Subject = "the cancellation",
                IsCancellation = true,
                TransactionId = transactionId,
                Reference = $"{invoice.InvoiceNumber}-cancel-rem",
                ReturnKey = cancelRemainderKey,
                DateUtc = DateTime.UtcNow,
                Sale = sale,
                Amount = cancelRefundAmount,
                Tax = currencyService.Round(sale.Tax * ratio, invoice.CurrencyCode),
                Shipping = currencyService.Round(sale.Shipping * ratio, invoice.CurrencyCode),
                ReturnedBefore = returned
            },
            TaxProviderLedger.GetAnswers(invoice.ExtendedData),
            reason,
            cancellationToken);
    }

    /// <summary>The provider that has to know this invoice. Null when the payment gateway reports its tax.</summary>
    private static string? GetProviderAlias(Invoice invoice) =>
        GetExtendedDataBool(invoice, TaxLifecycleExtendedDataKeys.FiledByGateway)
            ? null
            : GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderAlias);

    /// <summary>Whether the provider has the sale, as far as we know.</summary>
    private static bool IsRecorded(Invoice invoice) =>
        GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc) != null ||
        GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId) != null ||
        ParseRecordedRefundIds(invoice).Count > 0;

    private static RecordedTaxSale CreateSale(Invoice invoice, InvoiceTaxSummary summary) =>
        new(
            invoice.Total,
            summary.ProviderCoveredTotal > 0m ? summary.ProviderCoveredTotal : invoice.Total,
            summary.ProviderTotalTax,
            summary.NetShipping);

    /// <summary>Everything that gave back a part of the sale, also refunds that failed later.</summary>
    private async Task<List<TaxRefund>> GetRefundsAsync(Guid invoiceId, IEnumerable<Payment> payments, CancellationToken cancellationToken) =>
        [.. payments.Select(TaxRefund.FromPayment).OfType<TaxRefund>(), .. await LoadStoreCreditsAsync(invoiceId, cancellationToken)];

    private async Task<List<TaxRefund>> LoadStoreCreditsAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var storeCredits = await scope.ExecuteWithContextAsync(async db => await StoreCreditTaxReturn.LoadAsync(db, invoiceId, cancellationToken));
        scope.Complete();
        return storeCredits;
    }

    /// <summary>A lost chargeback takes money back without a refund, so it is not there to be refunded.</summary>
    private static decimal GetPaidTotal(IReadOnlyCollection<Payment> payments) =>
        payments
            .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Captured)
            .Sum(p => p.Amount) -
        payments
            .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Chargeback)
            .Sum(p => Math.Abs(p.Amount));

    /// <summary>
    /// How much of the sale was returned at the provider. A provider cannot take a return back, so this also has the refunds
    /// that failed later.
    /// </summary>
    private static decimal GetReturnedTotal(Invoice invoice, IReadOnlyCollection<TaxRefund> refunds, RecordedTaxSale sale)
    {
        if (TryGetExtendedDataDecimal(invoice, TaxLifecycleExtendedDataKeys.ReturnedTotal, out var returned))
        {
            return returned;
        }

        // Recorded before the total was kept: every refund was sent then, up to the covered part of the sale
        var recordedRefundIds = ParseRecordedRefundIds(invoice);
        return Math.Min(
            sale.Covered,
            refunds.Where(r => recordedRefundIds.Contains(r.Key)).Sum(r => r.Amount));
    }

    private static void AddRecordedReturn(Dictionary<string, object> data, IEnumerable<string> keys, decimal returnedTotal)
    {
        var ids = ParseRecordedRefundIds(data);
        ids.UnionWith(keys);
        data[Constants.ExtendedDataKeys.TaxProviderRefundedPaymentIds] = JsonSerializer.Serialize(ids);
        data[TaxLifecycleExtendedDataKeys.ReturnedTotal] = returnedTotal;
    }

    /// <summary>
    /// Whether the provider ends at what the shop keeps without a new version of the sale, although returns were made on it.
    /// It may have more for now: the customer is then still owed money, and that refund is sent when it is made.
    /// </summary>
    private bool IsRightAfterReturns(
        Invoice invoice,
        IReadOnlyCollection<Payment> payments,
        IReadOnlyCollection<TaxRefund> refunds,
        RecordedTaxSale recorded,
        decimal returned,
        RecordedTaxSale current)
    {
        // A refund that failed after its return was made counts: the next refund uses that return
        var recordedRefundIds = ParseRecordedRefundIds(invoice);
        var refunded = refunds
            .Where(r => r.IsMade || recordedRefundIds.Contains(r.Key))
            .Sum(r => r.Amount);
        var due = current.Covered - current.GetReturnDue(GetPaidTotal(payments), refunded);
        var left = recorded.Covered - returned;
        if (due > left)
        {
            return false;
        }

        // The same share of tax, give or take the rounding of both amounts
        var minorUnit = GetSmallestUnit(invoice.CurrencyCode);
        return left <= 0m ||
               current.Covered <= 0m ||
               Math.Abs((recorded.Tax / recorded.Covered) - (current.Tax / current.Covered)) * left <= 2m * minorUnit;
    }

    private async Task HandlePaymentSettledAsync(Payment payment, CancellationToken cancellationToken)
    {
        if (!payment.PaymentSuccess || payment.PaymentType != PaymentType.Payment)
        {
            return;
        }

        try
        {
            switch (await CommitWithRefundsAsync(payment.InvoiceId, cancellationToken, payment.Id))
            {
                case CommitOutcome.AlreadyRecorded:
                    // The amounts of an invoice that was raised are recorded when the rest is paid
                    await AmendCommittedInvoiceIfNeededAsync(payment.InvoiceId, cancellationToken);
                    break;
                case CommitOutcome.NotPaidInFull:
                    await RememberPartPaymentAsync(payment.InvoiceId, cancellationToken);
                    break;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error recording payment {PaymentId} of invoice {InvoiceId} with the tax provider.", payment.Id, payment.InvoiceId);
        }
    }

    /// <summary>
    /// Marks an invoice that is paid in part. When staff lower it to what was paid, there is no other payment to record the
    /// sale on, so the change does it.
    /// </summary>
    private async Task RememberPartPaymentAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        using var invoiceLock = await AcquireInvoiceLockAsync(invoiceId, cancellationToken);
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
        var providerAlias = invoice == null ? null : GetProviderAlias(invoice);
        if (string.IsNullOrWhiteSpace(providerAlias) ||
            string.Equals(providerAlias, "manual", StringComparison.OrdinalIgnoreCase) ||
            IsRecorded(invoice!) ||
            GetExtendedDataBool(invoice!, TaxLifecycleExtendedDataKeys.PaidInPart))
        {
            return;
        }

        await PersistInvoiceExtendedDataAsync(
            invoiceId,
            data => data[TaxLifecycleExtendedDataKeys.PaidInPart] = true,
            CancellationToken.None);
    }

    private async Task<CommitOutcome> CommitWithRefundsAsync(
        Guid invoiceId,
        CancellationToken cancellationToken,
        Guid? triggerPaymentId = null)
    {
        try
        {
            var outcome = await CommitInvoiceIfEligibleAsync(invoiceId, cancellationToken, triggerPaymentId);
            if (outcome == CommitOutcome.Recorded)
            {
                await RecordMissingRefundsAsync(invoiceId, cancellationToken);
            }

            return outcome;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error recording the refunds of invoice {InvoiceId} with the tax provider.", invoiceId);
            await RecordFailureAsync(invoiceId, "a refund", canBeRecorded: false, cancellationToken);
            return CommitOutcome.NotRecorded;
        }
    }

    private async Task<CommitOutcome> CommitInvoiceIfEligibleAsync(
        Guid invoiceId,
        CancellationToken cancellationToken,
        Guid? triggerPaymentId = null)
    {
        try
        {
            using var invoiceLock = await AcquireInvoiceLockAsync(invoiceId, cancellationToken);

            var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(invoiceId, cancellationToken);
            var isRefunded = paymentStatus == InvoicePaymentStatus.PartiallyRefunded ||
                             (_isRetry && paymentStatus == InvoicePaymentStatus.Refunded);
            if (paymentStatus != InvoicePaymentStatus.Paid && !isRefunded)
            {
                return CommitOutcome.NotPaidInFull;
            }

            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
            if (invoice == null || invoice.IsDeleted || invoice.IsCancelled)
            {
                return CommitOutcome.NotRecorded;
            }

            // Defer external tax commit while any order is OnHold (e.g. active post-purchase upsell window
            // or manual review hold) so the final post-upsell invoice is committed once when released.
            if (invoice.Orders?.Any(o => o.Status == OrderStatus.OnHold) == true)
            {
                logger.LogDebug(
                    "Deferring external tax commit for invoice {InvoiceId} while one or more orders remain OnHold.",
                    invoice.Id);
                _isPostponed = true;
                return CommitOutcome.NotRecorded;
            }

            var providerAlias = GetProviderAlias(invoice);
            if (string.IsNullOrWhiteSpace(providerAlias) ||
                string.Equals(providerAlias, "manual", StringComparison.OrdinalIgnoreCase))
            {
                return CommitOutcome.NotRecorded;
            }

            if (!string.IsNullOrWhiteSpace(GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc)))
            {
                return CommitOutcome.AlreadyRecorded;
            }

            // This sale has been sent and not answered
            if (TaxProviderLedger.GetOpenRequest(invoice.ExtendedData) != null && await TryLeaveToRetryAsync(invoice))
            {
                return CommitOutcome.NotRecorded;
            }

            // Refunded after it was paid, for example while the order was on hold
            if (isRefunded)
            {
                var payments = invoice.Payments?.ToList()
                    ?? (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken))?.ToList()
                    ?? [];
                if (HasBalanceDue(invoice, payments))
                {
                    return CommitOutcome.NotPaidInFull;
                }
            }

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, cancellationToken);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
            var lifecycleProvider = await ResolveLifecycleProviderAsync(providerAlias, cancellationToken);
            if (lifecycleProvider == null)
            {
                _isPostponed = true;
                return CommitOutcome.NotRecorded;
            }

            var destinationAddress = ResolveEffectiveDestinationAddress(invoice);
            if (destinationAddress == null)
            {
                if (_isRetry)
                {
                    await RecordFailureAsync(invoice.Id, "this sale", canBeRecorded: true, cancellationToken);
                }

                return CommitOutcome.NotRecorded;
            }

            var shippingPricesIncludeTax = await ResolveShippingPricesIncludeTaxAsync(invoice, cancellationToken);
            var summary = await BuildInvoiceTaxSummaryAsync(invoice, shippingPricesIncludeTax, cancellationToken);
            var initialTransactionId = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderTransactionId);
            var (outcome, _) = await SendAsync(
                invoice,
                lifecycleProvider,
                CreateSaleRequest(invoice, summary, "this sale", initialTransactionId, BuildCommittedFingerprint(providerAlias, initialTransactionId, summary)),
                TaxProviderLedger.GetAnswers(invoice.ExtendedData),
                reason: null,
                cancellationToken);
            return outcome == RequestOutcome.Recorded ? CommitOutcome.Recorded : CommitOutcome.NotRecorded;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error synchronizing tax transaction commit for paid invoice {InvoiceId} (trigger payment {PaymentId}).",
                invoiceId,
                triggerPaymentId);
            await RecordFailureAsync(invoiceId, "this sale", canBeRecorded: true, cancellationToken);
            return CommitOutcome.NotRecorded;
        }
    }

    private static TaxProviderRequest CreateSaleRequest(
        Invoice invoice,
        InvoiceTaxSummary summary,
        string subject,
        string? transactionId,
        string fingerprint,
        int revision = 0) =>
        new()
        {
            Kind = TaxProviderRequestKind.Sale,
            Subject = subject,
            TransactionId = transactionId,
            DateUtc = invoice.DateCreated == default ? DateTime.UtcNow : invoice.DateCreated,
            Sale = CreateSale(invoice, summary),
            NetSubTotal = summary.NetSubTotal,
            LineItems = summary.LineItems,
            Fingerprint = fingerprint,
            IsTaxCollectedWithoutProvider = GetExtendedDataBool(invoice, TaxLifecycleExtendedDataKeys.CollectedWithoutProvider),
            Revision = revision
        };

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

            var providerAlias = GetProviderAlias(invoice);
            if (string.IsNullOrWhiteSpace(providerAlias) ||
                string.Equals(providerAlias, "manual", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc)) ||
                await TryLeaveToRetryAsync(invoice))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc)))
            {
                // Lowered to what was paid already
                if (!_isRetry && GetExtendedDataBool(invoice, TaxLifecycleExtendedDataKeys.PaidInPart))
                {
                    invoiceLock.Dispose();
                    await CommitWithRefundsAsync(invoiceId, cancellationToken);
                }

                return;
            }

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, cancellationToken);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
            var lifecycleProvider = await ResolveLifecycleProviderAsync(providerAlias, cancellationToken);
            if (lifecycleProvider == null)
            {
                _isPostponed = true;
                return;
            }

            var destinationAddress = ResolveEffectiveDestinationAddress(invoice);
            if (destinationAddress == null)
            {
                if (_isRetry)
                {
                    await RecordFailureAsync(invoice.Id, "the changed amounts", canBeRecorded: true, cancellationToken);
                }

                return;
            }

            var shippingPricesIncludeTax = await ResolveShippingPricesIncludeTaxAsync(invoice, cancellationToken);
            var summary = await BuildInvoiceTaxSummaryAsync(invoice, shippingPricesIncludeTax, cancellationToken);
            var newTransactionId = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderTransactionId);
            var recordedTransactionId = GetExtendedDataString(invoice, Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId);
            var currentFingerprint = BuildCommittedFingerprint(providerAlias, newTransactionId, summary);
            var previousFingerprint = GetExtendedDataString(invoice, TaxLifecycleExtendedDataKeys.CommittedFingerprint);

            // The sale was voided for a change whose new amounts were not sent, or refused, so the provider has nothing now
            var isAlreadyVoided = recordedTransactionId != null && string.Equals(
                GetExtendedDataString(invoice, TaxLifecycleExtendedDataKeys.AmendmentVoidedTransactionId),
                recordedTransactionId,
                StringComparison.Ordinal);
            var isUnchanged = !isAlreadyVoided &&
                              !string.IsNullOrWhiteSpace(previousFingerprint) &&
                              string.Equals(previousFingerprint, currentFingerprint, StringComparison.Ordinal);
            if (isUnchanged && ParseRecordedRefundIds(invoice).Count == 0)
            {
                return;
            }

            var payments = invoice.Payments?.ToList()
                ?? (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken))?.ToList()
                ?? [];
            var currentSale = CreateSale(invoice, summary);
            var recordedSale = RecordedTaxSale.Read(invoice.ExtendedData) ?? (isUnchanged ? currentSale : null);

            // Like the sale itself, a higher amount is recorded when it is paid
            if (!isAlreadyVoided && recordedSale != null && invoice.Total > recordedSale.Total && HasBalanceDue(invoice, payments))
            {
                return;
            }

            // A sale from before its amounts were kept: any refund needs staff. A retry records the refunds itself, after this change.
            var refunds = await GetRefundsAsync(invoice.Id, payments, cancellationToken);
            var returned = GetReturnedTotal(invoice, refunds, recordedSale ?? currentSale);
            var needsStaff = recordedSale == null
                ? returned > 0m || (!_isRetry && refunds.Any(r => r.IsMade))
                : returned > 0m && !IsRightAfterReturns(invoice, payments, refunds, recordedSale, returned, currentSale);
            if (!needsStaff && (isUnchanged || returned > 0m))
            {
                return;
            }

            if (!needsStaff && invoice.Orders?.Any(o => o.Status == OrderStatus.OnHold) == true)
            {
                _isPostponed = true;
                return;
            }

            if (needsStaff)
            {
                _requiresManualReconciliation = true;
                logger.LogWarning(
                    "Committed invoice {InvoiceId} on tax provider '{ProviderAlias}' was edited after partial/full refund(s); manual tax reconciliation is required.",
                    invoice.Id,
                    providerAlias);
                await PersistInvoiceAsync(
                    invoice.Id,
                    (persisted, data) =>
                    {
                        data[TaxLifecycleExtendedDataKeys.ReconciliationRequired] = true;
                        const string note = "This invoice was changed or paid again after a refund. The tax provider still has the earlier amounts: correct them there.";
                        if (persisted.Notes?.Any(n => n.Description == note) != true)
                        {
                            AddStaffNote(persisted, note);
                        }
                    },
                    CancellationToken.None);
                return;
            }

            const string subject = "the changed amounts";
            var nextRevision = GetExtendedDataInt(invoice, TaxLifecycleExtendedDataKeys.AmendmentSequence) + 1;
            var requiresReplaceViaVoidAndRecommit =
                !string.IsNullOrWhiteSpace(recordedTransactionId) &&
                !string.IsNullOrWhiteSpace(newTransactionId) &&
                !string.Equals(recordedTransactionId, newTransactionId, StringComparison.Ordinal);

            var answers = TaxProviderLedger.GetAnswers(invoice.ExtendedData);
            if (requiresReplaceViaVoidAndRecommit && !isAlreadyVoided)
            {
                (var voidOutcome, answers) = await SendAsync(
                    invoice,
                    lifecycleProvider,
                    new TaxProviderRequest
                    {
                        Kind = TaxProviderRequestKind.Void,
                        Subject = subject,
                        TransactionId = recordedTransactionId,
                        Reference = $"rev-{nextRevision}"
                    },
                    answers,
                    reason: null,
                    cancellationToken);
                if (voidOutcome == RequestOutcome.NotRecorded)
                {
                    return;
                }
            }

            await SendAsync(
                invoice,
                lifecycleProvider,
                CreateSaleRequest(
                    invoice,
                    summary,
                    subject,
                    newTransactionId ?? recordedTransactionId,
                    currentFingerprint,
                    requiresReplaceViaVoidAndRecommit ? nextRevision : 0),
                answers,
                reason: null,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error synchronizing tax transaction amendment for edited invoice {InvoiceId}.",
                invoiceId);
            await RecordFailureAsync(invoiceId, "the changed amounts", canBeRecorded: false, cancellationToken);
        }
    }

    private async Task<ITaxTransactionLifecycleProvider?> ResolveLifecycleProviderAsync(
        string providerAlias,
        CancellationToken cancellationToken)
    {
        var providers = await taxProviderManager.GetProvidersAsync(cancellationToken);
        var match = providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Alias, providerAlias, StringComparison.OrdinalIgnoreCase));

        // Without its settings a provider answers that it does not record sales. That says nothing about what the shop chose.
        if (match == null || match.Setting?.HasUnreadableConfiguration == true)
        {
            _isProviderMissing = true;
            return null;
        }

        return match.Provider as ITaxTransactionLifecycleProvider;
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

    private async Task<bool> IsTaxedByOriginAsync(CancellationToken cancellationToken) =>
        storeSettingsService != null &&
        await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken) is { Merchello.TaxCalculationSource: TaxCalculationSource.Origin };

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

    private bool HasBalanceDue(Invoice invoice, IReadOnlyCollection<Payment> payments) =>
        payments.Count > 0 &&
        paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        })?.BalanceDue > 0m;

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
                var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
                enableCrossBorderDynamicVat = runtime.Merchello.ReplacesHomeTax(invoice.ShippingAddress?.CountryCode);
                homeCountry = !string.IsNullOrWhiteSpace(runtime.Merchello.HomeTaxCountryCode)
                    ? runtime.Merchello.HomeTaxCountryCode
                    : (runtime.Merchello.DefaultShippingCountry ?? Constants.FallbackCountryCode);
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
                    homeTaxRatesByGroup.TryGetValue(line.TaxGroupId.Value, out var resolvedHomeRate))
                {
                    // Also when it is 0: the price then holds no tax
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

    private Task PersistInvoiceExtendedDataAsync(
        Guid invoiceId,
        Action<Dictionary<string, object>> mutate,
        CancellationToken cancellationToken)
        => PersistInvoiceAsync(invoiceId, (_, data) => mutate(data), cancellationToken);

    /// <summary>
    /// Changes the extended data of an invoice with its row locked, so that two servers see each other's requests.
    /// </summary>
    /// <param name="mutate">Gets the invoice, with its extended data as it was read, and the extended data to change.</param>
    /// <param name="canWrite">Asked in the same transaction. Nothing is written when it returns false.</param>
    /// <returns>False when <paramref name="canWrite"/> did.</returns>
    private async Task<bool> PersistInvoiceAsync(
        Guid invoiceId,
        Action<Invoice, Dictionary<string, object>> mutate,
        CancellationToken cancellationToken,
        Func<MerchelloDbContext, Task<bool>>? canWrite = null)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var isAllowed = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, cancellationToken);
            if (canWrite != null && !await canWrite(db))
            {
                return false;
            }

            var persisted = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);
            if (persisted == null)
            {
                return true;
            }

            var updated = persisted.ExtendedData != null
                ? new Dictionary<string, object>(persisted.ExtendedData)
                : new Dictionary<string, object>();

            mutate(persisted, updated);
            persisted.ExtendedData = updated;
            persisted.DateUpdated = DateTime.UtcNow;

            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();
        return isAllowed;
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
