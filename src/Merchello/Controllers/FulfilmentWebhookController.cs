using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Filters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Merchello.Controllers;

/// <summary>
/// Public controller for receiving fulfilment provider webhooks (from 3PLs).
/// </summary>
[ApiController]
[Route("umbraco/merchello/webhooks/fulfilment")]
[AllowAnonymous]
[ReadsOwnBody]
public class FulfilmentWebhookController(
    IFulfilmentProviderManager providerManager,
    IFulfilmentService fulfilmentService,
    ILogger<FulfilmentWebhookController> logger,
    IRateLimiter? rateLimiter = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : ControllerBase
{
    private const long MaxWebhookPayloadBytes = 2 * 1024 * 1024;
    private const int MaxWebhooksPerMinute = 120;
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Receive store-scoped webhook from fulfilment provider (Multi-Store P3.4.2).
    /// Resolves storeKey and enters store scope before loading provider credentials and verifying signature.
    /// </summary>
    [HttpPost("{providerKey}/{storeKey}")]
    [RequestSizeLimit(MaxWebhookPayloadBytes)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> HandleStoreScopedWebhook(
        string providerKey,
        string storeKey,
        CancellationToken cancellationToken = default)
    {
        if (multiStoreService == null || storeContext == null)
        {
            logger.LogWarning("Fulfilment webhook received for store key '{StoreKey}' (provider: {Provider}) but multi-store context is unavailable.", storeKey, providerKey);
            return NotFound($"Store '{storeKey}' not found.");
        }

        // An archived store still gets events about the orders that it has at the warehouse.
        var store = await multiStoreService.GetStoreByKeyAsync(storeKey, cancellationToken);
        if (store == null)
        {
            logger.LogWarning("Fulfilment webhook received for unknown store key '{StoreKey}' (provider: {Provider})", storeKey, providerKey);
            return NotFound($"Store '{storeKey}' not found.");
        }

        using (storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault))
        {
            return await HandleWebhook(providerKey, cancellationToken);
        }
    }

    /// <summary>
    /// Receive webhook from fulfilment provider (3PL).
    /// </summary>
    [HttpPost("{providerKey}")]
    [RequestSizeLimit(MaxWebhookPayloadBytes)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> HandleWebhook(
        string providerKey,
        CancellationToken cancellationToken = default)
    {
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString();
        logger.LogInformation("Received fulfilment webhook for provider: {Provider} from {RemoteIp}",
            providerKey, remoteIp);

        if (rateLimiter != null && !string.IsNullOrEmpty(remoteIp))
        {
            var rateLimitKey = $"fulfilment_webhook_rate_{providerKey}_{remoteIp}";
            var rateLimit = rateLimiter.TryAcquire(rateLimitKey, MaxWebhooksPerMinute, RateLimitWindow);
            if (!rateLimit.IsAllowed)
            {
                logger.LogWarning(
                    "Fulfilment webhook rate limit exceeded for provider {Provider} from IP {RemoteIp}. Count: {Count}",
                    providerKey,
                    remoteIp,
                    rateLimit.CurrentCount);
                return StatusCode(StatusCodes.Status429TooManyRequests, "Too many requests.");
            }
        }

        // Get the enabled provider (disabled providers must not accept webhooks)
        var registeredProvider = await providerManager.GetProviderAsync(
            providerKey,
            requireEnabled: true,
            cancellationToken);

        if (registeredProvider == null)
        {
            logger.LogWarning("Fulfilment webhook received for unknown or disabled provider: {Provider}", providerKey);
            return NotFound($"Provider '{providerKey}' not found.");
        }

        if (!registeredProvider.Metadata.SupportsWebhooks)
        {
            logger.LogWarning("Fulfilment webhook received for provider that doesn't support webhooks: {Provider}",
                providerKey);
            return BadRequest($"Provider '{providerKey}' does not support webhooks.");
        }

        var providerConfigId = registeredProvider.Configuration?.Id;
        var payload = await CapturePayloadAsync(Request, cancellationToken);
        var messageId = GetWebhookMessageId(Request, payload);

        // Validate webhook signature
        bool isValid;
        try
        {
            isValid = await registeredProvider.Provider.ValidateWebhookAsync(Request, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error validating fulfilment webhook signature for provider: {Provider}", providerKey);
            return StatusCode(StatusCodes.Status500InternalServerError, "Webhook validation failed.");
        }

        if (!isValid)
        {
            logger.LogWarning("Invalid fulfilment webhook signature for provider: {Provider} from {RemoteIp}",
                providerKey, remoteIp);
            return BadRequest("Invalid webhook signature.");
        }

        // Atomic idempotency write before processing webhook to avoid duplicate concurrent execution.
        if (providerConfigId.HasValue)
        {
            var inserted = await fulfilmentService.TryLogWebhookAsync(
                providerConfigId.Value,
                messageId,
                eventType: null,
                payload: payload,
                cancellationToken);
            if (!inserted &&
                await fulfilmentService.IsWebhookInProgressAsync(providerConfigId.Value, messageId, cancellationToken))
            {
                // The first delivery can still fail. The sender must try again, or the event would be lost.
                logger.LogInformation("Fulfilment webhook {MessageId} is still being processed.", messageId);
                Response.Headers.RetryAfter = "60";
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Still being processed.");
            }

            if (!inserted)
            {
                logger.LogInformation("Duplicate fulfilment webhook received. MessageId: {MessageId}", messageId);
                return Ok(new { message = "Already processed" });
            }
        }

        // Process the webhook
        FulfilmentWebhookResult result;
        try
        {
            result = await registeredProvider.Provider.ProcessWebhookAsync(Request, cancellationToken);
        }
        catch (Exception ex)
        {
            await ReleaseWebhookLogForRetryAsync(providerConfigId, messageId);
            logger.LogError(ex, "Error processing fulfilment webhook for provider: {Provider}", providerKey);
            return StatusCode(StatusCodes.Status500InternalServerError, "Webhook processing failed.");
        }

        if (!result.Success)
        {
            await ReleaseWebhookLogForRetryAsync(providerConfigId, messageId);
            logger.LogWarning("Fulfilment webhook processing failed for provider: {Provider}. Error: {Error}",
                providerKey, result.ErrorMessage);
            return StatusCode(StatusCodes.Status500InternalServerError, "Webhook processing failed.");
        }

        var processingErrors = new List<string>();
        var authenticatedProviderKey = registeredProvider.Metadata.Key;

        // Apply shipment updates BEFORE status updates so shipment-level stock allocations and
        // PartiallyShipped vs Shipped status transitions are committed first (prevents 2x allocation
        // and prevents order.shipped payloads from over-allocating partial shipments).
        foreach (var rawShipmentUpdate in result.ShipmentUpdates)
        {
            var shipmentUpdate = rawShipmentUpdate with
            {
                ProviderConfigurationId = providerConfigId,
                ProviderKey = authenticatedProviderKey
            };

            try
            {
                var shipmentResult = await fulfilmentService.ProcessShipmentUpdateAsync(shipmentUpdate, cancellationToken);
                if (!shipmentResult.Success)
                {
                    var error = string.Join(", ", shipmentResult.Messages.Select(m => m.Message));
                    processingErrors.Add($"Shipment update failed for order '{shipmentUpdate.ProviderReference}': {error}");
                    logger.LogWarning("Failed to process shipment update for order {ProviderReference}: {Error}",
                        shipmentUpdate.ProviderReference, error);
                }
                else
                {
                    logger.LogInformation("Processed shipment update for order {ProviderReference}: Shipment {ShipmentId}",
                        shipmentUpdate.ProviderReference, shipmentUpdate.ProviderShipmentId);
                }
            }
            catch (Exception ex)
            {
                processingErrors.Add($"Exception processing shipment update for order '{shipmentUpdate.ProviderReference}': {ex.Message}");
                logger.LogError(ex, "Error processing shipment update for order {ProviderReference}",
                    shipmentUpdate.ProviderReference);
            }
        }

        // Apply status updates AFTER shipment updates, bound to the authenticated provider configuration.
        foreach (var rawStatusUpdate in result.StatusUpdates)
        {
            var statusUpdate = rawStatusUpdate with
            {
                ProviderConfigurationId = providerConfigId,
                ProviderKey = authenticatedProviderKey
            };

            try
            {
                var statusResult = await fulfilmentService.ProcessStatusUpdateAsync(statusUpdate, cancellationToken);
                if (!statusResult.Success)
                {
                    var error = string.Join(", ", statusResult.Messages.Select(m => m.Message));
                    processingErrors.Add($"Status update failed for order '{statusUpdate.ProviderReference}': {error}");
                    logger.LogWarning("Failed to process status update for order {ProviderReference}: {Error}",
                        statusUpdate.ProviderReference, error);
                }
                else
                {
                    logger.LogInformation("Processed status update for order {ProviderReference}: {Status}",
                        statusUpdate.ProviderReference, statusUpdate.MappedStatus);
                }
            }
            catch (Exception ex)
            {
                processingErrors.Add($"Exception processing status update for order '{statusUpdate.ProviderReference}': {ex.Message}");
                logger.LogError(ex, "Error processing status update for order {ProviderReference}",
                    statusUpdate.ProviderReference);
            }
        }

        if (processingErrors.Count > 0)
        {
            await ReleaseWebhookLogForRetryAsync(providerConfigId, messageId);
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                "Failed to apply one or more fulfilment webhook updates.");
        }

        // Process inventory updates (if any)
        if (result.InventoryUpdates.Count > 0)
        {
            logger.LogInformation("Received {Count} inventory updates from {Provider}",
                result.InventoryUpdates.Count, providerKey);
            // Inventory updates are typically handled by IFulfilmentSyncService (Phase 4)
        }

        if (!await CompleteWebhookLogAsync(providerConfigId, messageId, result.EventType, payload, cancellationToken))
        {
            return StatusCode(StatusCodes.Status500InternalServerError, "Failed to persist webhook state.");
        }

        logger.LogInformation("Successfully processed fulfilment webhook from {Provider}. Event: {EventType}, StatusUpdates: {StatusCount}, ShipmentUpdates: {ShipmentCount}",
            providerKey, result.EventType, result.StatusUpdates.Count, result.ShipmentUpdates.Count);

        return Ok(new
        {
            message = "Webhook processed",
            eventType = result.EventType,
            statusUpdates = result.StatusUpdates.Count,
            shipmentUpdates = result.ShipmentUpdates.Count
        });
    }

    /// <summary>
    /// Extracts the webhook message ID from common header patterns.
    /// </summary>
    private static string GetWebhookMessageId(HttpRequest request, string payload)
    {
        // Try common webhook ID headers
        if (request.Headers.TryGetValue("webhook-id", out var webhookId) && !string.IsNullOrEmpty(webhookId))
            return webhookId.ToString();

        if (request.Headers.TryGetValue("X-Webhook-Id", out var xWebhookId) && !string.IsNullOrEmpty(xWebhookId))
            return xWebhookId.ToString();

        if (request.Headers.TryGetValue("X-Shiphero-Message-ID", out var shipHeroId) && !string.IsNullOrEmpty(shipHeroId))
            return shipHeroId.ToString();

        if (request.Headers.TryGetValue("X-Request-Id", out var requestId) && !string.IsNullOrEmpty(requestId))
            return requestId.ToString();

        // Last-resort deterministic ID so logging contract never stores empty IDs.
        // This keeps dedupe behavior stable even for providers missing a message-id header.
        var normalizedPayload = payload ?? string.Empty;
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPayload)));
        return $"hash:{payloadHash}";
    }

    private static async Task<string> CapturePayloadAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        request.EnableBuffering();
        request.Body.Position = 0;
        using var reader = new StreamReader(request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var payload = await reader.ReadToEndAsync(cancellationToken);
        request.Body.Position = 0;
        return payload;
    }

    private async Task<bool> CompleteWebhookLogAsync(
        Guid? providerConfigId,
        string messageId,
        string? eventType,
        string payload,
        CancellationToken cancellationToken)
    {
        if (!providerConfigId.HasValue)
        {
            return true;
        }

        try
        {
            await fulfilmentService.CompleteWebhookLogAsync(
                providerConfigId.Value,
                messageId,
                eventType,
                payload,
                cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Failed to finalize webhook log. ProviderConfig: {ProviderConfigId}, MessageId: {MessageId}",
                providerConfigId.Value,
                messageId);
            await ReleaseWebhookLogForRetryAsync(providerConfigId, messageId);
            return false;
        }
    }

    private async Task ReleaseWebhookLogForRetryAsync(Guid? providerConfigId, string messageId)
    {
        if (!providerConfigId.HasValue || string.IsNullOrWhiteSpace(messageId))
        {
            return;
        }

        try
        {
            await fulfilmentService.RemoveWebhookLogAsync(providerConfigId.Value, messageId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Failed to release webhook log for retry. ProviderConfig: {ProviderConfigId}, MessageId: {MessageId}",
                providerConfigId.Value,
                messageId);
        }
    }
}
