using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks.Interfaces;

namespace Merchello.Core.Protocols.Webhooks;

/// <summary>
/// Background service that enforces configured UCP signing key rotation policy.
/// </summary>
public class UcpSigningKeyRotationJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IOptions<ProtocolSettings> settings,
    IRuntimeState runtimeState,
    ILogger<UcpSigningKeyRotationJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private readonly int _rotationDays = settings.Value.Ucp.SigningKeyRotationDays;
    private readonly TimeSpan _checkInterval = TimeSpan.FromDays(1);
    private readonly TimeSpan _initialDelay = TimeSpan.FromMinutes(2);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(UcpSigningKeyRotationJob),
                stoppingToken))
        {
            return;
        }

        if (_rotationDays <= 0)
        {
            logger.LogInformation(
                "UCP signing key rotation is disabled (SigningKeyRotationDays={RotationDays}); housekeeping sweep will still prune expired UCP sessions and idempotency records. CheckIntervalHours={CheckIntervalHours}",
                _rotationDays,
                _checkInterval.TotalHours);
        }
        else
        {
            logger.LogInformation(
                "UCP signing key rotation job started. RotationDays={RotationDays}, CheckIntervalHours={CheckIntervalHours}",
                _rotationDays,
                _checkInterval.TotalHours);
        }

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
                    HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(UcpSigningKeyRotationJob)))
                {
                    await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        () => RotateIfDueAsync(stoppingToken),
                        logger,
                        "UCP signing key rotation check",
                        stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                logger.LogDebug("Database not ready yet, skipping UCP signing key rotation check");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error while checking UCP signing key rotation policy");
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

        logger.LogInformation("UCP signing key rotation job stopped");
    }

    internal async Task RotateIfDueAsync(CancellationToken ct)
    {
        using var scope = serviceScopeFactory.CreateScope();
        if (_rotationDays > 0)
        {
            var signingKeyStore = scope.ServiceProvider.GetRequiredService<ISigningKeyStore>();
            var rotated = await signingKeyStore.RotateKeysIfDueAsync(_rotationDays, ct);

            if (rotated)
            {
                logger.LogInformation(
                    "UCP signing key rotation executed successfully using policy threshold of {RotationDays} days",
                    _rotationDays);
            }
        }

        // Prune expired idempotency records and protocol sessions in the same periodic housekeeping sweep
        var idempotencyStore = scope.ServiceProvider.GetService<IUcpIdempotencyStore>();
        if (idempotencyStore != null)
        {
            var prunedIdempotency = await idempotencyStore.PruneExpiredAsync(ct);
            if (prunedIdempotency > 0)
            {
                logger.LogInformation("Pruned {Count} expired UCP idempotency records.", prunedIdempotency);
            }
        }

        var sessionStore = scope.ServiceProvider.GetService<IProtocolSessionStore>();
        if (sessionStore != null)
        {
            var prunedSessions = await sessionStore.PruneExpiredAsync(ct);
            if (prunedSessions > 0)
            {
                logger.LogInformation("Pruned {Count} expired UCP protocol sessions.", prunedSessions);
            }
        }
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        return ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
               ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
               ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
    }
}
