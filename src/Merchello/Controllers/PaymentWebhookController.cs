using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Merchello.Controllers;

/// <summary>
/// Public controller for receiving payment provider webhooks
/// </summary>
[ApiController]
[Route("umbraco/merchello/webhooks/payments")]
[AllowAnonymous]
public class PaymentWebhookController(
    IPaymentProviderManager providerManager,
    IPaymentService paymentService,
    IInvoiceService invoiceService,
    IWebhookSecurityService webhookSecurityService,
    ILogger<PaymentWebhookController> logger) : ControllerBase
{

    private const long MaxWebhookPayloadBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Receive webhook from payment provider
    /// </summary>
    [HttpPost("{providerAlias}")]
    [RequestSizeLimit(MaxWebhookPayloadBytes)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> HandleWebhook(
        string providerAlias,
        CancellationToken cancellationToken = default)
    {
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString();

        logger.LogInformation("Received webhook for provider: {Provider}", providerAlias);

        // Check rate limiting first
        if (webhookSecurityService.IsRateLimited(providerAlias, remoteIp))
        {
            webhookSecurityService.LogSecurityEvent(
                WebhookSecurityEventType.RateLimited,
                providerAlias,
                "Webhook rate limit exceeded",
                remoteIp);
            return StatusCode(StatusCodes.Status429TooManyRequests, "Too many requests.");
        }

        // Get the provider
        var registeredProvider = await providerManager.GetProviderAsync(
            providerAlias,
            requireEnabled: false, // Allow webhooks even if provider is disabled
            cancellationToken);

        if (registeredProvider == null)
        {
            logger.LogWarning("Webhook received for unknown provider: {Provider}", providerAlias);
            return NotFound($"Provider '{providerAlias}' not found.");
        }

        // Extract headers first (needed for both form and raw body handling)
        var headers = Request.Headers
            .ToDictionary(
                h => h.Key,
                h => h.Value.ToString(),
                StringComparer.OrdinalIgnoreCase);

        // Never allow untrusted public HTTP callers to smuggle internal test-bypass headers
        headers.Remove("X-Merchello-Skip-Validation");

        // Read the payload - handle Braintree form fields specifically, raw body for all other providers (including form-encoded Mollie webhooks)
        string payload;
        if (string.Equals(providerAlias, "braintree", StringComparison.OrdinalIgnoreCase) &&
            Request.ContentType?.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true)
        {
            // Braintree sends webhooks as form data with bt_signature and bt_payload fields
            // See: https://developer.paypal.com/braintree/docs/guides/webhooks/parse/dotnet/
            IFormCollection form;
            try
            {
                form = await Request.ReadFormAsync(cancellationToken);
            }
            catch (InvalidDataException ex)
            {
                logger.LogWarning(ex, "Malformed form-encoded webhook payload for provider: {Provider}", providerAlias);
                return BadRequest("Malformed form data.");
            }

            var btSignature = form["bt_signature"].ToString();
            var btPayload = form["bt_payload"].ToString();

            if (string.IsNullOrEmpty(btSignature) || string.IsNullOrEmpty(btPayload))
            {
                logger.LogWarning("Missing bt_signature or bt_payload in form data for provider: {Provider}", providerAlias);
                return BadRequest("Missing bt_signature or bt_payload.");
            }

            // Pass bt_signature via headers dict so the provider can access it
            headers["bt_signature"] = btSignature;
            payload = btPayload;

            logger.LogDebug("Extracted Braintree webhook form data: signature length={SignatureLength}, payload length={PayloadLength}",
                btSignature.Length, btPayload.Length);
        }
        else
        {
            // Standard JSON/raw body for other providers (Stripe, PayPal, etc.)
            using var reader = new StreamReader(Request.Body);
            payload = await reader.ReadToEndAsync(cancellationToken);
        }

        if (string.IsNullOrEmpty(payload))
        {
            logger.LogWarning("Empty webhook payload received for provider: {Provider}", providerAlias);
            return BadRequest("Empty payload.");
        }

        // Validate webhook signature
        bool isValid;
        try
        {
            isValid = await registeredProvider.Provider.ValidateWebhookAsync(payload, headers, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error validating webhook signature for provider: {Provider}", providerAlias);
            return BadRequest("Webhook validation failed.");
        }

        if (!isValid)
        {
            webhookSecurityService.LogSecurityEvent(
                WebhookSecurityEventType.SignatureValidationFailed,
                providerAlias,
                "Invalid webhook signature",
                remoteIp);
            return BadRequest("Invalid webhook signature.");
        }

        // Process the webhook
        WebhookProcessingResult result;
        try
        {
            result = await registeredProvider.Provider.ProcessWebhookAsync(payload, headers, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing webhook for provider: {Provider}", providerAlias);
            return StatusCode(StatusCodes.Status500InternalServerError, "Webhook processing failed.");
        }

        if (!result.Success)
        {
            webhookSecurityService.LogSecurityEvent(
                WebhookSecurityEventType.ProcessingFailed,
                providerAlias,
                result.ErrorMessage ?? "Processing failed",
                remoteIp);
            return BadRequest(result.ErrorMessage);
        }

        if (result.AlreadyProcessed)
        {
            webhookSecurityService.LogSecurityEvent(
                WebhookSecurityEventType.DuplicateWebhook,
                providerAlias,
                $"Already processed: {result.TransactionId}",
                remoteIp);
            return Ok(new { message = "Already processed" });
        }

        // Atomically mark as processing to prevent concurrent duplicate handling.
        // Prefer provider's unique webhook EventId (or EventType + TransactionId) so subsequent
        // lifecycle events (refunds, disputes) for the same transaction are not blocked.
        var webhookEventId = !string.IsNullOrWhiteSpace(result.EventId)
            ? result.EventId
            : !string.IsNullOrWhiteSpace(result.TransactionId)
                ? $"{result.EventType}:{result.TransactionId}"
                : Guid.NewGuid().ToString();
        if (!await webhookSecurityService.TryMarkAsProcessingAsync(providerAlias, webhookEventId, cancellationToken))
        {
            webhookSecurityService.LogSecurityEvent(
                WebhookSecurityEventType.DuplicateWebhook,
                providerAlias,
                $"Concurrent duplicate blocked: {webhookEventId}",
                remoteIp);
            return Ok(new { message = "Already processing" });
        }

        string? handlingError;
        try
        {
            // Handle the event based on type
            handlingError = await HandleWebhookEventAsync(providerAlias, result, webhookEventId, cancellationToken);
        }
        catch
        {
            // Clear the processing marker so the webhook can be retried
            webhookSecurityService.ClearProcessingMarker(providerAlias, webhookEventId);
            throw;
        }

        if (handlingError != null)
        {
            webhookSecurityService.ClearProcessingMarker(providerAlias, webhookEventId);
            webhookSecurityService.LogSecurityEvent(
                WebhookSecurityEventType.ProcessingFailed,
                providerAlias,
                handlingError,
                remoteIp);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = handlingError });
        }

        // Mark as permanently processed
        webhookSecurityService.MarkAsProcessed(providerAlias, webhookEventId);

        webhookSecurityService.LogSecurityEvent(
            WebhookSecurityEventType.ProcessedSuccessfully,
            providerAlias,
            $"Event: {result.EventType}, TransactionId: {result.TransactionId}",
            remoteIp);

        return Ok(new { message = "Webhook processed", eventType = result.EventType?.ToString() });
    }

    private async Task<string?> HandleWebhookEventAsync(
        string providerAlias,
        WebhookProcessingResult result,
        string webhookEventId,
        CancellationToken cancellationToken)
    {
        switch (result.EventType)
        {
            case WebhookEventType.PaymentCompleted:
                if (result.InvoiceId.HasValue && !string.IsNullOrEmpty(result.TransactionId) && result.Amount.HasValue)
                {
                    // Check if payment already exists (idempotency)
                    var existingPayment = await paymentService.GetPaymentByTransactionIdAsync(
                        result.TransactionId,
                        cancellationToken);

                    var hasSettlementData = !string.IsNullOrWhiteSpace(result.SettlementCurrency) ||
                                            result.SettlementExchangeRate.HasValue ||
                                            result.SettlementAmount.HasValue;

                    if (existingPayment == null)
                    {
                        var paymentResult = await paymentService.RecordPaymentAsync(
                            new RecordPaymentParameters
                            {
                                InvoiceId = result.InvoiceId.Value,
                                ProviderAlias = providerAlias,
                                TransactionId = result.TransactionId,
                                WebhookEventId = webhookEventId,
                                Amount = result.Amount.Value,
                                CurrencyCode = result.CurrencyCode,
                                Description = "Payment via " + providerAlias + " webhook",
                                SettlementCurrencyCode = result.SettlementCurrency,
                                SettlementExchangeRate = result.SettlementExchangeRate,
                                SettlementAmount = result.SettlementAmount,
                                SettlementExchangeRateSource = hasSettlementData ? providerAlias : null,
                                RiskScore = result.RiskScore,
                                RiskScoreSource = result.RiskScoreSource
                            },
                            cancellationToken);

                        if (paymentResult.Success && paymentResult.ResultObject != null)
                        {
                            // Publish deferred invoice/order notifications now that payment is confirmed
                            await invoiceService.PublishDeferredInvoiceNotificationsAsync(result.InvoiceId.Value, cancellationToken);

                            logger.LogInformation(
                                "Payment recorded from webhook: InvoiceId={InvoiceId}, Amount={Amount}, TransactionId={TransactionId}, RiskScore={RiskScore}",
                                result.InvoiceId,
                                result.Amount,
                                result.TransactionId,
                                result.RiskScore);
                        }
                        else
                        {
                            var errorMessage = paymentResult.Messages.FirstOrDefault()?.Message ?? "Failed to record payment.";
                            logger.LogError(
                                "RecordPaymentAsync failed for InvoiceId={InvoiceId}, TransactionId={TransactionId}: {Error}",
                                result.InvoiceId,
                                result.TransactionId,
                                errorMessage);
                            return errorMessage;
                        }
                    }
                    else if ((hasSettlementData && existingPayment.SettlementAmount == null && string.IsNullOrWhiteSpace(existingPayment.SettlementCurrencyCode)) ||
                             (result.RiskScore.HasValue && !existingPayment.RiskScore.HasValue))
                    {
                        // Backfill settlement/risk data reported asynchronously by the webhook onto the existing payment
                        var backfillResult = await paymentService.RecordPaymentAsync(
                            new RecordPaymentParameters
                            {
                                InvoiceId = existingPayment.InvoiceId,
                                ProviderAlias = providerAlias,
                                TransactionId = result.TransactionId,
                                Amount = result.Amount.Value,
                                CurrencyCode = result.CurrencyCode,
                                SettlementCurrencyCode = result.SettlementCurrency,
                                SettlementExchangeRate = result.SettlementExchangeRate,
                                SettlementAmount = result.SettlementAmount,
                                SettlementExchangeRateSource = hasSettlementData ? providerAlias : null,
                                RiskScore = result.RiskScore,
                                RiskScoreSource = result.RiskScoreSource
                            },
                            cancellationToken);

                        if (!backfillResult.Success)
                        {
                            logger.LogWarning(
                                "Failed to backfill settlement/risk data for existing payment {TransactionId}: {Error}",
                                result.TransactionId,
                                backfillResult.Messages.FirstOrDefault()?.Message);
                        }
                    }
                    else
                    {
                        logger.LogInformation(
                            "Payment already exists for TransactionId={TransactionId}",
                            result.TransactionId);
                    }
                }
                break;

            case WebhookEventType.PaymentFailed:
                logger.LogWarning(
                    "Payment failed event received: InvoiceId={InvoiceId}, TransactionId={TransactionId}",
                    result.InvoiceId,
                    result.TransactionId);
                // Could update invoice status or send notification
                break;

            case WebhookEventType.PaymentCancelled:
                logger.LogInformation(
                    "Payment cancelled event received: InvoiceId={InvoiceId}, TransactionId={TransactionId}",
                    result.InvoiceId,
                    result.TransactionId);
                break;

            case WebhookEventType.RefundCompleted:
                logger.LogInformation(
                    "Refund completed event received: TransactionId={TransactionId}, Amount={Amount}",
                    result.TransactionId,
                    result.Amount);
                // Refunds are typically initiated from backoffice, so already recorded
                break;

            case WebhookEventType.DisputeOpened:
                logger.LogWarning(
                    "Dispute opened event received: TransactionId={TransactionId}",
                    result.TransactionId);
                // Could send notification or update status
                break;

            case WebhookEventType.DisputeResolved:
                logger.LogInformation(
                    "Dispute resolved event received: TransactionId={TransactionId}",
                    result.TransactionId);
                break;

            case WebhookEventType.Unknown:
            default:
                logger.LogDebug(
                    "Unknown webhook event type received from {Provider}",
                    providerAlias);
                break;
        }

        return null;
    }
}
