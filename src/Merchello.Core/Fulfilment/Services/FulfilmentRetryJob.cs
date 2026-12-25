using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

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
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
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
                await timer.WaitForNextTickAsync(stoppingToken);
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
}
