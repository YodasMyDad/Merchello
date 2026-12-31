using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Webhooks.Services;

/// <summary>
/// One stored delivery that can be sent straight away. It runs apart from the request (own services, own database scope,
/// no cancellation), so it can finish and record its result after the request has stopped waiting for it.
/// </summary>
internal sealed class InlineDelivery
{
    private readonly Func<Task<bool>> _run;
    private Task<bool>? _task;

    private InlineDelivery(OutboundDeliveryType type, Func<Task<bool>> run)
    {
        Type = type;
        _run = run;
    }

    public OutboundDeliveryType Type { get; }

    public bool HasSucceeded => _task is { IsCompletedSuccessfully: true, Result: true };

    /// <summary>
    /// Prepares a delivery for the store that is active now.
    /// </summary>
    /// <param name="type">What is sent.</param>
    /// <param name="deliveryId">The stored delivery.</param>
    /// <param name="service">Used only when no separate service scope can be created.</param>
    /// <param name="deliver">Sends the delivery and records the result.</param>
    /// <param name="serviceScopeFactory">Creates the separate service scope.</param>
    /// <param name="storeContext">The store that is active now.</param>
    /// <param name="logger">Logger.</param>
    public static InlineDelivery Create<TService>(
        OutboundDeliveryType type,
        Guid deliveryId,
        TService service,
        Func<TService, Task<bool>> deliver,
        IServiceScopeFactory? serviceScopeFactory,
        IStoreContext? storeContext,
        ILogger logger) where TService : class
    {
        // Read the store now: the worker runs without the request's ambient values.
        var hasStore = storeContext != null;
        var storeId = storeContext?.CurrentStoreId ?? Guid.Empty;
        var storeKey = storeContext?.CurrentStoreKey;
        var isDefaultStore = storeContext?.IsDefaultStore ?? true;
        var isMultiStoreActive = storeContext?.IsMultiStoreActive ?? false;
        var isAllStoresScope = storeContext?.IsAllStoresScope ?? false;
        var filter = storeContext?.GetScopeFilter();

        return new InlineDelivery(type, async () =>
        {
            try
            {
                using var services = serviceScopeFactory?.CreateScope();
                var worker = services?.ServiceProvider.GetService<TService>() ?? service;
                var workerStore = services == null ? storeContext : services.ServiceProvider.GetService<IStoreContext>();

                using var storeScope = hasStore && workerStore != null
                    ? isAllStoresScope
                        ? workerStore.BeginAllStoresScope()
                        : workerStore.BeginScope(storeId, storeKey, isDefaultStore, isMultiStoreActive)
                    : null;
                if (isAllStoresScope && workerStore != null && filter is { AllowedStoreIds: { } allowedStoreIds } allowed)
                {
                    workerStore.SetAllowedStores(allowedStoreIds, allowed.AllowedIncludesDefault);
                }

                return await deliver(worker);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "{DeliveryType} delivery {DeliveryId} failed; the background job will retry it.", type, deliveryId);
                return false;
            }
        });
    }

    /// <summary>
    /// Starts sending. The returned task never faults.
    /// </summary>
    public Task Start()
    {
        using var noFlow = ExecutionContext.IsFlowSuppressed() ? (AsyncFlowControl?)null : ExecutionContext.SuppressFlow();
        return _task = Task.Run(_run);
    }
}
