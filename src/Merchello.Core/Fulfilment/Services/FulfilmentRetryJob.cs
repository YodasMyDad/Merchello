using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// Background service that retries failed fulfilment submissions.
/// Runs periodically to check for orders that need retry and submits them to their configured 3PL.
/// </summary>
public class FulfilmentRetryJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IOptions<FulfilmentSettings> settings,
    IRuntimeState runtimeState,
    ILogger<FulfilmentRetryJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null,
    IFulfilmentRetryTrigger? retryTrigger = null) : BackgroundService
{
    private readonly FulfilmentSettings _settings = settings.Value;
    private readonly TimeSpan _checkInterval = TimeSpan.FromMinutes(1);
    private readonly TimeSpan _initialDelay = TimeSpan.FromMinutes(2);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(FulfilmentRetryJob),
                stoppingToken))
        {
            return;
        }

        logger.LogInformation("FulfilmentRetryJob started, waiting for database to be ready...");

        // Wait for migrations to complete before first check
        try
        {
            await Task.Delay(_initialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(_checkInterval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!seedDataInstallationState.IsInstalling &&
                    HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(FulfilmentRetryJob)))
                {
                    await ProcessRetryQueueAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                // Database not ready yet (migrations still running), silently skip this cycle
                logger.LogDebug("Database not ready yet, skipping fulfilment retry check");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error processing fulfilment retry queue");
            }

            try
            {
                if (retryTrigger != null)
                {
                    await retryTrigger.WaitForSignalAsync(_checkInterval, stoppingToken);
                }
                else
                {
                    await timer.WaitForNextTickAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when stoppingToken is cancelled
                break;
            }
        }

        logger.LogInformation("FulfilmentRetryJob stopped");
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        // Check if this is a "table doesn't exist" error (migrations not yet complete)
        return ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
               ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
               ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
    }

    private async Task ProcessRetryQueueAsync(CancellationToken stoppingToken)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var fulfilmentService = scope.ServiceProvider.GetRequiredService<IFulfilmentService>();
        var submissionService = scope.ServiceProvider.GetService<IFulfilmentSubmissionService>();
        var notificationPublisher = scope.ServiceProvider.GetRequiredService<IMerchelloNotificationPublisher>();
        var storeContext = scope.ServiceProvider.GetService<IStoreContext>();
        var multiStoreService = scope.ServiceProvider.GetService<IMerchelloMultiStoreService>();

        await ProcessWaitingForEnabledProviderOrdersAsync(stoppingToken);

        // Get orders ready for retry
        var ordersToRetry = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
            () => fulfilmentService.GetOrdersReadyForRetryAsync(stoppingToken),
            logger,
            "load fulfilment retry queue",
            stoppingToken);

        if (ordersToRetry.Count == 0)
        {
            return;
        }

        logger.LogInformation("Found {Count} orders ready for fulfilment retry", ordersToRetry.Count);

        foreach (var order in ordersToRetry)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                IDisposable? storeScope = null;
                if (storeContext != null && order.StoreId.HasValue)
                {
                    var orderStore = multiStoreService != null
                        ? await multiStoreService.GetStoreByIdAsync(order.StoreId.Value, stoppingToken)
                        : null;
                    if (orderStore != null)
                    {
                        storeScope = storeContext.BeginScope(orderStore.Id, orderStore.StoreKey, orderStore.IsDefault);
                    }
                }

                using (storeScope)
                {
                    logger.LogInformation("Retrying fulfilment submission for order {OrderId} (attempt {Attempt}/{MaxAttempts})",
                        order.Id, order.FulfilmentRetryCount + 1, _settings.MaxRetryAttempts);

                    if (submissionService != null)
                    {
                        var retryResult = await submissionService.RetryOrderAsync(
                            new RetryFulfilmentOrderParameters { OrderId = order.Id, IsAutomatic = true }, stoppingToken);
                        if (retryResult.Success && !string.IsNullOrEmpty(retryResult.ResultObject?.FulfilmentProviderReference))
                        {
                            logger.LogInformation("Fulfilment retry successful for order {OrderId}. Reference: {Reference}",
                                order.Id, retryResult.ResultObject.FulfilmentProviderReference);
                        }
                        else if (retryResult.ResultObject?.Status == Accounting.Models.OrderStatus.FulfilmentFailed)
                        {
                            logger.LogError("Fulfilment retry failed for order {OrderId} after {RetryCount} attempts. Max retries exceeded.",
                                order.Id, retryResult.ResultObject.FulfilmentRetryCount);
                        }
                        else if (!retryResult.Success)
                        {
                            logger.LogWarning(
                                "Fulfilment retry attempt failed for order {OrderId} (attempt {Attempt}/{MaxAttempts}): {Error}",
                                order.Id,
                                retryResult.ResultObject?.FulfilmentRetryCount ?? order.FulfilmentRetryCount,
                                _settings.MaxRetryAttempts,
                                retryResult.Messages.FirstOrDefault()?.Message ?? retryResult.ResultObject?.FulfilmentErrorMessage ?? "Unknown error");
                        }

                        continue;
                    }

                    var result = await fulfilmentService.SubmitOrderAsync(order.Id, stoppingToken);

                    if (result.Success && !string.IsNullOrEmpty(result.ResultObject?.FulfilmentProviderReference))
                    {
                        logger.LogInformation("Fulfilment retry successful for order {OrderId}. Reference: {Reference}",
                            order.Id, result.ResultObject.FulfilmentProviderReference);

                        // Resolve provider config for notification
                        var providerConfig = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                            () => fulfilmentService.ResolveProviderForWarehouseAsync(order.WarehouseId, stoppingToken),
                            logger,
                            $"resolve fulfilment provider for order {order.Id}",
                            stoppingToken);

                        if (providerConfig != null)
                        {
                            await notificationPublisher.PublishAsync(
                                new FulfilmentSubmittedNotification(result.ResultObject, providerConfig),
                                stoppingToken);
                        }
                    }
                    else if (result.ResultObject?.Status == Accounting.Models.OrderStatus.FulfilmentFailed)
                    {
                        logger.LogError("Fulfilment retry failed for order {OrderId} after {RetryCount} attempts. Max retries exceeded.",
                            order.Id, result.ResultObject.FulfilmentRetryCount);

                        // Resolve provider config for notification
                        var providerConfig = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                            () => fulfilmentService.ResolveProviderForWarehouseAsync(order.WarehouseId, stoppingToken),
                            logger,
                            $"resolve fulfilment provider for order {order.Id}",
                            stoppingToken);

                        if (providerConfig != null)
                        {
                            await notificationPublisher.PublishAsync(
                                new FulfilmentSubmissionFailedNotification(
                                    result.ResultObject,
                                    providerConfig,
                                    result.ResultObject.FulfilmentErrorMessage ?? "Unknown error"),
                                stoppingToken);
                        }
                    }
                    else if (!result.Success && result.ResultObject != null)
                    {
                        logger.LogWarning(
                            "Fulfilment retry attempt failed for order {OrderId} (attempt {Attempt}/{MaxAttempts}).",
                            order.Id,
                            result.ResultObject.FulfilmentRetryCount,
                            _settings.MaxRetryAttempts);

                        var providerConfig = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                            () => fulfilmentService.ResolveProviderForWarehouseAsync(order.WarehouseId, stoppingToken),
                            logger,
                            $"resolve fulfilment provider for order {order.Id}",
                            stoppingToken);

                        if (providerConfig != null)
                        {
                            await notificationPublisher.PublishAsync(
                                new FulfilmentSubmissionAttemptFailedNotification(
                                    result.ResultObject,
                                    providerConfig,
                                    result.Messages.FirstOrDefault()?.Message
                                        ?? result.ResultObject.FulfilmentErrorMessage
                                        ?? "Unknown error",
                                    result.ResultObject.FulfilmentRetryCount,
                                    _settings.MaxRetryAttempts),
                                stoppingToken);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Exception during fulfilment retry for order {OrderId}", order.Id);
            }
        }
    }

    /// <summary>
    /// Submits paid orders that were held back while their warehouse's fulfilment provider was disabled,
    /// once that provider is enabled again (globally or via a store override).
    /// </summary>
    [CrossStoreQuery("One job submits waiting orders across all stores, each inside the scope of its own store.")]
    internal async Task ProcessWaitingForEnabledProviderOrdersAsync(CancellationToken stoppingToken)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var scopeProvider = scope.ServiceProvider.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var fulfilmentService = scope.ServiceProvider.GetService<IFulfilmentService>();
        var submissionService = scope.ServiceProvider.GetService<IFulfilmentSubmissionService>();
        var providerManager = scope.ServiceProvider.GetService<IFulfilmentProviderManager>();
        var paymentService = scope.ServiceProvider.GetService<IPaymentService>();
        var storeContext = scope.ServiceProvider.GetService<IStoreContext>();
        var multiStoreService = scope.ServiceProvider.GetService<IMerchelloMultiStoreService>();

        if (scopeProvider == null || fulfilmentService == null || submissionService == null || providerManager == null)
        {
            return;
        }

        List<(Guid OrderId, Guid InvoiceId, Guid? StoreId, Guid WarehouseId, ShipmentType FulfillmentType)> candidates;
        using (var readScope = scopeProvider.CreateScope())
        {
            var rows = await readScope.ExecuteWithContextAsync(async db =>
                await db.Orders
                    .FromSqlRaw(
                        "SELECT * FROM merchelloOrders WHERE ExtendedData LIKE {0}",
                        $"%\"{FulfilmentSubmissionService.WaitingForEnabledProviderKey}\"%")
                    .AsNoTracking()
                    .Where(o => (o.Status == OrderStatus.Pending || o.Status == OrderStatus.ReadyToFulfill) &&
                                o.FulfilmentProviderReference == null)
                    .OrderBy(o => o.DateCreated)
                    .Select(o => new { o.Id, o.InvoiceId, o.StoreId, o.WarehouseId, o.FulfillmentType })
                    .Take(50)
                    .ToListAsync(stoppingToken));
            readScope.Complete();
            candidates = rows.Select(r => (r.Id, r.InvoiceId, r.StoreId, r.WarehouseId, r.FulfillmentType)).ToList();
        }

        if (candidates.Count == 0)
        {
            return;
        }

        foreach (var candidate in candidates)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                var storeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                    candidate.StoreId, multiStoreService, stoppingToken);
                using var storeScope = storeContext.BeginResolvedStoreScope(storeTarget);

                bool isIneligible;
                using (var checkScope = scopeProvider.CreateScope())
                {
                    isIneligible = await checkScope.ExecuteWithContextAsync(async db =>
                    {
                        if (candidate.FulfillmentType == ShipmentType.LocalPickup)
                        {
                            return true;
                        }

                        var invoice = await db.Invoices
                            .AsNoTracking()
                            .Where(i => i.Id == candidate.InvoiceId)
                            .Select(i => new { i.Id, i.IsCancelled, i.IsDeleted, i.CustomerId })
                            .FirstOrDefaultAsync(stoppingToken);

                        if (invoice == null || invoice.IsCancelled || invoice.IsDeleted)
                        {
                            return true;
                        }

                        if (await db.Customers.AnyAsync(c => c.Id == invoice.CustomerId && c.IsAnonymized, stoppingToken))
                        {
                            return true;
                        }

                        if (await db.Shipments.AnyAsync(s => s.OrderId == candidate.OrderId && s.Status != ShipmentStatus.Cancelled, stoppingToken))
                        {
                            return true;
                        }

                        return false;
                    });
                    checkScope.Complete();
                }

                if (isIneligible)
                {
                    await ClearWaitingForEnabledProviderMarkAsync(scopeProvider, candidate.OrderId, stoppingToken);
                    continue;
                }

                var providerConfig = await fulfilmentService.ResolveProviderForWarehouseAsync(candidate.WarehouseId, stoppingToken);
                if (providerConfig == null)
                {
                    await ClearWaitingForEnabledProviderMarkAsync(scopeProvider, candidate.OrderId, stoppingToken);
                    continue;
                }

                var registered = await providerManager.GetLinkedProviderAsync(providerConfig, stoppingToken);
                if (registered is { Configuration: not null, IsEnabled: false })
                {
                    // Still disabled: keep the mark so a later re-enable submits it. A provider that is gone is no reason to
                    // wait: the submission records that on the order, so that staff see it.
                    continue;
                }

                if (paymentService != null)
                {
                    var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(candidate.InvoiceId, stoppingToken);
                    var isPaid = paymentStatus == InvoicePaymentStatus.Paid ||
                                 (paymentStatus == InvoicePaymentStatus.PartiallyRefunded &&
                                  (await paymentService.GetInvoicePaymentStatusDetailsAsync(candidate.InvoiceId, stoppingToken))?.BalanceDue <= 0m);
                    if (!isPaid)
                    {
                        await ClearWaitingForEnabledProviderMarkAsync(scopeProvider, candidate.OrderId, stoppingToken);
                        continue;
                    }
                }

                var submitResult = await submissionService.SubmitOrderAsync(
                    new SubmitFulfilmentOrderParameters
                    {
                        OrderId = candidate.OrderId,
                        Source = FulfilmentSubmissionSource.PaymentCreated,
                        RequirePaidInvoice = true,
                        IsAutomatic = true
                    },
                    stoppingToken);

                var stillDisabled = !submitResult.Success &&
                                    submitResult.Messages.Any(m =>
                                        m.Message?.Contains("is disabled", StringComparison.OrdinalIgnoreCase) == true);
                if (!stillDisabled)
                {
                    await ClearWaitingForEnabledProviderMarkAsync(scopeProvider, candidate.OrderId, stoppingToken);
                }

                if (submitResult.Success && !string.IsNullOrEmpty(submitResult.ResultObject?.FulfilmentProviderReference))
                {
                    logger.LogInformation(
                        "Automatically submitted waiting order {OrderId} after fulfilment provider '{ProviderKey}' was re-enabled. Reference: {Reference}",
                        candidate.OrderId,
                        providerConfig.ProviderKey,
                        submitResult.ResultObject.FulfilmentProviderReference);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error checking waiting order {OrderId} for re-enabled fulfilment provider.", candidate.OrderId);
            }
        }
    }

    private async Task ClearWaitingForEnabledProviderMarkAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        Guid orderId,
        CancellationToken ct)
    {
        try
        {
            await TransientDatabaseRetry.ExecuteAsync(async () =>
            {
                using var scope = scopeProvider.CreateScope();
                await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    await OrderRowLock.AcquireAsync(db, orderId, ct);
                    var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == orderId, ct);
                    if (order == null || !order.ExtendedData.ContainsKey(FulfilmentSubmissionService.WaitingForEnabledProviderKey))
                    {
                        return false;
                    }

                    var data = new Dictionary<string, object>(order.ExtendedData);
                    data.Remove(FulfilmentSubmissionService.WaitingForEnabledProviderKey);
                    order.ExtendedData = data;
                    order.DateUpdated = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                    return true;
                });
                scope.Complete();
            }, logger, $"Clearing waiting fulfilment provider mark for order {orderId}", ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not clear waiting fulfilment provider mark for order {OrderId}.", orderId);
        }
    }
}
