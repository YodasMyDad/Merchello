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
        List<MerchelloStore> activeStores;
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsDatabaseNotReadyException(ex))
        {
            logger.LogDebug(ex, "{JobName}: store table not ready yet; falling back to default store.", jobName);
            activeStores = [];
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "{JobName}: failed to enumerate active stores after retries; aborting tick so secondary stores are not silently skipped.",
                jobName);
            return;
        }

        if (activeStores.Count == 0)
        {
            await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                async () =>
                {
                    using var scope = serviceScopeFactory.CreateScope();
                    await action(scope.ServiceProvider, null, ct);
                },
                logger,
                $"{jobName} (default store)",
                ct);
            return;
        }

        var isMultiStoreActive = activeStores.Count > 1;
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
                        using var storeScope = storeContext?.BeginScope(
                            store.Id,
                            store.StoreKey,
                            store.IsDefault,
                            isMultiStoreActive);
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

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        var msg = ex.ToString();
        return msg.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase);
    }
}
