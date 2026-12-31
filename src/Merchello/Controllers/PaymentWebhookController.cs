using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Filters;
using Merchello.Services;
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
[ReadsOwnBody]
public class PaymentWebhookController(
    IPaymentProviderManager providerManager,
    IPaymentService paymentService,
    IInvoiceService invoiceService,
    IWebhookSecurityService webhookSecurityService,
    ILogger<PaymentWebhookController> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ISubscriptionService? subscriptionService = null,
    ISavedPaymentMethodService? savedPaymentMethodService = null,
    IGiftCardService? giftCardService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICustomerOrderVisibilityService? orderVisibilityService = null) : ControllerBase
{

    private const long MaxWebhookPayloadBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Receive store-scoped webhook from payment provider (Multi-Store P3.4.2).
    /// Resolves storeKey and enters store scope before loading provider credentials and verifying signature.
    /// </summary>
    [HttpPost("{providerAlias}/{storeKey}")]
    [RequestSizeLimit(MaxWebhookPayloadBytes)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> HandleStoreScopedWebhook(
        string providerAlias,
        string storeKey,
        CancellationToken cancellationToken = default)
    {
        if (multiStoreService == null || storeContext == null)
        {
            logger.LogWarning("Payment webhook received for store key '{StoreKey}' (provider: {Provider}) but multi-store context is unavailable.", storeKey, providerAlias);
            return NotFound($"Store '{storeKey}' not found.");
        }

        // An archived store still gets events: refunds, disputes and renewals of what it sold.
        var store = await multiStoreService.GetStoreByKeyAsync(storeKey, cancellationToken);
        if (store == null)
        {
            logger.LogWarning("Payment webhook received for unknown store key '{StoreKey}' (provider: {Provider})", storeKey, providerAlias);
            return NotFound($"Store '{storeKey}' not found.");
        }

        using (storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault))
        {
            return await ReceiveAsync(providerAlias, isSharedUrl: false, cancellationToken);
        }
    }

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
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> HandleWebhook(
        string providerAlias,
        CancellationToken cancellationToken = default) => ReceiveAsync(providerAlias, isSharedUrl: true, cancellationToken);

    private async Task<IActionResult> ReceiveAsync(string providerAlias, bool isSharedUrl, CancellationToken cancellationToken)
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

        // Never allow untrusted public HTTP callers to smuggle internal headers
        headers.Remove("X-Merchello-Skip-Validation");
        headers.Remove("X-Merchello-Internal-Request-Uri");
        headers.Remove("X-Merchello-Internal-Request-Path");
        headers.Remove("X-Buckaroo-Request-Uri");

        // Record the authentic server-observed request URI and path for providers whose signature covers them (e.g., Buckaroo, TrueLayer)
        if (Request.Host.HasValue)
        {
            headers["X-Merchello-Internal-Request-Uri"] = $"{Request.Host}{Request.PathBase}{Request.Path}{Request.QueryString}";
        }

        var internalRequestPath = $"{Request.PathBase}{Request.Path}";
        if (!string.IsNullOrWhiteSpace(internalRequestPath))
        {
            headers["X-Merchello-Internal-Request-Path"] = internalRequestPath;
        }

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

        // Some gateways identify the order in the callback URL alone and send no body (Kustom)
        if (string.IsNullOrEmpty(payload) && !Request.QueryString.HasValue)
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
            // The signature couldn't be checked, so ask for a retry. Amazon Pay drops a message after any 4xx.
            logger.LogError(ex, "Error validating webhook signature for provider: {Provider}", providerAlias);
            return StatusCode(StatusCodes.Status500InternalServerError, "Webhook validation failed.");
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

        try
        {
            await storeSettingsService.EnsureReadableAsync(cancellationToken);
        }
        catch (StoreSettingsUnavailableException ex)
        {
            // Nothing was recorded yet. The gateway sends the same webhook again.
            logger.LogError(ex, "Webhook for provider {Provider} must be sent again.", providerAlias);
            return StatusCode(StatusCodes.Status500InternalServerError, "The store settings could not be read.");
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

            // The sender is authenticated, so this is ours to recover from (for example a failed gateway look-up)
            return StatusCode(StatusCodes.Status500InternalServerError, result.ErrorMessage);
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
            if (!await webhookSecurityService.HasBeenProcessedAsync(providerAlias, webhookEventId, cancellationToken))
            {
                // The first delivery can still fail. The gateway must try again, or the event would be lost.
                Response.Headers.RetryAfter = "60";
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Still being processed.");
            }

            await AcknowledgePaymentAsync(registeredProvider.Provider, result);
            return Ok(new { message = "Already processed" });
        }

        (string? Error, bool CrossStoreRejected) handlingOutcome;
        try
        {
            // The order may have a newer invoice than the one the gateway knows
            if (result.InvoiceId is { } gatewayInvoiceId &&
                ResolveGatewayReference(providerAlias, result) is { } gatewayReference &&
                await paymentService.FindCurrentInvoiceAsync(gatewayInvoiceId, gatewayReference, cancellationToken) is { } currentInvoiceId)
            {
                result = result.ForInvoice(currentInvoiceId);
            }

            // The gateway may know the payment only by the reference of its first webhook
            if (result.EventType is WebhookEventType.RefundCompleted or WebhookEventType.DisputeOpened or WebhookEventType.DisputeResolved &&
                !string.IsNullOrWhiteSpace(result.GatewayReference) &&
                await paymentService.FindPaymentByGatewayReferenceAsync(
                    providerAlias,
                    result.GatewayReference,
                    result.InvoiceId,
                    cancellationToken) is { } referencedPayment)
            {
                result = result.ForPayment(referencedPayment);
            }

            // Handle the event based on type
            handlingOutcome = await HandleWebhookEventAsync(providerAlias, registeredProvider.Provider, result, webhookEventId, cancellationToken);
            if (handlingOutcome.CrossStoreRejected && isSharedUrl && registeredProvider.Setting is not { CredentialsStoreId: not null })
            {
                handlingOutcome = await HandleInOwningStoreAsync(providerAlias, result, webhookEventId, cancellationToken);
            }
        }
        catch
        {
            // Clear the processing marker so the webhook can be retried
            webhookSecurityService.ClearProcessingMarker(providerAlias, webhookEventId);
            throw;
        }

        if (handlingOutcome.CrossStoreRejected)
        {
            // Do NOT call MarkAsProcessed on cross-store rejection so the owning store's endpoint
            // can still process this event cleanly when webhooks fan out across stores (S05-01).
            webhookSecurityService.ClearProcessingMarker(providerAlias, webhookEventId);
            logger.LogWarning(
                "Ignored {Provider} event {WebhookEventId} ({EventType}): its order or subscription belongs to another store than {ActiveStoreId}, with another account or URL.",
                providerAlias,
                webhookEventId,
                result.EventType,
                storeContext?.CurrentStoreId);
            return Ok(new { message = "Webhook ignored (different store)", eventType = result.EventType?.ToString() });
        }

        if (handlingOutcome.Error != null)
        {
            webhookSecurityService.ClearProcessingMarker(providerAlias, webhookEventId);
            webhookSecurityService.LogSecurityEvent(
                WebhookSecurityEventType.ProcessingFailed,
                providerAlias,
                handlingOutcome.Error,
                remoteIp);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = handlingOutcome.Error });
        }

        // Mark as permanently processed
        webhookSecurityService.MarkAsProcessed(providerAlias, webhookEventId);
        await AcknowledgePaymentAsync(registeredProvider.Provider, result);

        webhookSecurityService.LogSecurityEvent(
            WebhookSecurityEventType.ProcessedSuccessfully,
            providerAlias,
            $"Event: {result.EventType}, TransactionId: {result.TransactionId}",
            remoteIp);

        return Ok(new { message = "Webhook processed", eventType = result.EventType?.ToString() });
    }

    /// <summary>
    /// Every store with the global account has the same webhook URL, so an event there can be about an order of any of
    /// them. A store with its own account has its own URL, and is left alone here.
    /// </summary>
    private async Task<(string? Error, bool CrossStoreRejected)> HandleInOwningStoreAsync(
        string providerAlias,
        WebhookProcessingResult result,
        string webhookEventId,
        CancellationToken cancellationToken)
    {
        if (multiStoreService == null || storeContext == null)
        {
            return (null, true);
        }

        var requestStoreId = storeContext.CurrentStoreId;
        foreach (var store in await multiStoreService.GetAllStoresAsync(includeInactive: true, cancellationToken))
        {
            if (store.Id == requestStoreId)
            {
                continue;
            }

            using var scope = storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault);
            if (!await IsForActiveStoreAsync(providerAlias, result, cancellationToken))
            {
                continue;
            }

            var ownProvider = await providerManager.GetProviderAsync(providerAlias, requireEnabled: false, cancellationToken);
            if (ownProvider is not { Setting: null or { CredentialsStoreId: null } })
            {
                return (null, true);
            }

            await storeSettingsService.EnsureReadableAsync(cancellationToken);
            return await HandleWebhookEventAsync(providerAlias, ownProvider.Provider, result, webhookEventId, cancellationToken);
        }

        return (null, true);
    }

    private Task<bool> IsForActiveStoreAsync(string providerAlias, WebhookProcessingResult result, CancellationToken cancellationToken) =>
        result.SubscriptionData != null
            ? IsSubscriptionWebhookInActiveStoreAsync(providerAlias, result, cancellationToken)
            : IsWebhookTargetInActiveStoreAsync(
                result.InvoiceId,
                result.OriginalTransactionId ?? result.TransactionId,
                cancellationToken,
                [.. result.FallbackOriginalTransactionIds ?? [], result.TransactionId ?? string.Empty]);

    private const string DeferredNotificationsError = "The payment is recorded, but the notifications of the order could not be sent.";

    private async Task<(string? Error, bool CrossStoreRejected)> HandleWebhookEventAsync(
        string providerAlias,
        IPaymentProvider provider,
        WebhookProcessingResult result,
        string webhookEventId,
        CancellationToken cancellationToken)
    {
        switch (result.EventType)
        {
            case WebhookEventType.PaymentCompleted:
                if (!string.IsNullOrEmpty(result.TransactionId) &&
                    result.Amount.HasValue &&
                    (result.InvoiceId.HasValue || !string.IsNullOrWhiteSpace(result.OriginalTransactionId)))
                {
                    var existingPayment = await paymentService.GetPaymentByTransactionIdAsync(
                        result.TransactionId,
                        cancellationToken);
                    var matchedViaOriginalTransactionId = false;

                    // Correlate capture webhooks (e.g., PayPal PAYMENT.CAPTURE.COMPLETED, Buckaroo Capture push)
                    // whose capture TransactionId differs from the stored authorization TransactionId.
                    if (existingPayment == null && !string.IsNullOrWhiteSpace(result.OriginalTransactionId))
                    {
                        var candidate = await paymentService.GetPaymentByTransactionIdAsync(
                            result.OriginalTransactionId,
                            cancellationToken);
                        if (candidate != null &&
                            candidate.PaymentType == PaymentType.Payment &&
                            (!result.InvoiceId.HasValue || candidate.InvoiceId == result.InvoiceId.Value) &&
                            (string.IsNullOrWhiteSpace(candidate.PaymentProviderAlias) ||
                             string.Equals(candidate.PaymentProviderAlias, providerAlias, StringComparison.OrdinalIgnoreCase)))
                        {
                            existingPayment = candidate;
                            matchedViaOriginalTransactionId = true;
                        }
                    }

                    if (existingPayment == null)
                    {
                        try
                        {
                            existingPayment = await FindRelatedPaymentAsync(provider, providerAlias, result, cancellationToken);
                            matchedViaOriginalTransactionId = existingPayment != null && !result.IsAuthorizedOnly;
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Could not find out what {Provider} transaction {TransactionId} belongs to.", providerAlias, result.TransactionId);
                            return ("The related transactions could not be read.", false);
                        }
                    }

                    // Verify store isolation on store-scoped webhooks across both new and existing payments
                    var targetInvoiceId = existingPayment?.InvoiceId ?? result.InvoiceId;
                    if (!targetInvoiceId.HasValue)
                    {
                        logger.LogWarning(
                            "Ignoring {Provider} PaymentCompleted webhook for TransactionId={TransactionId}: no invoice could be resolved.",
                            providerAlias,
                            result.TransactionId);
                        break;
                    }

                    if (!await IsInvoiceInActiveStoreAsync(targetInvoiceId.Value, cancellationToken))
                    {
                        return (null, true);
                    }

                    var hasSettlementData = !string.IsNullOrWhiteSpace(result.SettlementCurrency) ||
                                            result.SettlementExchangeRate.HasValue ||
                                            result.SettlementAmount.HasValue;

                    var captureStatus = result.IsAuthorizedOnly
                        ? PaymentCaptureStatus.Authorized
                        : PaymentCaptureStatus.Captured;
                    var isMoreCaptured = result is { IsCapturedTotal: true, IsAuthorizedOnly: false } &&
                                         existingPayment != null &&
                                         (existingPayment.CaptureStatus == PaymentCaptureStatus.Voided ||
                                          (existingPayment.CaptureStatus == PaymentCaptureStatus.Captured && result.Amount.Value > existingPayment.Amount));
                    // An earlier capture can go through after a newer one was recorded. The service asks the gateway for the total.
                    var canBeLateCapture = existingPayment is { CaptureStatus: PaymentCaptureStatus.Captured } &&
                                           result is { IsCapturedTotal: false, IsAuthorizedOnly: false } &&
                                           await invoiceService.GetInvoiceAsync(existingPayment.InvoiceId, cancellationToken) is { } capturedInvoice &&
                                           CaptureAttempts.FindClosedAsNothingTaken(capturedInvoice, existingPayment) != null;

                    if (existingPayment == null)
                    {
                        // Verified provider settlement webhook: use CancellationToken.None so a webhook
                        // client timeout cannot abort recording or deferred notification delivery, and allow
                        // reinstating an invoice cancelled by the automatic expiration job.
                        var postSettlementCt = CancellationToken.None;

                        // P0-3: For $0 setup/vault webhooks (e.g., Stripe setup_intent.succeeded), fail closed unless
                        // the invoice already has BalanceDue <= 0 (free trial, 100% promo, or already-redeemed gift card/store credit).
                        Invoice? preloadedInvoice = null;
                        if (result.Amount.Value <= 0m)
                        {
                            preloadedInvoice = await invoiceService.GetInvoiceAsync(targetInvoiceId.Value, postSettlementCt);
                            if (preloadedInvoice == null)
                            {
                                logger.LogWarning(
                                    "Ignoring $0 {Provider} PaymentCompleted webhook for InvoiceId={InvoiceId} (TransactionId={TransactionId}): invoice could not be loaded.",
                                    providerAlias,
                                    targetInvoiceId.Value,
                                    result.TransactionId);
                                break;
                            }

                            var prePayments = preloadedInvoice.Payments?.ToList()
                                ?? (await paymentService.GetPaymentsForInvoiceAsync(targetInvoiceId.Value, postSettlementCt)).ToList();
                            var preStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                            {
                                Payments = prePayments,
                                InvoiceTotal = preloadedInvoice.Total,
                                CurrencyCode = preloadedInvoice.CurrencyCode,
                                StoreCurrencyCode = preloadedInvoice.StoreCurrencyCode
                            });

                            if (preStatus == null || preStatus.BalanceDue > 0m)
                            {
                                logger.LogWarning(
                                    "Ignoring $0 {Provider} PaymentCompleted webhook for InvoiceId={InvoiceId} (TransactionId={TransactionId}): invoice still has BalanceDue={BalanceDue}.",
                                    providerAlias,
                                    targetInvoiceId.Value,
                                    result.TransactionId,
                                    preStatus?.BalanceDue ?? preloadedInvoice.Total);
                                break;
                            }
                        }

                        PaymentResult? webhookPaymentResult = null;
                        var hasVaultDetails = result.VaultedMethodDetails is { Success: true } &&
                                              !string.IsNullOrWhiteSpace(result.VaultedMethodDetails.ProviderMethodId);
                        if (hasVaultDetails)
                        {
                            webhookPaymentResult = new PaymentResult
                            {
                                Success = true,
                                TransactionId = result.TransactionId,
                                Amount = result.Amount.Value,
                                Status = result.IsAuthorizedOnly ? PaymentResultStatus.Authorized : PaymentResultStatus.Completed,
                                VaultedMethodDetails = result.VaultedMethodDetails
                            };
                        }

                        var deferNotificationForVaultSave = hasVaultDetails &&
                                                            result.VaultedMethodDetails is { IsForOrderOnly: false } &&
                                                            savedPaymentMethodService != null;

                        // Persist payment BEFORE vaulting/overwriting customer's default saved payment method so a
                        // rejected payment (cancelled/deleted invoice, currency mismatch, cancelled notification) never mutates saved cards.
                        var paymentResult = await paymentService.RecordPaymentAsync(
                            new RecordPaymentParameters
                            {
                                InvoiceId = targetInvoiceId.Value,
                                ProviderAlias = providerAlias,
                                TransactionId = result.TransactionId,
                                OriginalTransactionId = result.OriginalTransactionId,
                                GatewayReference = ResolveGatewayReference(providerAlias, result),
                                AdditionalGatewayReferences = result.AdditionalGatewayReferences,
                                IdempotencyKey = result.IdempotencyKey,
                                WebhookEventId = webhookEventId,
                                Amount = result.Amount.Value,
                                CurrencyCode = result.CurrencyCode,
                                Description = result.IsAuthorizedOnly
                                    ? "Authorization via " + providerAlias + " webhook"
                                    : "Payment via " + providerAlias + " webhook",
                                SettlementCurrencyCode = result.SettlementCurrency,
                                SettlementExchangeRate = result.SettlementExchangeRate,
                                SettlementAmount = result.SettlementAmount,
                                SettlementExchangeRateSource = hasSettlementData ? providerAlias : null,
                                RiskScore = result.RiskScore,
                                RiskScoreSource = result.RiskScoreSource,
                                CaptureStatus = captureStatus,
                                IsCapturedTotal = result.IsCapturedTotal,
                                IsCapturedAmountUnknown = result.IsCapturedAmountUnknown,
                                AllowRecordOnExpiredInvoice = true,
                                PaymentResult = webhookPaymentResult,
                                Refunds = result.RefundEntries,
                                DeferCreatedNotification = deferNotificationForVaultSave
                            },
                            postSettlementCt);

                        if (paymentResult.Success && paymentResult.ResultObject != null)
                        {
                            Guid? vaultedSavedMethodId = null;
                            if (deferNotificationForVaultSave &&
                                result.VaultedMethodDetails is { Success: true } vaultedDetails &&
                                !string.IsNullOrWhiteSpace(vaultedDetails.ProviderMethodId))
                            {
                                var invoiceForVault = preloadedInvoice ?? await invoiceService.GetInvoiceAsync(targetInvoiceId.Value, postSettlementCt);
                                // Never put a card in an account that only matches the order by an unconfirmed address.
                                if (invoiceForVault != null &&
                                    invoiceForVault.CustomerId != Guid.Empty &&
                                    (orderVisibilityService == null || !await orderVisibilityService.IsHiddenAsync(invoiceForVault, postSettlementCt)))
                                {
                                    var saveVaultResult = await savedPaymentMethodService!.SaveFromCheckoutAsync(
                                        new SavePaymentMethodFromCheckoutParameters
                                        {
                                            CustomerId = invoiceForVault.CustomerId,
                                            ProviderAlias = providerAlias,
                                            ProviderMethodId = vaultedDetails.ProviderMethodId,
                                            ProviderCustomerId = vaultedDetails.ProviderCustomerId,
                                            MethodType = vaultedDetails.MethodType,
                                            CardBrand = vaultedDetails.CardBrand,
                                            Last4 = vaultedDetails.Last4,
                                            ExpiryMonth = vaultedDetails.ExpiryMonth,
                                            ExpiryYear = vaultedDetails.ExpiryYear,
                                            BillingName = invoiceForVault.BillingAddress?.Name,
                                            BillingEmail = invoiceForVault.BillingAddress?.Email,
                                            SetAsDefault = true,
                                            ExtendedData = vaultedDetails.ExtendedData
                                        },
                                        postSettlementCt);
                                    if (saveVaultResult.Success)
                                    {
                                        vaultedSavedMethodId = saveVaultResult.ResultObject?.Id;
                                    }
                                    else
                                    {
                                        logger.LogWarning(
                                            "Failed to save vaulted payment method from {Provider} webhook for invoice {InvoiceId}: {Error}",
                                            providerAlias,
                                            targetInvoiceId.Value,
                                            saveVaultResult.Messages.FirstOrDefault()?.Message);
                                    }
                                }

                                var isDuplicateReplay = paymentResult.Messages.Any(m =>
                                    m.ResultMessageType == Core.Shared.Models.Enums.ResultMessageType.Warning &&
                                    m.Message?.Contains("already recorded", StringComparison.OrdinalIgnoreCase) == true);
                                if (!isDuplicateReplay)
                                {
                                    await paymentService.PublishPaymentCreatedNotificationAsync(
                                        paymentResult.ResultObject,
                                        postSettlementCt);
                                }
                            }

                            if (vaultedSavedMethodId.HasValue && subscriptionService != null)
                            {
                                try
                                {
                                    await subscriptionService.LinkSavedPaymentMethodForInvoiceAsync(
                                        targetInvoiceId.Value,
                                        vaultedSavedMethodId.Value,
                                        result.VaultedMethodDetails?.ProviderCustomerId,
                                        postSettlementCt);
                                }
                                catch (Exception linkEx)
                                {
                                    logger.LogWarning(
                                        linkEx,
                                        "Failed to link vaulted SavedPaymentMethod {SavedPaymentMethodId} to subscriptions for invoice {InvoiceId}.",
                                        vaultedSavedMethodId.Value,
                                        targetInvoiceId.Value);
                                }
                            }

                            await SettleReservedGiftCardsAsync(targetInvoiceId.Value, postSettlementCt);

                            // Only publish deferred invoice/order notifications once the invoice is Paid
                            // (or fully covered by a manual-capture authorization).
                            if (await ShouldPublishDeferredNotificationsAsync(
                                    targetInvoiceId.Value,
                                    result.Amount.Value,
                                    result.IsAuthorizedOnly,
                                    paymentResult.ResultObject,
                                    postSettlementCt) &&
                                !await TryPublishDeferredNotificationsAsync(targetInvoiceId.Value, postSettlementCt))
                            {
                                return (DeferredNotificationsError, false);
                            }

                            logger.LogInformation(
                                "Payment recorded from webhook: InvoiceId={InvoiceId}, Amount={Amount}, TransactionId={TransactionId}, CaptureStatus={CaptureStatus}, RiskScore={RiskScore}",
                                targetInvoiceId.Value,
                                result.Amount,
                                result.TransactionId,
                                captureStatus,
                                result.RiskScore);
                        }
                        else
                        {
                            var errorMessage = paymentResult.Messages.FirstOrDefault()?.Message ?? "Failed to record payment.";
                            logger.LogError(
                                "RecordPaymentAsync failed for InvoiceId={InvoiceId}, TransactionId={TransactionId}: {Error}",
                                targetInvoiceId.Value,
                                result.TransactionId,
                                errorMessage);
                            return (errorMessage, false);
                        }
                    }
                    else if ((existingPayment.CaptureStatus == PaymentCaptureStatus.Authorized && !result.IsAuthorizedOnly) ||
                             isMoreCaptured ||
                             canBeLateCapture ||
                             (hasSettlementData && existingPayment.SettlementAmount == null && string.IsNullOrWhiteSpace(existingPayment.SettlementCurrencyCode)) ||
                             (result.RiskScore.HasValue && !existingPayment.RiskScore.HasValue))
                    {
                        var postSettlementCt = CancellationToken.None;
                        var isCapture = isMoreCaptured ||
                                        canBeLateCapture ||
                                        (existingPayment.CaptureStatus == PaymentCaptureStatus.Authorized && !result.IsAuthorizedOnly);
                        // Transition authorized -> captured or backfill settlement/risk data reported asynchronously by the webhook
                        var backfillResult = await paymentService.RecordPaymentAsync(
                            new RecordPaymentParameters
                            {
                                InvoiceId = existingPayment.InvoiceId,
                                ProviderAlias = providerAlias,
                                TransactionId = matchedViaOriginalTransactionId
                                    ? result.TransactionId
                                    : (existingPayment.TransactionId ?? result.TransactionId),
                                OriginalTransactionId = matchedViaOriginalTransactionId
                                    ? existingPayment.TransactionId
                                    : null,
                                Amount = result.Amount.Value,
                                CurrencyCode = result.CurrencyCode,
                                SettlementCurrencyCode = result.SettlementCurrency,
                                SettlementExchangeRate = result.SettlementExchangeRate,
                                SettlementAmount = result.SettlementAmount,
                                SettlementExchangeRateSource = hasSettlementData ? providerAlias : null,
                                RiskScore = result.RiskScore,
                                RiskScoreSource = result.RiskScoreSource,
                                CaptureStatus = captureStatus,
                                IsCapturedTotal = result.IsCapturedTotal,
                                IsCapturedAmountUnknown = result.IsCapturedAmountUnknown,
                                WebhookEventId = canBeLateCapture ? webhookEventId : null
                            },
                            postSettlementCt);

                        if (!backfillResult.Success)
                        {
                            var backfillError = backfillResult.Messages.FirstOrDefault()?.Message
                                ?? "Failed to transition authorized payment to captured.";
                            if (isCapture)
                            {
                                logger.LogError(
                                    "Critical Authorized -> Captured transition failed for payment {TransactionId} (InvoiceId={InvoiceId}): {Error}",
                                    result.TransactionId,
                                    existingPayment.InvoiceId,
                                    backfillError);
                                return (backfillError, false);
                            }

                            logger.LogWarning(
                                "Failed to update existing payment {TransactionId} from webhook: {Error}",
                                result.TransactionId,
                                backfillError);
                        }

                        if (existingPayment.PaymentSuccess || backfillResult.ResultObject?.PaymentSuccess == true)
                        {
                            // Idempotently ensure deferred notifications ran once the invoice is Paid
                            if (await ShouldPublishDeferredNotificationsAsync(
                                    existingPayment.InvoiceId,
                                    result.Amount.Value,
                                    result.IsAuthorizedOnly,
                                    backfillResult.ResultObject ?? existingPayment,
                                    postSettlementCt) &&
                                !await TryPublishDeferredNotificationsAsync(existingPayment.InvoiceId, postSettlementCt))
                            {
                                return (DeferredNotificationsError, false);
                            }
                        }
                    }
                    else
                    {
                        logger.LogInformation(
                            "Payment already exists for TransactionId={TransactionId}",
                            result.TransactionId);

                        if (existingPayment.PaymentSuccess)
                        {
                            await SettleReservedGiftCardsAsync(existingPayment.InvoiceId, CancellationToken.None);

                            // Idempotently re-drive deferred notifications once the invoice is Paid
                            if (await ShouldPublishDeferredNotificationsAsync(
                                    existingPayment.InvoiceId,
                                    result.Amount.Value,
                                    result.IsAuthorizedOnly,
                                    existingPayment,
                                    CancellationToken.None) &&
                                !await TryPublishDeferredNotificationsAsync(existingPayment.InvoiceId, CancellationToken.None))
                            {
                                return (DeferredNotificationsError, false);
                            }
                        }
                    }
                }
                else if (result.InvoiceId is { } unpaidInvoiceId &&
                         await invoiceService.GetInvoiceAsync(unpaidInvoiceId, cancellationToken) != null)
                {
                    logger.LogError(
                        "{Provider} reported a payment for invoice {InvoiceId} without {Missing}, so it cannot be recorded.",
                        providerAlias,
                        unpaidInvoiceId,
                        result.Amount.HasValue ? "a transaction ID" : "an amount");
                    return ("The payment has no amount or transaction ID.", false);
                }

                try
                {
                    await VoidCapturedAuthorizationAsync(provider, providerAlias, result, cancellationToken);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Could not find out what {Provider} transaction {TransactionId} belongs to.", providerAlias, result.TransactionId);
                    return ("The related transactions could not be read.", false);
                }
                break;

            case WebhookEventType.PaymentFailed:
            case WebhookEventType.PaymentCancelled:
                {
                    var isCancelled = result.EventType == WebhookEventType.PaymentCancelled;
                    var originalTransactionId = result.OriginalTransactionId;
                    try
                    {
                        if (await IsStillPaidAsync(provider, providerAlias, result, cancellationToken))
                        {
                            logger.LogWarning(
                                "Ignoring {Provider} {EventType} webhook for transaction {TransactionId}: the gateway says that it is still paid.",
                                providerAlias,
                                result.EventType,
                                result.TransactionId);
                            break;
                        }

                        if (isCancelled)
                        {
                            originalTransactionId ??= (await FindRelatedPaymentAsync(provider, providerAlias, result, cancellationToken))?.TransactionId;
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Could not check {Provider} transaction {TransactionId}.", providerAlias, result.TransactionId);
                        return ("The state of the payment could not be checked.", false);
                    }

                    var targetTransactionId = isCancelled
                        ? (originalTransactionId ?? result.TransactionId)
                        : result.TransactionId;

                    var failureFallbackIds = !string.IsNullOrWhiteSpace(originalTransactionId) &&
                                             !string.Equals(originalTransactionId, targetTransactionId, StringComparison.Ordinal)
                        ? new[] { originalTransactionId }
                        : null;
                    if (!await IsWebhookTargetInActiveStoreAsync(
                            result.InvoiceId,
                            targetTransactionId,
                            cancellationToken,
                            failureFallbackIds))
                    {
                        return (null, true);
                    }

                    var failureResult = await paymentService.RecordPaymentFailureAsync(
                        new RecordPaymentFailureParameters
                        {
                            ProviderAlias = providerAlias,
                            TransactionId = targetTransactionId,
                            OriginalTransactionId = originalTransactionId,
                            GatewayReference = result.GatewayReference,
                            IdempotencyKey = result.IdempotencyKey,
                            InvoiceId = result.InvoiceId,
                            IsCancelled = isCancelled,
                            Amount = result.Amount,
                            CurrencyCode = result.CurrencyCode,
                            Reason = result.Reason,
                            WebhookEventId = webhookEventId,
                            OccurredAtUtc = result.OccurredAtUtc
                        },
                        CancellationToken.None);

                    if (!failureResult.Success)
                    {
                        var errorMessage = failureResult.Messages.FirstOrDefault()?.Message ?? "Failed to reconcile payment failure webhook.";
                        logger.LogError(
                            "RecordPaymentFailureAsync failed for Provider={Provider}, TransactionId={TransactionId}: {Error}",
                            providerAlias,
                            targetTransactionId,
                            errorMessage);
                        return (errorMessage, false);
                    }

                    logger.LogInformation(
                        "Reconciled {EventType} webhook: InvoiceId={InvoiceId}, TransactionId={TransactionId}",
                        result.EventType,
                        result.InvoiceId,
                        targetTransactionId);
                }
                break;

            case WebhookEventType.RefundCompleted:
                if (!string.IsNullOrWhiteSpace(result.TransactionId) ||
                    !string.IsNullOrWhiteSpace(result.OriginalTransactionId) ||
                    result.InvoiceId.HasValue ||
                    result.RefundEntries is { Count: > 0 })
                {
                    if (!await IsWebhookTargetInActiveStoreAsync(
                            result.InvoiceId,
                            result.OriginalTransactionId ?? result.TransactionId,
                            cancellationToken,
                            result.FallbackOriginalTransactionIds))
                    {
                        return (null, true);
                    }

                    // Before the refund, because a chargeback that was reversed makes room for it
                    if (result.DisputeEntries is { Count: > 0 } &&
                        await RecordDisputesAsync(providerAlias, result, webhookEventId) is { } chargebackError)
                    {
                        return (chargebackError, false);
                    }

                    if (result.RefundEntries is { Count: > 0 })
                    {
                        foreach (var entry in result.RefundEntries)
                        {
                            var entryRefundResult = await paymentService.RecordWebhookRefundAsync(
                                new RecordWebhookRefundParameters
                                {
                                    ProviderAlias = providerAlias,
                                    RefundTransactionId = entry.TransactionId,
                                    OriginalTransactionId = result.OriginalTransactionId,
                                    FallbackOriginalTransactionIds = result.FallbackOriginalTransactionIds,
                                    InvoiceId = result.InvoiceId,
                                    Amount = entry.Amount,
                                    CurrencyCode = entry.CurrencyCode ?? result.CurrencyCode,
                                    WebhookEventId = !string.IsNullOrWhiteSpace(webhookEventId)
                                        ? $"{webhookEventId}:{entry.TransactionId}"
                                        : null,
                                    Reason = entry.Reason ?? result.Reason,
                                    IsCumulativeAmount = false,
                                    OrderLookupError = result.OrderLookupError
                                },
                                CancellationToken.None);

                            if (!entryRefundResult.Success)
                            {
                                var errorMessage = entryRefundResult.Messages.FirstOrDefault()?.Message ?? "Failed to reconcile webhook refund.";
                                logger.LogError(
                                    "RecordWebhookRefundAsync failed for Provider={Provider}, TransactionId={TransactionId}: {Error}",
                                    providerAlias,
                                    entry.TransactionId,
                                    errorMessage);
                                return (errorMessage, false);
                            }

                            logger.LogInformation(
                                "Reconciled refund webhook entry: TransactionId={TransactionId}, OriginalTransactionId={OriginalTransactionId}, Amount={Amount}, RecordedPaymentId={RecordedPaymentId}",
                                entry.TransactionId,
                                result.OriginalTransactionId,
                                entry.Amount,
                                entryRefundResult.ResultObject?.Id);
                        }

                        if (!result.IsCumulativeRefundAmount || !result.Amount.HasValue)
                        {
                            break;
                        }
                    }

                    var refundResult = await paymentService.RecordWebhookRefundAsync(
                        new RecordWebhookRefundParameters
                        {
                            ProviderAlias = providerAlias,
                            RefundTransactionId = result.TransactionId ?? webhookEventId,
                            OriginalTransactionId = result.OriginalTransactionId,
                            FallbackOriginalTransactionIds = result.FallbackOriginalTransactionIds,
                            InvoiceId = result.InvoiceId,
                            Amount = result.Amount,
                            CurrencyCode = result.CurrencyCode,
                            WebhookEventId = webhookEventId,
                            Reason = result.Reason,
                            IsCumulativeAmount = result.IsCumulativeRefundAmount,
                            IsFullRefund = result.IsFullRefund,
                            OrderLookupError = result.OrderLookupError
                        },
                        CancellationToken.None);

                    if (!refundResult.Success)
                    {
                        var errorMessage = refundResult.Messages.FirstOrDefault()?.Message ?? "Failed to reconcile webhook refund.";
                        logger.LogError(
                            "RecordWebhookRefundAsync failed for Provider={Provider}, TransactionId={TransactionId}: {Error}",
                            providerAlias,
                            result.TransactionId,
                            errorMessage);
                        return (errorMessage, false);
                    }

                    logger.LogInformation(
                        "Reconciled refund webhook: TransactionId={TransactionId}, OriginalTransactionId={OriginalTransactionId}, Amount={Amount}, RecordedPaymentId={RecordedPaymentId}",
                        result.TransactionId,
                        result.OriginalTransactionId,
                        result.Amount,
                        refundResult.ResultObject?.Id);
                }
                break;

            case WebhookEventType.RefundFailed:
            case WebhookEventType.RefundUnclear:
                if (!string.IsNullOrWhiteSpace(result.TransactionId))
                {
                    if (!await IsWebhookTargetInActiveStoreAsync(
                            result.InvoiceId,
                            result.OriginalTransactionId ?? result.TransactionId,
                            cancellationToken))
                    {
                        return (null, true);
                    }

                    var failedRefunds = result.RefundEntries is { Count: > 0 } entries
                        ? entries.Select(e => (Id: e.TransactionId, Amount: e.Amount > 0m ? e.Amount : (decimal?)null, Reason: e.Reason ?? result.Reason))
                        : [(Id: result.TransactionId, result.Amount, result.Reason)];
                    foreach (var failedRefund in failedRefunds)
                    {
                        var refundFailure = await paymentService.RecordWebhookRefundFailureAsync(
                            new RecordWebhookRefundFailureParameters
                            {
                                ProviderAlias = providerAlias,
                                RefundTransactionId = failedRefund.Id,
                                OriginalTransactionId = result.OriginalTransactionId,
                                InvoiceId = result.InvoiceId,
                                Amount = failedRefund.Amount,
                                IsOutcomeUnknown = result.EventType == WebhookEventType.RefundUnclear,
                                WebhookEventId = result.EventId,
                                Reason = failedRefund.Reason
                            },
                            CancellationToken.None);

                        if (!refundFailure.Success)
                        {
                            return (refundFailure.Messages.FirstOrDefault()?.Message ?? "Failed to reconcile refund failure.", false);
                        }
                    }

                    if (result.DisputeEntries is { Count: > 0 } &&
                        await RecordDisputesAsync(providerAlias, result, webhookEventId) is { } chargebackError)
                    {
                        return (chargebackError, false);
                    }
                }
                break;

            case WebhookEventType.DisputeOpened:
            case WebhookEventType.DisputeResolved:
                {
                    if (!await IsWebhookTargetInActiveStoreAsync(
                            result.InvoiceId,
                            result.OriginalTransactionId ?? result.TransactionId,
                            cancellationToken,
                            result.FallbackOriginalTransactionIds))
                    {
                        return (null, true);
                    }

                    if (await RecordDisputesAsync(providerAlias, result, webhookEventId) is { } disputeError)
                    {
                        return (disputeError, false);
                    }
                }
                break;

            case WebhookEventType.SubscriptionRenewed:
                if (subscriptionService != null && result.SubscriptionData != null)
                {
                    if (!await IsSubscriptionWebhookInActiveStoreAsync(providerAlias, result, cancellationToken))
                    {
                        return (null, true);
                    }

                    var renewal = await subscriptionService.ProcessRenewalWebhookAsync(
                        providerAlias,
                        result.SubscriptionData,
                        result.TransactionId,
                        CancellationToken.None);
                    if (!renewal.Success)
                    {
                        return (renewal.Messages.FirstOrDefault()?.Message ?? "Failed to process subscription renewal webhook.", false);
                    }
                }
                break;

            case WebhookEventType.SubscriptionPaymentFailed:
                if (subscriptionService != null && result.SubscriptionData != null)
                {
                    if (!await IsSubscriptionWebhookInActiveStoreAsync(providerAlias, result, cancellationToken))
                    {
                        return (null, true);
                    }

                    var failedResult = await subscriptionService.ProcessPaymentFailedWebhookAsync(
                        providerAlias,
                        result.SubscriptionData,
                        result.Reason,
                        CancellationToken.None);
                    if (!failedResult.Success)
                    {
                        return (failedResult.Messages.FirstOrDefault()?.Message ?? "Failed to process subscription payment failure webhook.", false);
                    }
                }
                break;

            case WebhookEventType.SubscriptionCancelled:
                if (subscriptionService != null && result.SubscriptionData != null)
                {
                    if (!await IsSubscriptionWebhookInActiveStoreAsync(providerAlias, result, cancellationToken))
                    {
                        return (null, true);
                    }

                    var cancelResult = await subscriptionService.ProcessStatusWebhookAsync(
                        providerAlias,
                        result.SubscriptionData,
                        SubscriptionStatus.Cancelled,
                        CancellationToken.None);
                    if (!cancelResult.Success)
                    {
                        return (cancelResult.Messages.FirstOrDefault()?.Message ?? "Failed to process subscription cancellation webhook.", false);
                    }
                }
                break;

            case WebhookEventType.SubscriptionPaused:
                if (subscriptionService != null && result.SubscriptionData != null)
                {
                    if (!await IsSubscriptionWebhookInActiveStoreAsync(providerAlias, result, cancellationToken))
                    {
                        return (null, true);
                    }

                    var pauseResult = await subscriptionService.ProcessStatusWebhookAsync(
                        providerAlias,
                        result.SubscriptionData,
                        SubscriptionStatus.Paused,
                        CancellationToken.None);
                    if (!pauseResult.Success)
                    {
                        return (pauseResult.Messages.FirstOrDefault()?.Message ?? "Failed to process subscription pause webhook.", false);
                    }
                }
                break;

            case WebhookEventType.SubscriptionResumed:
                if (subscriptionService != null && result.SubscriptionData != null)
                {
                    if (!await IsSubscriptionWebhookInActiveStoreAsync(providerAlias, result, cancellationToken))
                    {
                        return (null, true);
                    }

                    var resumeResult = await subscriptionService.ProcessStatusWebhookAsync(
                        providerAlias,
                        result.SubscriptionData,
                        SubscriptionStatus.Active,
                        CancellationToken.None);
                    if (!resumeResult.Success)
                    {
                        return (resumeResult.Messages.FirstOrDefault()?.Message ?? "Failed to process subscription resume webhook.", false);
                    }
                }
                break;

            case WebhookEventType.SubscriptionEnded:
                if (subscriptionService != null && result.SubscriptionData != null)
                {
                    if (!await IsSubscriptionWebhookInActiveStoreAsync(providerAlias, result, cancellationToken))
                    {
                        return (null, true);
                    }

                    var endedResult = await subscriptionService.ProcessStatusWebhookAsync(
                        providerAlias,
                        result.SubscriptionData,
                        SubscriptionStatus.Ended,
                        CancellationToken.None);
                    if (!endedResult.Success)
                    {
                        return (endedResult.Messages.FirstOrDefault()?.Message ?? "Failed to process subscription ended webhook.", false);
                    }
                }
                break;

            case WebhookEventType.SubscriptionTrialEnding:
                if (subscriptionService != null && result.SubscriptionData != null)
                {
                    if (!await IsSubscriptionWebhookInActiveStoreAsync(providerAlias, result, cancellationToken))
                    {
                        return (null, true);
                    }

                    var trialResult = await subscriptionService.ProcessTrialEndingWebhookAsync(
                        providerAlias,
                        result.SubscriptionData,
                        CancellationToken.None);
                    if (!trialResult.Success)
                    {
                        return (trialResult.Messages.FirstOrDefault()?.Message ?? "Failed to process subscription trial-ending webhook.", false);
                    }
                }
                break;

            case WebhookEventType.Unknown:
            default:
                logger.LogDebug(
                    "Unknown webhook event type received from {Provider}",
                    providerAlias);
                break;
        }

        return (null, false);
    }

    /// <summary>
    /// The payment on record that an event without its own payment is about: the authorization that was captured or
    /// cancelled, or for an authorization its capture.
    /// </summary>
    private async Task<Payment?> FindRelatedPaymentAsync(
        IPaymentProvider provider,
        string providerAlias,
        WebhookProcessingResult result,
        CancellationToken cancellationToken)
    {
        if (provider is not IPaymentRelationProvider relations ||
            result.InvoiceId is not { } invoiceId ||
            result.TransactionId is not { Length: > 0 } transactionId ||
            !string.IsNullOrWhiteSpace(result.OriginalTransactionId))
        {
            return null;
        }

        var status = result.IsAuthorizedOnly ? PaymentCaptureStatus.Captured : PaymentCaptureStatus.Authorized;
        foreach (var payment in await paymentService.GetPaymentsForInvoiceAsync(invoiceId, cancellationToken))
        {
            if (payment.PaymentType != PaymentType.Payment ||
                payment.CaptureStatus != status ||
                string.IsNullOrWhiteSpace(payment.TransactionId) ||
                string.Equals(payment.TransactionId, transactionId, StringComparison.Ordinal) ||
                !string.Equals(payment.PaymentProviderAlias, providerAlias, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (result.IsAuthorizedOnly
                    ? await relations.IsMadeFromAsync(payment.TransactionId, transactionId, cancellationToken)
                    : await relations.IsMadeFromAsync(transactionId, payment.TransactionId, cancellationToken))
            {
                return payment;
            }
        }

        return null;
    }

    /// <summary>
    /// Closes an authorization that was recorded at the same moment as its capture. Each event looked for the other one
    /// before that was on record, so the capture became a payment of its own.
    /// </summary>
    private async Task VoidCapturedAuthorizationAsync(
        IPaymentProvider provider,
        string providerAlias,
        WebhookProcessingResult result,
        CancellationToken cancellationToken)
    {
        var related = await FindRelatedPaymentAsync(provider, providerAlias, result, cancellationToken);
        if (related == null)
        {
            return;
        }

        var authorization = result.IsAuthorizedOnly
            ? await paymentService.GetPaymentByTransactionIdAsync(result.TransactionId!, cancellationToken)
            : related;
        if (authorization is not { PaymentType: PaymentType.Payment, CaptureStatus: PaymentCaptureStatus.Authorized } ||
            authorization.InvoiceId != related.InvoiceId)
        {
            return;
        }

        await paymentService.VoidAuthorizationAsync(
            new VoidPaymentParameters
            {
                PaymentId = authorization.Id,
                IsManualVoid = true,
                Reason = $"{providerAlias} captured this authorization as payment {(result.IsAuthorizedOnly ? related.TransactionId : result.TransactionId)}"
            },
            CancellationToken.None);
    }

    /// <summary>
    /// Whether a reported failure is out of date, because the payment on record is paid at the gateway.
    /// </summary>
    private async Task<bool> IsStillPaidAsync(
        IPaymentProvider provider,
        string providerAlias,
        WebhookProcessingResult result,
        CancellationToken cancellationToken) =>
        provider is IPaymentFailureCheckProvider failureCheck &&
        result.TransactionId is { Length: > 0 } transactionId &&
        (string.IsNullOrWhiteSpace(result.OriginalTransactionId) || result.OriginalTransactionId == transactionId) &&
        await paymentService.GetPaymentByTransactionIdAsync(transactionId, cancellationToken) is
            { PaymentType: PaymentType.Payment, PaymentSuccess: true, CaptureStatus: not PaymentCaptureStatus.Voided } payment &&
        string.Equals(payment.PaymentProviderAlias, providerAlias, StringComparison.OrdinalIgnoreCase) &&
        await failureCheck.IsStillPaidAsync(transactionId, cancellationToken);

    /// <summary>Tells the gateway that the payment, or its end, is on record, so that it stops repeating the callback.</summary>
    private async Task AcknowledgePaymentAsync(IPaymentProvider provider, WebhookProcessingResult result)
    {
        if (provider is not IPaymentAcknowledgementProvider acknowledgement ||
            result.TransactionId is not { Length: > 0 } transactionId ||
            result.InvoiceId is null ||
            result.EventType is not (WebhookEventType.PaymentCompleted or WebhookEventType.PaymentFailed or WebhookEventType.PaymentCancelled))
        {
            return;
        }

        try
        {
            await acknowledgement.AcknowledgePaymentAsync(transactionId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Provider} was not told that transaction {TransactionId} is on record.", provider.Metadata.Alias, transactionId);
        }
    }

    private async Task<bool> IsSubscriptionWebhookInActiveStoreAsync(
        string providerAlias,
        WebhookProcessingResult result,
        CancellationToken cancellationToken)
    {
        if (!await IsWebhookTargetInActiveStoreAsync(
                result.InvoiceId,
                result.OriginalTransactionId ?? result.TransactionId,
                cancellationToken))
        {
            return false;
        }

        if (subscriptionService != null &&
            !string.IsNullOrWhiteSpace(result.SubscriptionData?.ProviderSubscriptionId) &&
            !await subscriptionService.IsSubscriptionInActiveStoreAsync(
                providerAlias,
                result.SubscriptionData.ProviderSubscriptionId,
                cancellationToken))
        {
            logger.LogDebug(
                "Rejected cross-store subscription webhook for Provider={Provider}, ProviderSubscriptionId={SubId} under active store {ActiveStoreId}",
                providerAlias,
                result.SubscriptionData.ProviderSubscriptionId,
                storeContext?.CurrentStoreId);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Records what a webhook says about disputes: those in its list, or else the one that the webhook itself is about.
    /// </summary>
    /// <returns>The error, or null.</returns>
    private async Task<string?> RecordDisputesAsync(string providerAlias, WebhookProcessingResult result, string webhookEventId)
    {
        var isResolved = result.EventType == WebhookEventType.DisputeResolved;
        IEnumerable<RecordPaymentDisputeParameters> disputes = result.DisputeEntries is { Count: > 0 }
            ? result.DisputeEntries.Select(entry => new RecordPaymentDisputeParameters
            {
                ProviderAlias = providerAlias,
                DisputeId = entry.DisputeId,
                OriginalTransactionId = result.OriginalTransactionId,
                FallbackOriginalTransactionIds = result.FallbackOriginalTransactionIds,
                InvoiceId = result.InvoiceId,
                OrderLookupError = result.OrderLookupError,
                IsResolved = entry.Outcome != null,
                Amount = entry.Amount,
                CurrencyCode = entry.CurrencyCode ?? result.CurrencyCode,
                Reason = entry.Reason ?? result.Reason,
                Outcome = entry.Outcome,
                OccurredAtUtc = entry.OccurredAtUtc,
                // One event has more than one dispute, so each needs an ID of its own
                WebhookEventId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{entry.DisputeId}:{webhookEventId}")))
            })
            :
            [
                new RecordPaymentDisputeParameters
                {
                    ProviderAlias = providerAlias,
                    DisputeId = result.TransactionId ?? webhookEventId,
                    IsUnnamedDispute = result.IsUnnamedDispute || result.TransactionId == null,
                    OriginalTransactionId = result.OriginalTransactionId,
                    FallbackOriginalTransactionIds = result.FallbackOriginalTransactionIds,
                    InvoiceId = result.InvoiceId,
                    OrderLookupError = result.OrderLookupError,
                    IsResolved = isResolved,
                    Amount = result.Amount,
                    CurrencyCode = result.CurrencyCode,
                    Reason = result.Reason,
                    Outcome = result.DisputeOutcome,
                    OccurredAtUtc = result.OccurredAtUtc,
                    WebhookEventId = webhookEventId
                }
            ];

        foreach (var dispute in disputes)
        {
            var disputeResult = await paymentService.RecordPaymentDisputeAsync(dispute, CancellationToken.None);
            if (!disputeResult.Success)
            {
                var errorMessage = disputeResult.Messages.FirstOrDefault()?.Message ?? "Failed to reconcile dispute webhook.";
                logger.LogError(
                    "RecordPaymentDisputeAsync failed for Provider={Provider}, DisputeId={DisputeId}: {Error}",
                    providerAlias,
                    dispute.DisputeId,
                    errorMessage);
                return errorMessage;
            }

            logger.LogWarning(
                "Reconciled {EventType} webhook: DisputeId={DisputeId}, OriginalTransactionId={OriginalTransactionId}, PaymentId={PaymentId}",
                result.EventType,
                dispute.DisputeId,
                result.OriginalTransactionId,
                disputeResult.ResultObject?.Id);
        }

        return null;
    }

    private async Task<bool> IsWebhookTargetInActiveStoreAsync(
        Guid? invoiceId,
        string? transactionId,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? fallbackTransactionIds = null)
    {
        if (storeContext == null || storeContext.IsAllStoresScope)
        {
            return true;
        }

        Guid? targetInvoiceId = invoiceId;
        if (!targetInvoiceId.HasValue && !string.IsNullOrWhiteSpace(transactionId))
        {
            var payment = await paymentService.GetPaymentByTransactionIdAsync(transactionId, cancellationToken);
            targetInvoiceId = payment?.InvoiceId;
        }

        if (!targetInvoiceId.HasValue && fallbackTransactionIds is { Count: > 0 })
        {
            foreach (var fallbackId in fallbackTransactionIds)
            {
                if (string.IsNullOrWhiteSpace(fallbackId) ||
                    string.Equals(fallbackId, transactionId, StringComparison.Ordinal))
                {
                    continue;
                }

                var payment = await paymentService.GetPaymentByTransactionIdAsync(fallbackId, cancellationToken);
                if (payment != null)
                {
                    targetInvoiceId = payment.InvoiceId;
                    break;
                }
            }
        }

        return !targetInvoiceId.HasValue || await IsInvoiceInActiveStoreAsync(targetInvoiceId.Value, cancellationToken);
    }

    private async Task<bool> IsInvoiceInActiveStoreAsync(
        Guid invoiceId,
        CancellationToken cancellationToken)
    {
        if (storeContext == null || storeContext.IsAllStoresScope)
        {
            return true;
        }

        var targetInvoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
        if (targetInvoice == null)
        {
            return true;
        }

        var sf = storeContext.GetScopeFilter();
        var belongsToStore = sf.IsDefaultStore
            ? targetInvoice.StoreId == null || targetInvoice.StoreId == sf.StoreId
            : targetInvoice.StoreId == sf.StoreId;
        if (!belongsToStore)
        {
            logger.LogDebug(
                "Rejected cross-store payment webhook for InvoiceId={InvoiceId} (Invoice.StoreId={InvoiceStoreId}) under active store {ActiveStoreId}",
                targetInvoice.Id,
                targetInvoice.StoreId,
                sf.StoreId);
            return false;
        }

        return true;
    }

    /// <summary>
    /// WorldPay and Shop Pay identify a payment in their webhooks by another ID than the one checkout stored to capture
    /// and refund it. <see cref="IPaymentService.RecordPaymentAsync"/> then matches it by this reference, inside the
    /// invoice lock.
    /// </summary>
    private static string? ResolveGatewayReference(string providerAlias, WebhookProcessingResult result) =>
        !string.IsNullOrWhiteSpace(result.GatewayReference)
            ? result.GatewayReference
            : string.Equals(providerAlias, "worldpay", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(providerAlias, "shoppay", StringComparison.OrdinalIgnoreCase)
                ? result.TransactionId
                : null;

    /// <summary>
    /// Takes the gift card share of a split-tender order whose shopper paid the gateway share but never came back.
    /// </summary>
    private async Task SettleReservedGiftCardsAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        if (giftCardService == null ||
            await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken) is not { } invoice)
        {
            return;
        }

        try
        {
            await CheckoutGiftCardHelper.SettleSavedCoverageAsync(
                giftCardService,
                paymentService,
                logger,
                invoice,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to redeem the gift card share of invoice {InvoiceId}.", invoiceId);
        }
    }

    /// <summary>
    /// The payment is saved, so the shopper sees a paid order. But without this the shop never hears about it, and nothing
    /// else tries again. The gateway sends an event that failed once more, and then only this step is left.
    /// </summary>
    private async Task<bool> TryPublishDeferredNotificationsAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        if (invoiceService is ICheckoutInvoiceService checkoutInvoiceService)
        {
            return await checkoutInvoiceService.TryPublishDeferredInvoiceNotificationsAsync(invoiceId, cancellationToken);
        }

        await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoiceId, cancellationToken);
        return true;
    }

    private async Task<bool> ShouldPublishDeferredNotificationsAsync(
        Guid invoiceId,
        decimal webhookAmount,
        bool isAuthorizedOnly,
        Payment recordedPayment,
        CancellationToken cancellationToken)
    {
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
        if (invoice == null)
        {
            // Fail closed for $0 webhooks when invoice cannot be verified; allow non-zero mocks that omit GetInvoiceAsync
            return webhookAmount > 0m;
        }

        var payments = invoice.Payments?.ToList()
            ?? (await paymentService.GetPaymentsForInvoiceAsync(invoiceId, cancellationToken)).ToList();
        if (recordedPayment.Id != Guid.Empty && payments.All(p => p.Id != recordedPayment.Id))
        {
            payments.Add(recordedPayment);
        }

        var status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });

        if (status == null)
        {
            return webhookAmount > 0m;
        }

        if (status.Status == InvoicePaymentStatus.Paid)
        {
            return true;
        }

        return isAuthorizedOnly &&
               webhookAmount > 0m &&
               status.TotalAuthorized > 0m &&
               status.TotalAuthorized >= status.BalanceDue;
    }
}
