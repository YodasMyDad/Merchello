using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Settings.Services;

/// <summary>
/// Executes background job work across every active Merchello store inside an isolated <see cref="IStoreContext"/>
/// scope. Falls back seamlessly to a single default-store execution on single-store/unpersisted installs.
/// </summary>
public static class MultiStoreBackgroundJobHelper
{
    public static async Task ForEachActiveStoreAsync(
        IServiceScopeFactory serviceScopeFactory,
        ILogger logger,
        string jobName,
        Func<IServiceProvider, MerchelloStore?, CancellationToken, Task> action,
        CancellationToken ct)
    {
        List<MerchelloStore> activeStores = [];
        try
        {
            activeStores = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync<List<MerchelloStore>>(
                async () =>
                {
                    using var discoveryScope = serviceScopeFactory.CreateScope();
                    var multiStoreService = discoveryScope.ServiceProvider.GetService<IMerchelloMultiStoreService>();
                    return multiStoreService != null
                        ? await multiStoreService.GetAllStoresAsync(includeInactive: false, ct)
                        : new List<MerchelloStore>();
                },
                logger,
                $"{jobName} store discovery",
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "{JobName}: failed to enumerate active stores; falling back to default store.", jobName);
        }

        if (activeStores.Count == 0)
        {
            using var scope = serviceScopeFactory.CreateScope();
            await action(scope.ServiceProvider, null, ct);
            return;
        }

        foreach (var store in activeStores)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    async () =>
                    {
                        using var scope = serviceScopeFactory.CreateScope();
                        var storeContext = scope.ServiceProvider.GetService<IStoreContext>();
                        using var storeScope = storeContext?.BeginScope(store.Id, store.StoreKey, store.IsDefault);
                        await action(scope.ServiceProvider, store, ct);
                    },
                    logger,
                    $"{jobName} (store {store.StoreKey})",
                    ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "{JobName}: error processing store {StoreKey} ({StoreId})", jobName, store.StoreKey, store.Id);
            }
        }
    }
}
