using Merchello.Core.Shared.Services;
using Merchello.Presence.Dtos;
using Merchello.Presence.Services.Interfaces;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;

namespace Merchello.Presence.Services;

/// <summary>
/// Periodically sweeps stale presence records (e.g. from browser crashes where
/// OnDisconnectedAsync didn't fire cleanly), removes stale connections from SignalR groups,
/// and broadcasts updates to affected groups.
/// </summary>
public sealed class PresenceCleanupHostedService(
    IPresenceTrackingService presenceService,
    IHubContext<MerchelloPresenceHub> hubContext,
    ILogger<PresenceCleanupHostedService> logger,
    IRuntimeState? runtimeState = null) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(45);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteLoopAsync, stoppingToken);

    private async Task ExecuteLoopAsync(CancellationToken stoppingToken)
    {
        if (runtimeState != null &&
            !await HostedServiceRuntimeGate.WaitForRunLevelAsync(
                runtimeState,
                logger,
                nameof(PresenceCleanupHostedService),
                stoppingToken))
        {
            return;
        }

        using var timer = new PeriodicTimer(SweepInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var removedEntries = presenceService.RemoveStale(MaxAge);
                    if (removedEntries.Count == 0)
                    {
                        continue;
                    }

                    // Remove stale connections from SignalR groups so they stop receiving broadcasts
                    foreach (var entry in removedEntries)
                    {
                        try
                        {
                            await hubContext.Groups.RemoveFromGroupAsync(
                                entry.ConnectionId, entry.EntityKey, stoppingToken);
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            logger.LogDebug(
                                ex,
                                "Failed to remove stale connection {ConnectionId} from group {EntityKey}",
                                entry.ConnectionId,
                                entry.EntityKey);
                        }
                    }

                    var changedEntityKeys = removedEntries
                        .Select(e => e.EntityKey)
                        .Distinct(StringComparer.Ordinal)
                        .ToList();

                    foreach (var entityKey in changedEntityKeys)
                    {
                        var records = presenceService.GetPresence(entityKey);
                        var users = records
                            .GroupBy(r => r.UserKey)
                            .Select(g => g.OrderByDescending(r => r.LastSeen).First())
                            .Select(r => new PresenceUserDto(r.UserKey.ToString(), r.DisplayName, r.AvatarUrls))
                            .ToList();

                        await hubContext.Clients.Group(entityKey).SendAsync(
                            "PresenceUpdated", entityKey, users, stoppingToken);
                    }

                    logger.LogDebug(
                        "Presence cleanup removed {EntryCount} stale record(s) from {EntityCount} entities",
                        removedEntries.Count,
                        changedEntityKeys.Count);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error during presence cleanup sweep");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal graceful shutdown
        }
    }
}
