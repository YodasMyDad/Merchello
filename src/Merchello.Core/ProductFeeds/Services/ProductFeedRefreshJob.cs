using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.ProductFeeds.Services;

/// <summary>
/// Background service that periodically rebuilds enabled product feeds to keep product and promotions snapshots current.
/// </summary>
public class ProductFeedRefreshJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IOptions<ProductFeedSettings> options,
    IRuntimeState runtimeState,
    ILogger<ProductFeedRefreshJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private readonly ProductFeedSettings _settings = options.Value;
    private readonly TimeSpan _initialDelay = TimeSpan.FromMinutes(2);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(ProductFeedRefreshJob),
                stoppingToken))
        {
            return;
        }

        if (!_settings.AutoRefreshEnabled)
        {
            logger.LogInformation("ProductFeedRefreshJob disabled (Merchello:ProductFeeds:AutoRefreshEnabled=false).");
            return;
        }

        logger.LogInformation(
            "ProductFeedRefreshJob started (refresh interval: {RefreshIntervalHours}h)",
            Math.Max(1, _settings.RefreshIntervalHours));

        try
        {
            await Task.Delay(_initialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var interval = TimeSpan.FromHours(Math.Max(1, _settings.RefreshIntervalHours));
        using var timer = new PeriodicTimer(interval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (seedDataInstallationState.IsInstalling)
                {
                    logger.LogDebug("Seed data installation in progress, skipping product feed refresh run");
                }
                else if (HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(ProductFeedRefreshJob)))
                {
                    await RefreshEnabledFeedsAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                logger.LogDebug("Database not ready yet, skipping product feed refresh run");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error while refreshing product feeds");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        logger.LogInformation("ProductFeedRefreshJob stopped");
    }

    private async Task RefreshEnabledFeedsAsync(CancellationToken cancellationToken)
    {
        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            serviceScopeFactory,
            logger,
            nameof(ProductFeedRefreshJob),
            async (sp, _, ct) =>
            {
                var productFeedService = sp.GetRequiredService<IProductFeedService>();
                var feeds = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () => productFeedService.GetFeedsAsync(ct),
                    logger,
                    "load enabled product feeds",
                    ct);
                var enabledFeeds = feeds.Where(x => x.IsEnabled).ToList();
                if (enabledFeeds.Count == 0)
                {
                    return;
                }

                foreach (var feed in enabledFeeds)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var rebuild = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                            () => productFeedService.RebuildAsync(feed.Id, ct),
                            logger,
                            $"rebuild product feed {feed.Id}",
                            ct);

                        if (rebuild is not { Success: true })
                        {
                            logger.LogWarning(
                                "Scheduled product feed refresh failed for feed {FeedId} ({FeedName}): {Error}",
                                feed.Id,
                                feed.Name,
                                rebuild?.Error ?? "Unknown error");
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Scheduled product feed refresh threw an error for feed {FeedId} ({FeedName})", feed.Id, feed.Name);
                    }
                }
            },
            cancellationToken);
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        return ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
               ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
               ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
    }
}
