using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// Coordinates trigger-aware order submission to fulfilment providers.
/// </summary>
public class FulfilmentSubmissionService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IFulfilmentService fulfilmentService,
    IPaymentService paymentService,
    IWarehouseService warehouseService,
    IMerchelloNotificationPublisher notificationPublisher,
    IOptions<FulfilmentSettings> settings,
    ILogger<FulfilmentSubmissionService> logger) : IFulfilmentSubmissionService
{
    private const int MaxRecordAttempts = 3;

    private readonly FulfilmentSettings _settings = settings.Value;

    public async Task<CrudResult<Order>> SubmitOrderAsync(
        SubmitFulfilmentOrderParameters parameters,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await SubmitWhenAllowedAsync(parameters, cancellationToken);
        }
        catch (Exception ex) when (parameters.Source == FulfilmentSubmissionSource.PaymentCreated)
        {
            // Nobody waits for the answer of an automatic submission, so without a record the order would be forgotten.
            var unsent = await RecordUnsentAsync(parameters.OrderId, ex);
            if (unsent == null || ex is OperationCanceledException)
            {
                throw;
            }

            var result = new CrudResult<Order> { ResultObject = unsent };
            result.AddErrorMessage(unsent.FulfilmentErrorMessage!);
            return result;
        }
    }

    private async Task<CrudResult<Order>> SubmitWhenAllowedAsync(
        SubmitFulfilmentOrderParameters parameters,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<Order>();
        var order = await GetOrderAsync(parameters.OrderId, cancellationToken);

        if (order == null)
        {
            result.AddErrorMessage($"Order {parameters.OrderId} not found.");
            return result;
        }

        result.ResultObject = order;

        // Click & Collect local pickup orders are fulfilled in-store and must never be submitted to a 3PL.
        if (order.FulfillmentType == ShipmentType.LocalPickup)
        {
            result.AddWarningMessage("Local pickup orders are fulfilled in-store and are not submitted to external fulfilment providers.");
            return result;
        }

        // Idempotency: return success with warning so callers can treat it as a no-op.
        if (!string.IsNullOrWhiteSpace(order.FulfilmentProviderReference))
        {
            result.AddWarningMessage("Order has already been submitted to fulfilment provider.");
            return result;
        }

        if (order.Invoice?.IsCancelled == true ||
            order.Status is OrderStatus.Cancelled or OrderStatus.OnHold or OrderStatus.AwaitingStock or OrderStatus.Shipped or OrderStatus.Completed)
        {
            var reason = order.Invoice?.IsCancelled == true
                ? "Invoice is cancelled and cannot be submitted to fulfilment."
                : $"Order is {order.Status} and cannot be submitted to fulfilment.";
            AddPolicyMessage(result, parameters.Source, reason);
            return result;
        }

        var providerConfig = await fulfilmentService.ResolveProviderForWarehouseAsync(order.WarehouseId, cancellationToken);
        if (providerConfig == null)
        {
            AddPolicyMessage(result, parameters.Source, "No fulfilment provider configured for this order.");
            return result;
        }

        var isSupplierDirect = string.Equals(
            providerConfig.ProviderKey,
            SupplierDirectProviderDefaults.ProviderKey,
            StringComparison.OrdinalIgnoreCase);

        if (!isSupplierDirect && parameters.Source == FulfilmentSubmissionSource.ExplicitRelease)
        {
            result.AddErrorMessage("Explicit release is only supported for Supplier Direct fulfilment.");
            return result;
        }

        if (isSupplierDirect)
        {
            var trigger = await ResolveSupplierDirectSubmissionTriggerAsync(order.WarehouseId, cancellationToken);
            if (!IsSourceAllowedForTrigger(trigger, parameters.Source))
            {
                AddPolicyMessage(
                    result,
                    parameters.Source,
                    trigger == SupplierDirectSubmissionTrigger.OnPaid
                        ? "Supplier Direct is configured to submit on payment for this supplier."
                        : "Supplier Direct is configured for explicit release for this supplier.");
                return result;
            }
        }

        if (parameters.RequirePaidInvoice)
        {
            var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(order.InvoiceId, cancellationToken);
            if (paymentStatus == InvoicePaymentStatus.Refunded &&
                !order.FulfilmentProviderConfigurationId.HasValue &&
                parameters is { IsAutomatic: true, Source: FulfilmentSubmissionSource.PaymentCreated })
            {
                // When the refund failed at this moment, the order is due again. The caller of this throw records that.
                result.ResultObject = await TryStopAfterRefundAsync(order, cancellationToken)
                    ?? throw new InvalidOperationException($"Order {order.Id} or its payments were changed at the same moment.");
                AddPolicyMessage(result, parameters.Source, "The order was refunded in full.");
                return result;
            }

            if (paymentStatus != InvoicePaymentStatus.Paid &&
                !(parameters.Source == FulfilmentSubmissionSource.PaymentCreated &&
                  paymentStatus == InvoicePaymentStatus.PartiallyRefunded &&
                  (await ReadPaymentAsync(order, cancellationToken)).IsSettled))
            {
                AddPolicyMessage(
                    result,
                    parameters.Source,
                    $"Invoice is not fully paid. Current payment status is {paymentStatus}.");
                return result;
            }
        }

        var submittingNotification = new FulfilmentSubmittingNotification(order, providerConfig);
        var wasCancelled = await notificationPublisher.PublishCancelableAsync(submittingNotification, cancellationToken);

        if (wasCancelled || submittingNotification.Cancel)
        {
            AddPolicyMessage(
                result,
                parameters.Source,
                submittingNotification.CancelReason ?? "Fulfilment submission was cancelled.");
            return result;
        }

        var isReleasedByStaff = parameters is { Source: FulfilmentSubmissionSource.ExplicitRelease, IsAutomatic: false };
        var submitResult = parameters.IsConfirmedNotReceived || isReleasedByStaff
            ? await fulfilmentService.SubmitOrderAsync(
                new SendOrderToProviderParameters
                {
                    OrderId = order.Id,
                    IsConfirmedNotReceived = parameters.IsConfirmedNotReceived,
                    AllowsExistingShipment = isReleasedByStaff
                },
                cancellationToken)
            : await fulfilmentService.SubmitOrderAsync(order.Id, cancellationToken);
        result.ResultObject = submitResult.ResultObject ?? order;
        result.Messages.AddRange(submitResult.Messages);

        var effectiveConfig = await ResolveEffectiveProviderConfigAsync(
            submitResult.ResultObject?.FulfilmentProviderConfigurationId,
            providerConfig,
            cancellationToken);

        if (parameters.Source == FulfilmentSubmissionSource.PaymentCreated && !submitResult.Success)
        {
            var isDisabled = submitResult.Messages.Any(m => m.Message?.Contains("is disabled", StringComparison.OrdinalIgnoreCase) == true);
            if (!isDisabled &&
                submitResult.ResultObject == null &&
                await RecordUnsentAsync(order.Id, failure: null, submitResult.Messages.FirstOrDefault()?.Message) is { } unsent)
            {
                // Stopped before the provider was asked, for example because this store has not set it up.
                result.ResultObject = unsent;
                return result;
            }

            if (isDisabled || !effectiveConfig.IsEnabled)
            {
                await AddDisabledProviderStaffNoteAsync(order, effectiveConfig);
            }
        }

        await PublishSubmissionNotificationsAsync(submitResult, effectiveConfig, cancellationToken);
        return result;
    }

    internal const string WaitingForEnabledProviderKey = "Fulfilment:WaitingForEnabledProvider";

    private async Task AddDisabledProviderStaffNoteAsync(Order order, FulfilmentProviderConfiguration providerConfig)
    {
        var providerLabel = !string.IsNullOrWhiteSpace(providerConfig.DisplayName)
            ? providerConfig.DisplayName.Trim()
            : providerConfig.ProviderKey;
        var description =
            $"Order {order.Id} was paid while fulfilment provider '{providerLabel}' was disabled, so it was not submitted automatically. It will be submitted automatically once the provider is re-enabled, or you can fulfil it in-house.";

        try
        {
            await TransientDatabaseRetry.ExecuteAsync(async () =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    await DeadlockPriority.YieldToOthersAsync(db, CancellationToken.None);
                    await OrderRowLock.AcquireAsync(db, order.Id, CancellationToken.None);
                    var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == order.InvoiceId);
                    var trackedOrder = await db.Orders.FirstOrDefaultAsync(o => o.Id == order.Id);
                    var changed = false;
                    var nowUtc = DateTime.UtcNow;

                    if (trackedOrder != null &&
                        trackedOrder.Status is OrderStatus.Pending or OrderStatus.ReadyToFulfill &&
                        string.IsNullOrWhiteSpace(trackedOrder.FulfilmentProviderReference))
                    {
                        var orderData = new Dictionary<string, object>(trackedOrder.ExtendedData)
                        {
                            [WaitingForEnabledProviderKey] = providerConfig.ProviderKey
                        };
                        trackedOrder.ExtendedData = orderData;
                        trackedOrder.DateUpdated = nowUtc;
                        changed = true;
                    }

                    if (invoice != null && !invoice.Notes.Any(n => n.Description == description))
                    {
                        invoice.Notes.Add(new InvoiceNote
                        {
                            DateCreated = nowUtc,
                            Author = "System",
                            VisibleToCustomer = false,
                            Description = description
                        });
                        invoice.DateUpdated = nowUtc;
                        changed = true;
                    }

                    if (!changed)
                    {
                        return false;
                    }

                    await db.SaveChangesAsync();
                    return true;
                });
                scope.Complete();
            }, logger, "Recording disabled fulfilment provider note", CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not add staff note for order {OrderId} paid while fulfilment provider {ProviderKey} was disabled.", order.Id, providerConfig.ProviderKey);
        }
    }

    public Task<CrudResult<Order>> RetryOrderAsync(
        Guid orderId,
        CancellationToken cancellationToken = default) =>
        RetryOrderAsync(new RetryFulfilmentOrderParameters { OrderId = orderId }, cancellationToken);

    public async Task<CrudResult<Order>> RetryOrderAsync(
        RetryFulfilmentOrderParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var orderId = parameters.OrderId;
        var result = new CrudResult<Order>();
        var order = await GetOrderAsync(orderId, cancellationToken);

        if (order == null)
        {
            result.AddErrorMessage($"Order {orderId} not found.");
            return result;
        }

        result.ResultObject = order;

        if (order.FulfillmentType == ShipmentType.LocalPickup)
        {
            result.AddErrorMessage("Local pickup orders are fulfilled in-store and cannot be submitted to external fulfilment providers.");
            return result;
        }

        if (!string.IsNullOrWhiteSpace(order.FulfilmentProviderReference))
        {
            result.AddWarningMessage("Order has already been submitted successfully.");
            return result;
        }

        if (order.Invoice?.IsCancelled == true ||
            order.Status is OrderStatus.Cancelled or OrderStatus.OnHold or OrderStatus.AwaitingStock or OrderStatus.Shipped or OrderStatus.Completed)
        {
            result.AddErrorMessage(order.Invoice?.IsCancelled == true
                ? "Cannot retry fulfilment for a cancelled invoice."
                : $"Cannot retry fulfilment while order status is {order.Status}.");
            return result;
        }

        var staleCutoff = DateTime.UtcNow - TimeSpan.FromMinutes(15);
        var isStaleProcessingClaim = order.Status == OrderStatus.Processing &&
                                     order.FulfilmentProviderConfigurationId.HasValue &&
                                     string.IsNullOrWhiteSpace(order.FulfilmentErrorMessage) &&
                                     order.DateUpdated <= staleCutoff;

        if (order.Status != OrderStatus.FulfilmentFailed &&
            string.IsNullOrWhiteSpace(order.FulfilmentErrorMessage) &&
            !isStaleProcessingClaim)
        {
            result.AddErrorMessage("Order is not in a retryable state.");
            return result;
        }

        var payment = await ReadPaymentAsync(order, cancellationToken);
        if (payment.IsRefunded && parameters.IsAutomatic)
        {
            return await StopAfterRefundAsync(order, cancellationToken);
        }

        if (UnsentOrder.WasNeverStarted(order))
        {
            return await SendUnsentAsync(order, payment.IsRefunded, cancellationToken);
        }

        var providerConfig = await fulfilmentService.ResolveProviderForWarehouseAsync(order.WarehouseId, cancellationToken);
        if (providerConfig == null)
        {
            result.AddErrorMessage("No fulfilment provider configured for this order.");
            return result;
        }

        var retryResult = parameters.IsConfirmedNotReceived
            ? await fulfilmentService.SubmitOrderAsync(
                new SendOrderToProviderParameters { OrderId = orderId, IsConfirmedNotReceived = true }, cancellationToken)
            : await fulfilmentService.RetrySubmissionAsync(orderId, cancellationToken);
        result.ResultObject = retryResult.ResultObject ?? order;
        result.Messages.AddRange(retryResult.Messages);

        var effectiveConfig = await ResolveEffectiveProviderConfigAsync(
            retryResult.ResultObject?.FulfilmentProviderConfigurationId,
            providerConfig,
            cancellationToken);

        await PublishSubmissionNotificationsAsync(retryResult, effectiveConfig, cancellationToken);

        if (order.Invoice != null && result.ResultObject != null)
        {
            await notificationPublisher.PublishAsync(
                new InvoiceAggregateChangedNotification(
                    order.Invoice,
                    AggregateChangeType.Updated,
                    AggregateChangeSource.Order,
                    result.ResultObject),
                cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// Sends an order that was due after payment and was never sent. It is still the automatic submission, so every rule
    /// for that applies again.
    /// </summary>
    private async Task<CrudResult<Order>> SendUnsentAsync(Order order, bool isRefunded, CancellationToken cancellationToken)
    {
        var result = await SubmitOrderAsync(
            new SubmitFulfilmentOrderParameters
            {
                OrderId = order.Id,
                Source = FulfilmentSubmissionSource.PaymentCreated,
                RequirePaidInvoice = !isRefunded // Only staff still send a refunded order.
            },
            cancellationToken);

        if (result.ResultObject is { } after && string.IsNullOrWhiteSpace(after.FulfilmentProviderReference))
        {
            if (!result.Success)
            {
                // Stopped before the provider was asked, for example because the provider is switched off.
                if (after.FulfilmentRetryCount == order.FulfilmentRetryCount && !after.FulfilmentProviderConfigurationId.HasValue)
                {
                    result.ResultObject = await RecordUnsentAsync(order.Id, failure: null) ?? after;
                }
            }
            else if (await UnsentOrder.RemoveAsync(efCoreScopeProvider, order.Id))
            {
                var reason = result.Messages.FirstOrDefault()?.Message ?? "This order is not sent to a fulfilment provider.";
                result = new CrudResult<Order> { ResultObject = await GetOrderAsync(order.Id, cancellationToken) };
                result.AddErrorMessage(reason);
            }
        }

        if (order.Invoice != null && result.ResultObject != null)
        {
            await notificationPublisher.PublishAsync(
                new InvoiceAggregateChangedNotification(
                    order.Invoice, AggregateChangeType.Updated, AggregateChangeSource.Order, result.ResultObject),
                cancellationToken);
        }

        return result;
    }

    private async Task<CrudResult<Order>> StopAfterRefundAsync(Order order, CancellationToken cancellationToken)
    {
        var stopped = await TryStopAfterRefundAsync(order, cancellationToken);
        var result = new CrudResult<Order> { ResultObject = stopped ?? order };
        result.AddErrorMessage(stopped?.FulfilmentErrorMessage ?? "The order was changed at the same moment.");
        return result;
    }

    private async Task<Order?> TryStopAfterRefundAsync(Order order, CancellationToken cancellationToken)
    {
        var providerConfig = await fulfilmentService.ResolveProviderForWarehouseAsync(order.WarehouseId, cancellationToken);
        return await UnsentOrder.StopAfterRefundAsync(
            efCoreScopeProvider,
            paymentService,
            order,
            providerConfig?.DisplayName ?? providerConfig?.ProviderKey ?? "the fulfilment provider",
            cancellationToken);
    }

    private async Task<(bool IsSettled, bool IsRefunded)> ReadPaymentAsync(Order order, CancellationToken cancellationToken)
    {
        var details = await paymentService.GetInvoicePaymentStatusDetailsAsync(order.InvoiceId, cancellationToken);
        return (
            PaymentForDelivery.IsSettled(details, order, order.Invoice?.Total ?? 0m),
            details?.Status == InvoicePaymentStatus.Refunded);
    }

    /// <summary>
    /// Records that an order which is due was not sent. Returns null when it is not due, or may have been sent.
    /// </summary>
    /// <param name="reason">What staff can do about it. Null when something failed that they cannot change.</param>
    private async Task<Order?> RecordUnsentAsync(Guid orderId, Exception? failure, string? reason = null)
    {
        FulfilmentProviderConfiguration providerConfig;
        (Order Order, OrderStatus Before) unsent;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (await GetProviderWhenDueAsync(orderId) is not { } dueAt ||
                    await UnsentOrder.RecordAsync(
                        efCoreScopeProvider, orderId, dueAt.DisplayName ?? dueAt.ProviderKey, _settings.MaxRetryAttempts, reason) is not { } recorded)
                {
                    return null;
                }

                (providerConfig, unsent) = (dueAt, recorded);
                break;
            }
            catch (Exception) when (attempt < MaxRecordAttempts)
            {
                // The database that failed a moment ago may need a little longer.
                await Task.Delay(TimeSpan.FromSeconds(attempt), CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogCritical(
                    ex, "Order {OrderId} may not have been sent to its fulfilment provider, and this could not be recorded. Check the order by hand.", orderId);
                return null;
            }
        }

        logger.LogError(
            failure,
            "Order {OrderId} was not sent to {ProviderKey} (attempt {Attempt}/{MaxAttempts}).",
            orderId, providerConfig.ProviderKey, unsent.Order.FulfilmentRetryCount, _settings.MaxRetryAttempts);
        await OrderStatusChangePublisher.PublishAllAsync(
            notificationPublisher, [unsent], OrderStatusChangeSource.FulfilmentNotSent, logger);

        var outcome = new CrudResult<Order> { ResultObject = unsent.Order };
        outcome.AddErrorMessage(unsent.Order.FulfilmentErrorMessage!);
        try
        {
            await PublishSubmissionNotificationsAsync(outcome, providerConfig, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to announce that order {OrderId} was not sent.", orderId);
        }

        return unsent.Order;
    }

    // The same rules as for the submission itself. Those that depend on the order are checked when it is recorded.
    private async Task<FulfilmentProviderConfiguration?> GetProviderWhenDueAsync(Guid orderId)
    {
        var order = await GetOrderAsync(orderId, CancellationToken.None);
        if (order == null ||
            await fulfilmentService.ResolveProviderForWarehouseAsync(order.WarehouseId, CancellationToken.None) is not { } providerConfig)
        {
            return null;
        }

        var waitsForStaff =
            string.Equals(providerConfig.ProviderKey, SupplierDirectProviderDefaults.ProviderKey, StringComparison.OrdinalIgnoreCase) &&
            await ResolveSupplierDirectSubmissionTriggerAsync(order.WarehouseId, CancellationToken.None) != SupplierDirectSubmissionTrigger.OnPaid;
        return !waitsForStaff && (await ReadPaymentAsync(order, CancellationToken.None)).IsSettled ? providerConfig : null;
    }

    private async Task<Order?> GetOrderAsync(Guid orderId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var order = await scope.ExecuteWithContextAsync(async db =>
            await db.Orders
                .Include(o => o.Invoice)
                .Include(o => o.LineItems)
                .AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken));
        scope.Complete();
        return order;
    }

    private async Task PublishSubmissionNotificationsAsync(
        CrudResult<Order> submitResult,
        FulfilmentProviderConfiguration providerConfig,
        CancellationToken cancellationToken)
    {
        if (submitResult.Success &&
            !string.IsNullOrWhiteSpace(submitResult.ResultObject?.FulfilmentProviderReference))
        {
            await notificationPublisher.PublishAsync(
                new FulfilmentSubmittedNotification(submitResult.ResultObject, providerConfig),
                cancellationToken);
            return;
        }

        if (submitResult.ResultObject?.Status == OrderStatus.FulfilmentFailed)
        {
            await notificationPublisher.PublishAsync(
                new FulfilmentSubmissionFailedNotification(
                    submitResult.ResultObject,
                    providerConfig,
                    submitResult.Messages.FirstOrDefault()?.Message
                        ?? submitResult.ResultObject.FulfilmentErrorMessage
                        ?? "Unknown error"),
                cancellationToken);
            return;
        }

        // Do not publish failure notifications on benign warning-only idempotent skips
        // (e.g., "Order submission is already in progress" or "Order has already been submitted").
        if (submitResult.Success)
        {
            return;
        }

        // Preserve legacy handler behavior: any non-terminal failure outcome that did not return
        // a submitted reference should publish an attempt-failed notification for timeline visibility.
        if (submitResult.ResultObject != null)
        {
            await notificationPublisher.PublishAsync(
                new FulfilmentSubmissionAttemptFailedNotification(
                    submitResult.ResultObject,
                    providerConfig,
                    submitResult.Messages.FirstOrDefault()?.Message
                        ?? submitResult.ResultObject.FulfilmentErrorMessage
                        ?? "Unknown error",
                    submitResult.ResultObject.FulfilmentRetryCount,
                    _settings.MaxRetryAttempts),
                cancellationToken);
        }
    }

    private async Task<FulfilmentProviderConfiguration> ResolveEffectiveProviderConfigAsync(
        Guid? effectiveConfigurationId,
        FulfilmentProviderConfiguration fallbackConfig,
        CancellationToken cancellationToken)
    {
        if (!effectiveConfigurationId.HasValue || effectiveConfigurationId.Value == fallbackConfig.Id)
        {
            return fallbackConfig;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var effective = await scope.ExecuteWithContextAsync(async db =>
            await db.ProviderConfigurations
                .OfType<FulfilmentProviderConfiguration>()
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == effectiveConfigurationId.Value, cancellationToken));
        scope.Complete();

        return effective ?? fallbackConfig;
    }

    private static bool IsSourceAllowedForTrigger(
        SupplierDirectSubmissionTrigger trigger,
        FulfilmentSubmissionSource source) =>
        (trigger, source) switch
        {
            (SupplierDirectSubmissionTrigger.OnPaid, FulfilmentSubmissionSource.PaymentCreated) => true,
            (SupplierDirectSubmissionTrigger.ExplicitRelease, FulfilmentSubmissionSource.ExplicitRelease) => true,
            _ => false
        };

    private async Task<SupplierDirectSubmissionTrigger> ResolveSupplierDirectSubmissionTriggerAsync(
        Guid warehouseId,
        CancellationToken cancellationToken)
    {
        var warehouse = await warehouseService.GetWarehouseByIdAsync(warehouseId, cancellationToken);
        if (warehouse?.Supplier?.ExtendedData?.TryGetValue(SupplierDirectExtendedDataKeys.Profile, out var profileRaw) == true)
        {
            var profileJson = profileRaw.UnwrapJsonElement()?.ToString();
            var profile = SupplierDirectProfile.FromJson(profileJson);
            if (profile != null)
            {
                return profile.SubmissionTrigger;
            }
        }

        return SupplierDirectSubmissionTrigger.OnPaid;
    }

    private void AddPolicyMessage(
        CrudResult<Order> result,
        FulfilmentSubmissionSource source,
        string message)
    {
        if (source == FulfilmentSubmissionSource.ExplicitRelease)
        {
            result.AddErrorMessage(message);
            logger.LogInformation("Fulfilment explicit release blocked: {Message}", message);
            return;
        }

        result.AddWarningMessage(message);
        logger.LogDebug("Fulfilment auto-submission skipped: {Message}", message);
    }
}
