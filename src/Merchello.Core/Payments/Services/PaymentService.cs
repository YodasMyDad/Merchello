using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Service for handling payment operations.
/// </summary>
public class PaymentService(
    IPaymentProviderManager providerManager,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    PaymentFactory paymentFactory,
    ICurrencyService currencyService,
    IMerchelloNotificationPublisher notificationPublisher,
    IRateLimiter rateLimiter,
    IPaymentIdempotencyService idempotencyService,
    IOptions<MerchelloSettings> settings,
    ILogger<PaymentService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null) : IPaymentService
{
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly ICurrencyService _currencyService = currencyService;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private async Task<string> GetEffectiveStoreCurrencyCodeAsync(CancellationToken cancellationToken)
    {
        var runtimeCurrency = _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode
            : null;
        return !string.IsNullOrWhiteSpace(runtimeCurrency)
            ? runtimeCurrency
            : _settings.StoreCurrencyCode;
    }

    /// <summary>
    /// Rate limit: max 10 payment session requests per minute per invoice.
    /// </summary>
    private const int MaxPaymentSessionsPerMinute = 10;

    /// <summary>
    /// Rate limit window duration.
    /// </summary>
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Striped locks to serialize concurrent refunds against the same original payment.
    /// </summary>
    private static readonly SemaphoreSlim[] RefundLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static SemaphoreSlim GetRefundLock(Guid paymentId) =>
        RefundLocks[(paymentId.GetHashCode() & int.MaxValue) % RefundLocks.Length];

    /// <inheritdoc />
    public async Task<PaymentSessionResult> CreatePaymentSessionAsync(
        CreatePaymentSessionParameters parameters,
        CancellationToken cancellationToken = default)
    {
        // Rate limit payment session creation per invoice (avoid shared Guid.Empty bucket for DirectForm)
        var rateLimitKey = parameters.InvoiceId != Guid.Empty
            ? $"payment_rate_{parameters.InvoiceId}"
            : $"payment_rate_direct_{parameters.ProviderAlias}:{(parameters.CustomerEmail ?? "anonymous").Trim().ToLowerInvariant()}";
        var rateLimitResult = rateLimiter.TryAcquire(rateLimitKey, MaxPaymentSessionsPerMinute, RateLimitWindow);

        if (!rateLimitResult.IsAllowed)
        {
            logger.LogWarning(
                "Rate limit exceeded for payment sessions on invoice {InvoiceId}. Count: {Count}",
                parameters.InvoiceId, rateLimitResult.CurrentCount);
            return PaymentSessionResult.Failed(
                "Too many payment attempts. Please wait a moment before trying again.");
        }

        // Get the provider
        var registeredProvider = await providerManager.GetProviderAsync(parameters.ProviderAlias, requireEnabled: true, cancellationToken);
        if (registeredProvider == null)
        {
            return PaymentSessionResult.Failed(
                $"Payment provider '{parameters.ProviderAlias}' is not available or not enabled.");
        }

        // Check if this is a DirectForm method that doesn't require an invoice
        // DirectForm methods (e.g., Purchase Order) defer invoice creation until form submission
        // to prevent ghost orders when form validation fails
        var methodDefinition = registeredProvider.Provider.GetAvailablePaymentMethods()
            .FirstOrDefault(m => m.Alias == (parameters.MethodAlias ?? parameters.ProviderAlias));

        if (methodDefinition?.IntegrationType == PaymentIntegrationType.DirectForm)
        {
            // DirectForm methods don't need an invoice - they just return form fields
            // The invoice is created later in ProcessDirectPayment after form validation
            var directFormRequest = new PaymentRequest
            {
                InvoiceId = parameters.InvoiceId,
                MethodAlias = parameters.MethodAlias,
                Amount = 0,
                Currency = string.Empty,
                ReturnUrl = parameters.ReturnUrl,
                CancelUrl = parameters.CancelUrl,
                SavePaymentMethod = parameters.SavePaymentMethod,
                CustomerEmail = parameters.CustomerEmail,
                CustomerName = parameters.CustomerName
            };

            try
            {
                var directFormResult = await registeredProvider.Provider.CreatePaymentSessionAsync(directFormRequest, cancellationToken);

                logger.LogInformation(
                    "DirectForm payment session created for provider {Provider}. Success: {Success}, SessionId: {SessionId}",
                    parameters.ProviderAlias, directFormResult.Success, directFormResult.SessionId);

                return directFormResult;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to create DirectForm payment session for provider {Provider}", parameters.ProviderAlias);
                return PaymentSessionResult.Failed($"Payment session creation failed: {ex.Message}");
            }
        }

        // Load the invoice to get amount and details (required for non-DirectForm methods)
        using var scope = efCoreScopeProvider.CreateScope();
        var invoice = await scope.ExecuteWithContextAsync(async db =>
            await db.Invoices
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken));
        scope.Complete();

        if (invoice == null)
        {
            return PaymentSessionResult.Failed("Invoice not found.");
        }

        // Create the payment request
        var webhookUrl = !string.IsNullOrWhiteSpace(parameters.WebhookUrl)
            ? parameters.WebhookUrl
            : BuildWebhookUrl(parameters.ReturnUrl, registeredProvider.Metadata.WebhookPath);

        var request = new PaymentRequest
        {
            InvoiceId = parameters.InvoiceId,
            MethodAlias = parameters.MethodAlias,
            Amount = invoice.Total,
            Currency = invoice.CurrencyCode,
            ReturnUrl = parameters.ReturnUrl,
            CancelUrl = parameters.CancelUrl,
            WebhookUrl = webhookUrl,
            CustomerId = invoice.CustomerId,
            CustomerEmail = parameters.CustomerEmail ?? invoice.BillingAddress?.Email,
            CustomerName = parameters.CustomerName ?? invoice.BillingAddress?.Name,
            Description = $"Payment for Invoice {invoice.InvoiceNumber}",
            SavePaymentMethod = parameters.SavePaymentMethod,
            Metadata = new()
            {
                ["invoiceId"] = parameters.InvoiceId.ToString(),
                ["invoiceNumber"] = invoice.InvoiceNumber
            }
        };

        try
        {
            var result = await registeredProvider.Provider.CreatePaymentSessionAsync(request, cancellationToken);

            logger.LogInformation(
                "Payment session created for invoice {InvoiceId} via {Provider}. Success: {Success}, SessionId: {SessionId}",
                parameters.InvoiceId, parameters.ProviderAlias, result.Success, result.SessionId);

            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to create payment session for invoice {InvoiceId} via {Provider}", parameters.InvoiceId, parameters.ProviderAlias);
            return PaymentSessionResult.Failed($"Payment session creation failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment>> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Payment>();
        var invoiceLock = InvoicePaymentLocks.GetLock(request.InvoiceId);
        await invoiceLock.WaitAsync(cancellationToken);
        var hasProcessingMarker = false;

        try
        {
            // Check idempotency if key provided
            if (!string.IsNullOrEmpty(request.IdempotencyKey))
            {
                var cachedResult = await idempotencyService.GetCachedPaymentResultAsync(request.IdempotencyKey, cancellationToken);
                if (cachedResult != null)
                {
                    if (cachedResult.InvoiceId.HasValue && cachedResult.InvoiceId.Value != request.InvoiceId)
                    {
                        logger.LogWarning(
                            "Idempotency key {Key} is already associated with invoice {ExistingInvoiceId}; rejecting payment attempt for invoice {RequestedInvoiceId}.",
                            request.IdempotencyKey, cachedResult.InvoiceId.Value, request.InvoiceId);
                        result.AddErrorMessage("Idempotency key has already been used for a different invoice.");
                        return result;
                    }

                    var existingPayment = await GetPaymentByIdempotencyKeyAsync(
                        request.IdempotencyKey,
                        cancellationToken,
                        PaymentType.Payment);

                    if (existingPayment != null && existingPayment.InvoiceId != request.InvoiceId)
                    {
                        logger.LogWarning(
                            "Idempotency key {Key} belongs to invoice {ExistingInvoiceId}; rejecting payment attempt for invoice {RequestedInvoiceId}.",
                            request.IdempotencyKey, existingPayment.InvoiceId, request.InvoiceId);
                        result.AddErrorMessage("Idempotency key has already been used for a different invoice.");
                        return result;
                    }

                    logger.LogInformation(
                        "Returning cached payment result for idempotency key {Key}",
                        request.IdempotencyKey);

                    if (cachedResult.Success)
                    {
                        if (existingPayment != null)
                        {
                            existingPayment.PaymentResult = cachedResult;
                            result.ResultObject = existingPayment;
                        }

                        result.AddSuccessMessage("Payment already processed (idempotent request).");
                    }
                    else
                    {
                        result.AddErrorMessage(cachedResult.ErrorMessage ?? "Payment previously failed.");
                    }
                    return result;
                }

                // Fail closed if the idempotency key already belongs to another invoice or payment type in DB
                var existingAnyByKey = await GetAnyPaymentByIdempotencyKeyAsync(request.IdempotencyKey, cancellationToken);
                if (existingAnyByKey != null)
                {
                    if (existingAnyByKey.InvoiceId != request.InvoiceId || existingAnyByKey.PaymentType != PaymentType.Payment)
                    {
                        logger.LogWarning(
                            "Idempotency key {Key} is already associated with invoice {ExistingInvoiceId} ({PaymentType}); rejecting payment attempt for invoice {RequestedInvoiceId}.",
                            request.IdempotencyKey, existingAnyByKey.InvoiceId, existingAnyByKey.PaymentType, request.InvoiceId);
                        result.AddErrorMessage("Idempotency key has already been used for a different invoice.");
                        return result;
                    }

                    result.ResultObject = existingAnyByKey;
                    result.AddSuccessMessage("Payment already processed (idempotent request).");
                    return result;
                }

                // Mark as processing to prevent concurrent duplicates
                if (!await idempotencyService.TryMarkAsProcessingAsync(request.IdempotencyKey, cancellationToken))
                {
                    result.AddErrorMessage("Payment is already being processed. Please wait.");
                    return result;
                }

                hasProcessingMarker = true;
            }

            // Inside the per-invoice lock, ensure concurrent requests cannot charge an already-settled invoice
            if (request.InvoiceId != Guid.Empty)
            {
                var payableError = await CheckInvoicePayableInsideLockAsync(request.InvoiceId, cancellationToken);
                if (payableError != null)
                {
                    logger.LogWarning(
                        "Blocking payment attempt for invoice {InvoiceId}: {Reason}",
                        request.InvoiceId, payableError);
                    result.AddErrorMessage(payableError);
                    return result;
                }
            }

            // Get the provider
            var registeredProvider = await providerManager.GetProviderAsync(request.ProviderAlias, requireEnabled: true, cancellationToken);
            if (registeredProvider == null)
            {
                result.AddErrorMessage($"Payment provider '{request.ProviderAlias}' is not available or not enabled.");
                return result;
            }

            // Process the payment with the provider
            var paymentResult = await registeredProvider.Provider.ProcessPaymentAsync(request, cancellationToken);

            if (!paymentResult.Success)
            {
                if (paymentResult.Status == PaymentResultStatus.RequiresAction && paymentResult.ActionRequired != null)
                {
                    // Processing marker cleared in finally (never cache) so customer can complete 3DS challenge and resubmit
                    // Attach unpersisted Payment carrier holding ActionRequired while keeping result.Success == false
                    // so existing callers remain fail-closed while orchestration can surface the challenge to the adapter.
                    result.ResultObject = paymentFactory.CreateNonPersistedResultCarrier(
                        request.InvoiceId,
                        request.ProviderAlias,
                        paymentResult);
                    result.AddErrorMessage(paymentResult.ErrorMessage ?? "Additional authentication is required.");
                    return result;
                }

                if (!string.IsNullOrEmpty(request.IdempotencyKey))
                {
                    idempotencyService.CachePaymentResult(request.IdempotencyKey, paymentResult);
                    hasProcessingMarker = false;
                }

                result.AddErrorMessage(paymentResult.ErrorMessage ?? "Payment processing failed.");
                return result;
            }

            // Check if provider explicitly wants to skip payment recording (e.g., Purchase Order)
            if (paymentResult.SkipPaymentRecording)
            {
                if (!string.IsNullOrEmpty(request.IdempotencyKey))
                {
                    idempotencyService.CachePaymentResult(request.IdempotencyKey, paymentResult);
                    hasProcessingMarker = false;
                }

                logger.LogInformation(
                    "Skipping payment recording for invoice {InvoiceId} via {Provider} (SkipPaymentRecording=true)",
                    request.InvoiceId, request.ProviderAlias);

                result.AddSuccessMessage("Payment method accepted. Payment will be recorded when received.");
                return result;
            }

            // Only record Completed or Authorized payments as PaymentSuccess = true.
            // Never record Pending or RequiresAction payments as successful/paid before confirmation.
            if (paymentResult.Status == PaymentResultStatus.Completed ||
                paymentResult.Status == PaymentResultStatus.Authorized)
            {
                // Look up the method display name from the provider
                var methodDisplayName = GetMethodDisplayName(registeredProvider.Provider, request.MethodAlias);

                var recordResult = await RecordPaymentAsync(
                    new RecordPaymentParameters
                    {
                        InvoiceId = request.InvoiceId,
                        ProviderAlias = request.ProviderAlias,
                        TransactionId = paymentResult.TransactionId ?? Guid.NewGuid().ToString("N"),
                        IdempotencyKey = request.IdempotencyKey,
                        Amount = paymentResult.Amount ?? request.Amount ?? 0,
                        SettlementCurrencyCode = paymentResult.SettlementCurrency,
                        SettlementExchangeRate = paymentResult.SettlementExchangeRate,
                        SettlementAmount = paymentResult.SettlementAmount,
                        SettlementExchangeRateSource = request.ProviderAlias,
                        RiskScore = paymentResult.RiskScore,
                        RiskScoreSource = paymentResult.RiskScoreSource,
                        MethodAlias = request.MethodAlias,
                        MethodDisplayName = methodDisplayName
                    },
                    cancellationToken);

                if (recordResult.Success && recordResult.ResultObject != null)
                {
                    // RecordPaymentAsync already cached/cleared the idempotency marker
                    hasProcessingMarker = false;
                    // Attach the PaymentResult to the Payment so controller can access VaultedMethodDetails
                    recordResult.ResultObject.PaymentResult = paymentResult;
                }

                return recordResult;
            }

            if (paymentResult.Status == PaymentResultStatus.Pending)
            {
                logger.LogInformation(
                    "Payment is pending external confirmation for invoice {InvoiceId} via {Provider}. Skipping payment recording until confirmed. TransactionId: {TransactionId}",
                    request.InvoiceId, request.ProviderAlias, paymentResult.TransactionId);

                result.ResultObject = paymentFactory.CreateNonPersistedResultCarrier(
                    request.InvoiceId,
                    request.ProviderAlias,
                    paymentResult);
                result.AddSuccessMessage("Payment is pending confirmation. Payment will be recorded when confirmed.");
                return result;
            }

            result.AddErrorMessage(
                paymentResult.ErrorMessage ??
                $"Payment requires additional action or did not complete (status: {paymentResult.Status}).");
            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to process payment for invoice {InvoiceId} via {Provider}", request.InvoiceId, request.ProviderAlias);

            result.AddErrorMessage($"Payment processing failed: {ex.Message}");
            return result;
        }
        finally
        {
            if (hasProcessingMarker && !string.IsNullOrEmpty(request.IdempotencyKey))
            {
                idempotencyService.ClearProcessingMarker(request.IdempotencyKey);
            }

            invoiceLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment>> RecordPaymentAsync(
        RecordPaymentParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Payment>();
        Payment? createdPayment = null;

        if (parameters.Amount < 0)
        {
            result.AddErrorMessage("Payment amount cannot be negative.");
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            var invoice = await db.Invoices
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken);
            if (invoice == null)
            {
                result.AddErrorMessage("Invoice not found.");
                return false;
            }

            if (invoice.IsDeleted || invoice.IsCancelled)
            {
                logger.LogWarning(
                    "Refusing to record payment {TransactionId} against {State} invoice {InvoiceId}.",
                    parameters.TransactionId,
                    invoice.IsDeleted ? "deleted" : "cancelled",
                    parameters.InvoiceId);
                result.AddErrorMessage("Cannot record payment for a cancelled or deleted invoice.");
                return false;
            }

            // Fail closed if provider/webhook reported a currency that does not match the invoice currency
            if (!string.IsNullOrWhiteSpace(parameters.CurrencyCode) &&
                !string.Equals(parameters.CurrencyCode.Trim(), invoice.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogCritical(
                    "Currency mismatch recording payment {TransactionId} for invoice {InvoiceId}: provider reported {ReportedCurrency}, invoice expects {InvoiceCurrency}.",
                    parameters.TransactionId,
                    parameters.InvoiceId,
                    parameters.CurrencyCode.Trim().ToUpperInvariant(),
                    invoice.CurrencyCode);
                result.AddErrorMessage(
                    $"Payment currency ({parameters.CurrencyCode.Trim().ToUpperInvariant()}) does not match invoice currency ({invoice.CurrencyCode}).");
                return false;
            }

            var roundedPaymentAmount = _currencyService.Round(parameters.Amount, invoice.CurrencyCode);
            if (parameters.Amount > 0m && roundedPaymentAmount <= 0m)
            {
                result.AddErrorMessage($"Payment amount rounds to zero for currency {invoice.CurrencyCode}.");
                return false;
            }

            // Check for duplicate webhook event ID
            if (!string.IsNullOrEmpty(parameters.WebhookEventId))
            {
                var existingByWebhook = await db.Payments
                    .FirstOrDefaultAsync(p => p.WebhookEventId == parameters.WebhookEventId, cancellationToken);
                if (existingByWebhook != null)
                {
                    if (existingByWebhook.InvoiceId != parameters.InvoiceId)
                    {
                        logger.LogWarning(
                            "Webhook event {WebhookEventId} is already associated with invoice {ExistingInvoiceId}; rejecting payment recording for invoice {RequestedInvoiceId}.",
                            parameters.WebhookEventId, existingByWebhook.InvoiceId, parameters.InvoiceId);
                        result.ResultObject = null;
                        result.AddErrorMessage("Payment identifier is already associated with a different invoice.");
                        return false;
                    }

                    logger.LogWarning(
                        "Duplicate webhook event {WebhookEventId} for invoice {InvoiceId}. Ignoring.",
                        parameters.WebhookEventId, parameters.InvoiceId);

                    result.ResultObject = existingByWebhook;
                    result.AddWarningMessage("Payment already recorded for this webhook event.");
                    return true;
                }
            }

            // Check for duplicate idempotency key
            if (!string.IsNullOrEmpty(parameters.IdempotencyKey))
            {
                var existingByIdempotency = await db.Payments
                    .FirstOrDefaultAsync(p => p.IdempotencyKey == parameters.IdempotencyKey, cancellationToken);
                if (existingByIdempotency != null)
                {
                    if (existingByIdempotency.InvoiceId != parameters.InvoiceId)
                    {
                        logger.LogWarning(
                            "Idempotency key {IdempotencyKey} is already associated with invoice {ExistingInvoiceId}; rejecting payment recording for invoice {RequestedInvoiceId}.",
                            parameters.IdempotencyKey, existingByIdempotency.InvoiceId, parameters.InvoiceId);
                        result.ResultObject = null;
                        result.AddErrorMessage("Payment identifier is already associated with a different invoice.");
                        return false;
                    }

                    logger.LogWarning(
                        "Duplicate idempotency key {IdempotencyKey} for invoice {InvoiceId}. Ignoring.",
                        parameters.IdempotencyKey, parameters.InvoiceId);

                    result.ResultObject = existingByIdempotency;
                    result.AddWarningMessage("Payment already recorded for this idempotency key.");
                    return true;
                }
            }

            // Check for duplicate transaction ID (single query to avoid race condition)
            var existingPayment = await db.Payments
                .FirstOrDefaultAsync(p => p.TransactionId == parameters.TransactionId, cancellationToken);
            if (existingPayment != null)
            {
                if (existingPayment.InvoiceId != parameters.InvoiceId)
                {
                    logger.LogWarning(
                        "Transaction {TransactionId} is already associated with invoice {ExistingInvoiceId}; rejecting payment recording for invoice {RequestedInvoiceId}.",
                        parameters.TransactionId, existingPayment.InvoiceId, parameters.InvoiceId);
                    result.ResultObject = null;
                    result.AddErrorMessage("Payment identifier is already associated with a different invoice.");
                    return false;
                }

                // Backfill missing settlement or risk data (e.g., webhook arriving after sync capture)
                var updated = BackfillSettlementAndRisk(existingPayment, parameters);
                if (updated)
                {
                    await db.SaveChangesAsync(cancellationToken);
                    logger.LogInformation(
                        "Backfilled settlement/risk details on existing payment {PaymentId} ({TransactionId}) for invoice {InvoiceId}.",
                        existingPayment.Id, parameters.TransactionId, parameters.InvoiceId);
                }
                else
                {
                    logger.LogWarning(
                        "Duplicate payment transaction {TransactionId} for invoice {InvoiceId}. Ignoring.",
                        parameters.TransactionId, parameters.InvoiceId);
                }

                // Return existing payment as success (idempotent)
                result.ResultObject = existingPayment;
                result.AddWarningMessage("Payment already recorded for this transaction.");
                return true;
            }

            var payment = paymentFactory.CreatePayment(
                invoiceId: parameters.InvoiceId,
                amount: roundedPaymentAmount,
                currencyCode: invoice.CurrencyCode,
                storeCurrencyCode: invoice.StoreCurrencyCode,
                pricingExchangeRate: invoice.PricingExchangeRate,
                providerAlias: parameters.ProviderAlias,
                transactionId: parameters.TransactionId,
                description: parameters.Description,
                fraudResponse: parameters.FraudResponse,
                settlementCurrencyCode: parameters.SettlementCurrencyCode,
                settlementExchangeRate: parameters.SettlementExchangeRate,
                settlementAmount: parameters.SettlementAmount,
                settlementExchangeRateSource: parameters.SettlementExchangeRateSource,
                riskScore: parameters.RiskScore,
                riskScoreSource: parameters.RiskScoreSource,
                methodDisplayName: parameters.MethodDisplayName);

            payment.IdempotencyKey = parameters.IdempotencyKey;
            payment.WebhookEventId = parameters.WebhookEventId;

            // Publish "Before" notification - handlers can cancel or modify
            var creatingNotification = new PaymentCreatingNotification(payment);
            if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
            {
                result.AddErrorMessage(creatingNotification.CancelReason ?? "Payment creation cancelled");
                return false;
            }

            db.Payments.Add(payment);

            try
            {
                await db.SaveChangesAsync(cancellationToken);

                result.ResultObject = payment;
                createdPayment = payment;
                logger.LogInformation(
                    "Payment recorded: {PaymentId} for invoice {InvoiceId}, amount {Amount}, transaction {TransactionId}",
                    payment.Id, parameters.InvoiceId, parameters.Amount, parameters.TransactionId);
            }
            catch (DbUpdateException) when (!string.IsNullOrEmpty(parameters.TransactionId) ||
                                            !string.IsNullOrEmpty(parameters.IdempotencyKey) ||
                                            !string.IsNullOrEmpty(parameters.WebhookEventId))
            {
                // Unique constraint violation - concurrent insert detected
                // Fetch the existing payment and return it (idempotent behavior)
                db.ChangeTracker.Clear();
                Payment? concurrentPayment = null;

                if (!string.IsNullOrEmpty(parameters.TransactionId))
                {
                    concurrentPayment = await db.Payments
                        .FirstOrDefaultAsync(p => p.TransactionId == parameters.TransactionId, cancellationToken);
                }

                if (concurrentPayment == null && !string.IsNullOrEmpty(parameters.IdempotencyKey))
                {
                    concurrentPayment = await db.Payments
                        .FirstOrDefaultAsync(p => p.IdempotencyKey == parameters.IdempotencyKey, cancellationToken);
                }

                if (concurrentPayment == null && !string.IsNullOrEmpty(parameters.WebhookEventId))
                {
                    concurrentPayment = await db.Payments
                        .FirstOrDefaultAsync(p => p.WebhookEventId == parameters.WebhookEventId, cancellationToken);
                }

                if (concurrentPayment != null)
                {
                    if (concurrentPayment.InvoiceId != parameters.InvoiceId)
                    {
                        logger.LogWarning(
                            "Concurrent duplicate payment identifier detected for invoice {RequestedInvoiceId}, but existing payment {PaymentId} belongs to invoice {ExistingInvoiceId}.",
                            parameters.InvoiceId, concurrentPayment.Id, concurrentPayment.InvoiceId);
                        result.ResultObject = null;
                        result.AddErrorMessage("Payment identifier is already associated with a different invoice.");
                        return false;
                    }

                    logger.LogWarning(
                        "Concurrent duplicate payment detected for invoice {InvoiceId}. Returning existing payment.",
                        parameters.InvoiceId);

                    result.ResultObject = concurrentPayment;
                    result.AddWarningMessage("Payment already recorded.");
                }
                else
                {
                    // DbUpdateException for another reason - rethrow
                    throw;
                }
            }

            return true;
        });
        scope.Complete();

        // Publish notification AFTER scope completion to avoid nested scope issues
        if (createdPayment != null)
        {
            await notificationPublisher.PublishAsync(new PaymentCreatedNotification(createdPayment), cancellationToken);
        }

        // Clear in-flight idempotency marker only after the payment is durably recorded.
        if (!string.IsNullOrEmpty(parameters.IdempotencyKey) && result.Success && result.ResultObject != null)
        {
            idempotencyService.CachePaymentResult(
                parameters.IdempotencyKey,
                new PaymentResult
                {
                    Success = result.ResultObject.PaymentSuccess,
                    InvoiceId = result.ResultObject.InvoiceId
                });
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment>> ProcessRefundAsync(
        ProcessRefundParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var paymentId = parameters.PaymentId;
        var amount = parameters.Amount;
        var reason = parameters.Reason;
        var idempotencyKey = parameters.IdempotencyKey;

        var result = new CrudResult<Payment>();

        // Check idempotency if key provided
        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            if (await TryHandleExistingRefundIdempotencyAsync(idempotencyKey, paymentId, expectedInvoiceId: null, result, cancellationToken))
            {
                return result;
            }
        }

        // Validate refund reason (required business rule)
        if (string.IsNullOrWhiteSpace(reason))
        {
            result.AddErrorMessage("Refund reason is required.");
            return result;
        }

        // Resolve effective store currency BEFORE acquiring locks or opening DB scopes.
        var effectiveStoreCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        // Serialize concurrent refunds against the same original payment so refundableAmount cannot race
        var refundLock = GetRefundLock(paymentId);
        await refundLock.WaitAsync(cancellationToken);

        Payment? originalPayment = null;
        var hasProcessingMarker = false;
        try
        {
            // Re-check idempotency and acquire in-flight marker inside the payment lock
            if (!string.IsNullOrEmpty(idempotencyKey))
            {
                if (await TryHandleExistingRefundIdempotencyAsync(idempotencyKey, paymentId, expectedInvoiceId: null, result, cancellationToken))
                {
                    return result;
                }

                if (!await idempotencyService.TryMarkAsProcessingAsync(idempotencyKey, cancellationToken))
                {
                    result.AddErrorMessage("Refund is already being processed. Please wait.");
                    return result;
                }

                hasProcessingMarker = true;
            }

            // Load the original payment in a short-lived read scope (closed BEFORE notifications & external HTTP calls)
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                originalPayment = await readScope.ExecuteWithContextAsync(async db =>
                    await db.Payments
                        .AsNoTracking()
                        .Include(p => p.Refunds)
                        .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken));
                readScope.Complete();
            }

            if (originalPayment == null)
            {
                result.AddErrorMessage($"Payment '{paymentId}' not found.");
                return result;
            }

            if (originalPayment.PaymentType != PaymentType.Payment)
            {
                result.AddErrorMessage("Cannot refund a refund payment.");
                return result;
            }

            if (!originalPayment.PaymentSuccess)
            {
                result.AddErrorMessage("Cannot refund an unsuccessful payment.");
                return result;
            }

            // Calculate refundable amount using currency-aware rounding
            var paymentCurrency = string.IsNullOrWhiteSpace(originalPayment.CurrencyCode)
                ? effectiveStoreCurrency
                : originalPayment.CurrencyCode;
            var existingRefunds = _currencyService.Round(
                originalPayment.Refunds?.Where(r => r.PaymentSuccess).Sum(r => Math.Abs(r.Amount)) ?? 0m,
                paymentCurrency);
            var refundableAmount = _currencyService.Round(originalPayment.Amount - existingRefunds, paymentCurrency);
            var refundAmount = _currencyService.Round(amount ?? refundableAmount, paymentCurrency);

            if (refundAmount <= 0)
            {
                result.AddErrorMessage("Refund amount must be greater than zero.");
                return result;
            }

            if (refundAmount > refundableAmount)
            {
                result.AddErrorMessage(
                    $"Refund amount ({_currencyService.FormatAmount(refundAmount, paymentCurrency)}) exceeds refundable amount ({_currencyService.FormatAmount(refundableAmount, paymentCurrency)}).");
                return result;
            }

            // Get the provider to process the refund
            if (string.IsNullOrEmpty(originalPayment.PaymentProviderAlias))
            {
                result.AddErrorMessage("Payment has no provider alias. Use RecordManualRefundAsync instead.");
                return result;
            }

            // Publish "Before" notification - handlers can cancel (outside DB scope)
            var refundingNotification = new PaymentRefundingNotification(originalPayment, refundAmount, reason);
            if (await notificationPublisher.PublishCancelableAsync(refundingNotification, cancellationToken))
            {
                result.AddErrorMessage(refundingNotification.CancelReason ?? "Refund cancelled");
                return result;
            }

            var registeredProvider = await providerManager.GetProviderAsync(
                originalPayment.PaymentProviderAlias,
                requireEnabled: false, // Allow refunds even if provider is disabled
                cancellationToken);

            if (registeredProvider == null)
            {
                result.AddErrorMessage($"Payment provider '{originalPayment.PaymentProviderAlias}' not found.");
                return result;
            }

            if (!registeredProvider.Metadata.SupportsRefunds)
            {
                result.AddErrorMessage($"Provider '{originalPayment.PaymentProviderAlias}' does not support refunds.");
                return result;
            }

            if (refundAmount < refundableAmount && !registeredProvider.Metadata.SupportsPartialRefunds)
            {
                result.AddErrorMessage($"Provider '{originalPayment.PaymentProviderAlias}' does not support partial refunds.");
                return result;
            }

            var isPartialRefund = refundAmount < originalPayment.Amount || existingRefunds > 0;

            // Process refund with provider outside any DB scope
            var refundRequest = new RefundRequest
            {
                PaymentId = paymentId,
                TransactionId = originalPayment.TransactionId!,
                Amount = refundAmount,
                CurrencyCode = originalPayment.CurrencyCode,
                OriginalAmount = originalPayment.Amount,
                IsPartialRefund = isPartialRefund,
                Reason = reason,
                IdempotencyKey = idempotencyKey
            };

            RefundResult refundResult;
            try
            {
                refundResult = await registeredProvider.Provider.RefundPaymentAsync(refundRequest, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to process refund for payment {PaymentId}", paymentId);
                result.AddErrorMessage($"Refund processing failed: {ex.Message}");
                return result;
            }

            if (!refundResult.Success)
            {
                if (!string.IsNullOrEmpty(idempotencyKey))
                {
                    idempotencyService.CacheRefundResult(idempotencyKey, refundResult);
                    hasProcessingMarker = false;
                }

                result.AddErrorMessage($"Provider refund failed: {refundResult.ErrorMessage}");
                return result;
            }

            // Record the refund payment in a short write scope
            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                await writeScope.ExecuteWithContextAsync<bool>(async db =>
                {
                    var invoice = await db.Invoices
                        .AsNoTracking()
                        .FirstOrDefaultAsync(i => i.Id == originalPayment.InvoiceId, cancellationToken);

                    var invoiceCurrency = !string.IsNullOrWhiteSpace(originalPayment.CurrencyCode)
                        ? originalPayment.CurrencyCode
                        : (invoice?.CurrencyCode ?? effectiveStoreCurrency);
                    var storeCurrency = invoice?.StoreCurrencyCode ?? effectiveStoreCurrency;
                    var recordedRefundAmount = refundResult.AmountRefunded.HasValue && refundResult.AmountRefunded.Value > 0m
                        ? _currencyService.Round(refundResult.AmountRefunded.Value, invoiceCurrency)
                        : refundAmount;

                    var refundPayment = paymentFactory.CreateRefund(
                        originalPayment: originalPayment,
                        refundAmount: recordedRefundAmount,
                        reason: reason,
                        transactionId: refundResult.RefundTransactionId!,
                        currencyCode: invoiceCurrency,
                        storeCurrencyCode: storeCurrency,
                        pricingExchangeRate: invoice?.PricingExchangeRate,
                        isPartialRefund: isPartialRefund);

                    refundPayment.IdempotencyKey = idempotencyKey;

                    db.Payments.Add(refundPayment);
                    await db.SaveChangesAsync(cancellationToken);

                    result.ResultObject = refundPayment;
                    logger.LogInformation(
                        "Refund recorded: {RefundId} for payment {PaymentId}, amount {Amount}, reason: {Reason}",
                        refundPayment.Id, paymentId, refundAmount, reason);

                    return true;
                });
                writeScope.Complete();
            }

            // Clear the idempotency marker only AFTER durable persistence + scope.Complete()
            if (!string.IsNullOrEmpty(idempotencyKey))
            {
                idempotencyService.CacheRefundResult(idempotencyKey, refundResult);
                hasProcessingMarker = false;
            }
        }
        finally
        {
            if (hasProcessingMarker)
            {
                ClearRefundIdempotencyMarker(idempotencyKey);
            }

            refundLock.Release();
        }

        // Publish "After" notification outside lock and scope
        if (result.ResultObject != null && originalPayment != null)
        {
            await notificationPublisher.PublishAsync(
                new PaymentRefundedNotification(originalPayment, result.ResultObject),
                cancellationToken);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Dtos.RefundPreviewDto>> PreviewRefundAsync(
        PreviewRefundParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Dtos.RefundPreviewDto>();

        // Load the original payment in a short-lived read scope
        Payment? originalPayment;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            originalPayment = await scope.ExecuteWithContextAsync(async db =>
                await db.Payments
                    .AsNoTracking()
                    .Include(p => p.Refunds)
                    .FirstOrDefaultAsync(p => p.Id == parameters.PaymentId, cancellationToken));
            scope.Complete();
        }

        if (originalPayment == null)
        {
            result.AddErrorMessage($"Payment '{parameters.PaymentId}' not found.");
            return result;
        }

        if (originalPayment.PaymentType != PaymentType.Payment)
        {
            result.AddErrorMessage("Cannot refund a refund payment.");
            return result;
        }

        if (!originalPayment.PaymentSuccess)
        {
            result.AddErrorMessage("Cannot refund an unsuccessful payment.");
            return result;
        }

        // Calculate refundable amount
        var existingRefunds = originalPayment.Refunds?.Where(r => r.PaymentSuccess).Sum(r => Math.Abs(r.Amount)) ?? 0;
        var refundableAmount = originalPayment.Amount - existingRefunds;

        // Calculate requested amount based on percentage or direct amount
        decimal requestedAmount;
        if (parameters.Percentage.HasValue)
        {
            // Percentage takes precedence
            var percentage = Math.Clamp(parameters.Percentage.Value, 0, 100);
            requestedAmount = refundableAmount * (percentage / 100m);
        }
        else if (parameters.Amount.HasValue)
        {
            requestedAmount = parameters.Amount.Value;
        }
        else
        {
            // Default to full refund
            requestedAmount = refundableAmount;
        }

        // Round using currency service
        requestedAmount = _currencyService.Round(requestedAmount, originalPayment.CurrencyCode);
        refundableAmount = _currencyService.Round(refundableAmount, originalPayment.CurrencyCode);

        // Validate requested amount doesn't exceed refundable
        if (requestedAmount > refundableAmount)
        {
            requestedAmount = refundableAmount;
        }

        // Check provider capabilities
        var supportsRefund = false;
        var supportsPartialRefund = false;

        if (!string.IsNullOrEmpty(originalPayment.PaymentProviderAlias))
        {
            var registeredProvider = await providerManager.GetProviderAsync(
                originalPayment.PaymentProviderAlias,
                requireEnabled: false,
                cancellationToken);

            if (registeredProvider != null)
            {
                supportsRefund = registeredProvider.Metadata.SupportsRefunds;
                supportsPartialRefund = registeredProvider.Metadata.SupportsPartialRefunds;
            }
        }

        result.ResultObject = new Dtos.RefundPreviewDto
        {
            PaymentId = originalPayment.Id,
            RefundableAmount = refundableAmount,
            RequestedAmount = requestedAmount,
            CurrencyCode = originalPayment.CurrencyCode,
            SupportsRefund = supportsRefund,
            SupportsPartialRefund = supportsPartialRefund,
            ProviderAlias = originalPayment.PaymentProviderAlias,
            FormattedRefundableAmount = _currencyService.FormatAmount(refundableAmount, originalPayment.CurrencyCode),
            FormattedRequestedAmount = _currencyService.FormatAmount(requestedAmount, originalPayment.CurrencyCode)
        };

        return result;
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Payment>> GetPaymentsForInvoiceAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        return await QueryPaymentsAsync(
            query => query
                .Where(p => p.InvoiceId == invoiceId)
                .OrderBy(p => p.DateCreated),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Payment?> GetPaymentAsync(
        Guid paymentId,
        CancellationToken cancellationToken = default)
    {
        return await QuerySinglePaymentAsync(
            query => query.Where(p => p.Id == paymentId),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Payment?> GetPaymentByTransactionIdAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return null;
        }

        return await QuerySinglePaymentAsync(
            query => query.Where(p => p.TransactionId == transactionId),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InvoicePaymentStatus> GetInvoicePaymentStatusAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var statusInfo = await scope.ExecuteWithContextAsync(async db =>
        {
            var invoice = await db.Invoices
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);

            if (invoice == null)
            {
                return (Found: false, InvoiceTotal: 0m, CurrencyCode: string.Empty, Payments: (List<Payment>)[]);
            }

            var payments = await db.Payments
                .AsNoTracking()
                .Where(p => p.InvoiceId == invoiceId && p.PaymentSuccess)
                .ToListAsync(cancellationToken);

            return (Found: true, InvoiceTotal: invoice.Total, CurrencyCode: invoice.CurrencyCode, Payments: payments);
        });
        scope.Complete();

        if (!statusInfo.Found)
        {
            return InvoicePaymentStatus.Unpaid;
        }

        var details = CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = statusInfo.Payments,
            InvoiceTotal = statusInfo.InvoiceTotal,
            CurrencyCode = statusInfo.CurrencyCode
        });
        return details.Status;
    }

    /// <inheritdoc />
    public PaymentStatusDetails CalculatePaymentStatus(CalculatePaymentStatusParameters parameters)
    {
        var paymentList = parameters.Payments.ToList();
        var invoiceTotal = parameters.InvoiceTotal;
        var currencyCode = parameters.CurrencyCode;
        var invoiceTotalInStoreCurrency = parameters.InvoiceTotalInStoreCurrency;
        var storeCurrencyCode = parameters.StoreCurrencyCode;

        // Calculate totals in invoice currency - only count successful payments
        var totalPaid = paymentList
            .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment)
            .Sum(p => p.Amount);

        var totalRefunded = paymentList
            .Where(p => p.PaymentSuccess &&
                  (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund))
            .Sum(p => Math.Abs((decimal)p.Amount));

        // Round to avoid floating-point precision issues using currency-aware rounding
        totalPaid = _currencyService.Round(totalPaid, currencyCode);
        totalRefunded = _currencyService.Round(totalRefunded, currencyCode);
        invoiceTotal = _currencyService.Round(invoiceTotal, currencyCode);

        var netPayment = totalPaid - totalRefunded;
        var balanceDue = Math.Max(0m, invoiceTotal - netPayment);
        var creditDue = _currencyService.Round(Math.Max(0m, netPayment - invoiceTotal), currencyCode);

        // Calculate store currency totals if store currency is provided
        decimal? storeTotalPaid = null;
        decimal? storeTotalRefunded = null;
        decimal? storeNetPayment = null;
        decimal? storeBalanceDue = null;
        decimal? storeCreditDue = null;

        if (!string.IsNullOrEmpty(storeCurrencyCode))
        {
            var isSameCurrency = string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase);
            var hasStoreInvoiceTotal = isSameCurrency || invoiceTotalInStoreCurrency.HasValue;

            if (hasStoreInvoiceTotal)
            {
                var storeInvoiceTotal = _currencyService.Round(
                    isSameCurrency ? (invoiceTotalInStoreCurrency ?? invoiceTotal) : invoiceTotalInStoreCurrency!.Value,
                    storeCurrencyCode);

                decimal? ResolvePaymentStoreAmount(Payment p)
                {
                    if (p.AmountInStoreCurrency.HasValue)
                    {
                        return p.AmountInStoreCurrency.Value;
                    }

                    if (isSameCurrency || string.Equals(p.CurrencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
                    {
                        return p.Amount;
                    }

                    if (invoiceTotal > 0m && invoiceTotalInStoreCurrency.HasValue)
                    {
                        return _currencyService.Round(
                            p.Amount * (invoiceTotalInStoreCurrency.Value / invoiceTotal),
                            storeCurrencyCode);
                    }

                    return null;
                }

                var paidStoreAmounts = paymentList
                    .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment)
                    .Select(ResolvePaymentStoreAmount)
                    .ToList();

                var refundedStoreAmounts = paymentList
                    .Where(p => p.PaymentSuccess &&
                          (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund))
                    .Select(ResolvePaymentStoreAmount)
                    .ToList();

                if (paidStoreAmounts.All(a => a.HasValue) && refundedStoreAmounts.All(a => a.HasValue))
                {
                    storeTotalPaid = _currencyService.Round(paidStoreAmounts.Sum(a => a!.Value), storeCurrencyCode);
                    storeTotalRefunded = _currencyService.Round(refundedStoreAmounts.Sum(a => Math.Abs(a!.Value)), storeCurrencyCode);
                    storeNetPayment = storeTotalPaid - storeTotalRefunded;
                    storeBalanceDue = Math.Max(0m, storeInvoiceTotal - storeNetPayment.Value);
                    storeCreditDue = _currencyService.Round(Math.Max(0m, storeNetPayment.Value - storeInvoiceTotal), storeCurrencyCode);
                }
            }
        }

        // Determine status (based on invoice currency, not store currency)
        InvoicePaymentStatus status;
        if (totalRefunded > 0 && netPayment <= 0)
        {
            status = InvoicePaymentStatus.Refunded;
        }
        else if (totalRefunded > 0 && netPayment < totalPaid)
        {
            status = InvoicePaymentStatus.PartiallyRefunded;
        }
        else if (netPayment >= invoiceTotal)
        {
            status = InvoicePaymentStatus.Paid;
        }
        else if (netPayment > 0)
        {
            status = InvoicePaymentStatus.PartiallyPaid;
        }
        else
        {
            status = InvoicePaymentStatus.Unpaid;
        }

        // Find max risk score
        var maxRiskPayment = paymentList
            .Where(p => p.RiskScore.HasValue)
            .OrderByDescending(p => p.RiskScore)
            .FirstOrDefault();

        return new PaymentStatusDetails
        {
            Status = status,
            StatusDisplay = PaymentStatusDetails.GetStatusDisplay(status),
            TotalPaid = totalPaid,
            TotalRefunded = totalRefunded,
            NetPayment = netPayment,
            BalanceDue = balanceDue,
            CreditDue = creditDue,
            TotalPaidInStoreCurrency = storeTotalPaid,
            TotalRefundedInStoreCurrency = storeTotalRefunded,
            NetPaymentInStoreCurrency = storeNetPayment,
            BalanceDueInStoreCurrency = storeBalanceDue,
            CreditDueInStoreCurrency = storeCreditDue,
            MaxRiskScore = maxRiskPayment?.RiskScore,
            MaxRiskScoreSource = maxRiskPayment?.RiskScoreSource,
            RiskLevel = PaymentStatusDetails.GetRiskLevel(maxRiskPayment?.RiskScore)
        };
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment>> RecordManualPaymentAsync(
        RecordManualPaymentParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Payment>();
        Payment? createdPayment = null;

        if (parameters.Amount <= 0)
        {
            result.AddErrorMessage("Payment amount must be greater than zero.");
            return result;
        }

        if (!string.IsNullOrWhiteSpace(parameters.IdempotencyKey))
        {
            var existingByKey = await GetAnyPaymentByIdempotencyKeyAsync(
                parameters.IdempotencyKey,
                cancellationToken);
            if (existingByKey != null)
            {
                if (existingByKey.InvoiceId != parameters.InvoiceId || existingByKey.PaymentType != PaymentType.Payment)
                {
                    logger.LogWarning(
                        "Manual payment idempotency key {Key} is already associated with invoice {ExistingInvoiceId} ({PaymentType}); rejecting for invoice {RequestedInvoiceId}.",
                        parameters.IdempotencyKey, existingByKey.InvoiceId, existingByKey.PaymentType, parameters.InvoiceId);
                    result.AddErrorMessage("Idempotency key has already been used for a different invoice.");
                    return result;
                }

                result.ResultObject = existingByKey;
                return result;
            }
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            var invoice = await db.Invoices
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken);
            if (invoice == null)
            {
                result.AddErrorMessage("Invoice not found.");
                return false;
            }

            if (invoice.IsDeleted || invoice.IsCancelled)
            {
                logger.LogWarning(
                    "Refusing to record manual payment against {State} invoice {InvoiceId}.",
                    invoice.IsDeleted ? "deleted" : "cancelled",
                    parameters.InvoiceId);
                result.AddErrorMessage("Cannot record payment for a cancelled or deleted invoice.");
                return false;
            }

            var roundedManualAmount = _currencyService.Round(parameters.Amount, invoice.CurrencyCode);
            if (roundedManualAmount <= 0m)
            {
                result.AddErrorMessage("Payment amount must be greater than zero.");
                return false;
            }

            var normalizedMethod = PaymentFactory.NormalizeManualPaymentMethod(parameters.PaymentMethod);
            var trimmedRef = parameters.Reference?.Trim();
            var trimmedDesc = parameters.Description?.Trim();
            var combinedDescription = (trimmedRef, trimmedDesc) switch
            {
                ({ Length: > 0 }, { Length: > 0 }) => $"Ref: {trimmedRef} - {trimmedDesc}",
                ({ Length: > 0 }, _) => $"{normalizedMethod} - Ref: {trimmedRef}",
                (_, { Length: > 0 }) => trimmedDesc,
                _ => null
            };

            var payment = paymentFactory.CreateManualPayment(
                invoiceId: parameters.InvoiceId,
                amount: roundedManualAmount,
                currencyCode: invoice.CurrencyCode,
                storeCurrencyCode: invoice.StoreCurrencyCode,
                pricingExchangeRate: invoice.PricingExchangeRate,
                paymentMethod: normalizedMethod,
                description: combinedDescription);

            if (!string.IsNullOrWhiteSpace(parameters.IdempotencyKey))
            {
                payment.IdempotencyKey = parameters.IdempotencyKey;
            }

            if (parameters.DateReceived.HasValue)
            {
                payment.DateCreated = ResolvePaymentReceivedTimestamp(parameters.DateReceived.Value);
            }

            // Publish "Before" notification - handlers can cancel or modify
            var creatingNotification = new PaymentCreatingNotification(payment);
            if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
            {
                result.AddErrorMessage(creatingNotification.CancelReason ?? "Payment creation cancelled");
                return false;
            }

            db.Payments.Add(payment);
            await db.SaveChangesAsync(cancellationToken);

            result.ResultObject = payment;
            createdPayment = payment;
            logger.LogInformation(
                "Manual payment recorded: {PaymentId} for invoice {InvoiceId}, amount {Amount}, method: {Method}",
                payment.Id, parameters.InvoiceId, parameters.Amount, parameters.PaymentMethod);

            return true;
        });
        scope.Complete();

        // Publish notification AFTER scope completion to avoid nested scope issues
        if (createdPayment != null)
        {
            await notificationPublisher.PublishAsync(new PaymentCreatedNotification(createdPayment), cancellationToken);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment>> RecordManualRefundAsync(
        RecordManualRefundParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var paymentId = parameters.PaymentId;
        var amount = parameters.Amount;
        var reason = parameters.Reason;

        var result = new CrudResult<Payment>();

        if (amount <= 0)
        {
            result.AddErrorMessage("Refund amount must be greater than zero.");
            return result;
        }

        // Validate refund reason (required business rule)
        if (string.IsNullOrWhiteSpace(reason))
        {
            result.AddErrorMessage("Refund reason is required.");
            return result;
        }

        // Resolve effective store currency BEFORE acquiring locks or opening DB scopes.
        var effectiveStoreCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        Payment? originalPayment = null;
        var refundLock = GetRefundLock(paymentId);
        await refundLock.WaitAsync(cancellationToken);
        try
        {
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                originalPayment = await readScope.ExecuteWithContextAsync(async db =>
                    await db.Payments
                        .AsNoTracking()
                        .Include(p => p.Refunds)
                        .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken));
                readScope.Complete();
            }

            if (!string.IsNullOrWhiteSpace(parameters.IdempotencyKey))
            {
                var existingByKey = await GetAnyPaymentByIdempotencyKeyAsync(
                    parameters.IdempotencyKey,
                    cancellationToken);
                if (existingByKey != null)
                {
                    var isMatchingRefund =
                        (existingByKey.PaymentType == PaymentType.Refund || existingByKey.PaymentType == PaymentType.PartialRefund) &&
                        existingByKey.ParentPaymentId == paymentId &&
                        (originalPayment == null || existingByKey.InvoiceId == originalPayment.InvoiceId);

                    if (!isMatchingRefund)
                    {
                        logger.LogWarning(
                            "Manual refund idempotency key {Key} is already associated with payment {ExistingParentPaymentId} / invoice {ExistingInvoiceId}; rejecting for payment {RequestedPaymentId}.",
                            parameters.IdempotencyKey, existingByKey.ParentPaymentId, existingByKey.InvoiceId, paymentId);
                        result.AddErrorMessage("Idempotency key has already been used for a different payment or invoice.");
                        return result;
                    }

                    result.ResultObject = existingByKey;
                    return result;
                }
            }

            if (originalPayment == null)
            {
                result.AddErrorMessage($"Payment '{paymentId}' not found.");
                return result;
            }

            if (originalPayment.PaymentType != PaymentType.Payment)
            {
                result.AddErrorMessage("Cannot refund a refund payment.");
                return result;
            }

            if (!originalPayment.PaymentSuccess)
            {
                result.AddErrorMessage("Cannot refund an unsuccessful payment.");
                return result;
            }

            // Calculate refundable amount using currency-aware rounding
            var paymentCurrency = string.IsNullOrWhiteSpace(originalPayment.CurrencyCode)
                ? effectiveStoreCurrency
                : originalPayment.CurrencyCode;
            var roundedAmount = _currencyService.Round(amount, paymentCurrency);
            if (roundedAmount <= 0m)
            {
                result.AddErrorMessage("Refund amount must be greater than zero.");
                return result;
            }

            var existingRefunds = _currencyService.Round(
                originalPayment.Refunds?.Where(r => r.PaymentSuccess).Sum(r => Math.Abs(r.Amount)) ?? 0m,
                paymentCurrency);
            var refundableAmount = _currencyService.Round(originalPayment.Amount - existingRefunds, paymentCurrency);

            if (roundedAmount > refundableAmount)
            {
                result.AddErrorMessage(
                    $"Refund amount ({_currencyService.FormatAmount(roundedAmount, paymentCurrency)}) exceeds refundable amount ({_currencyService.FormatAmount(refundableAmount, paymentCurrency)}).");
                return result;
            }

            // Publish "Before" notification - handlers can cancel (outside DB scope)
            var refundingNotification = new PaymentRefundingNotification(originalPayment, roundedAmount, reason);
            if (await notificationPublisher.PublishCancelableAsync(refundingNotification, cancellationToken))
            {
                result.AddErrorMessage(refundingNotification.CancelReason ?? "Refund cancelled");
                return result;
            }

            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                await writeScope.ExecuteWithContextAsync<bool>(async db =>
                {
                    var isPartialRefund = roundedAmount < originalPayment.Amount || existingRefunds > 0;
                    var invoice = await db.Invoices
                        .AsNoTracking()
                        .FirstOrDefaultAsync(i => i.Id == originalPayment.InvoiceId, cancellationToken);

                    var invoiceCurrency = !string.IsNullOrWhiteSpace(originalPayment.CurrencyCode)
                        ? originalPayment.CurrencyCode
                        : (invoice?.CurrencyCode ?? effectiveStoreCurrency);
                    var storeCurrency = invoice?.StoreCurrencyCode ?? effectiveStoreCurrency;

                    var refundPayment = paymentFactory.CreateManualRefund(
                        originalPayment: originalPayment,
                        refundAmount: roundedAmount,
                        reason: reason,
                        currencyCode: invoiceCurrency,
                        storeCurrencyCode: storeCurrency,
                        pricingExchangeRate: invoice?.PricingExchangeRate,
                        isPartialRefund: isPartialRefund);

                    if (!string.IsNullOrWhiteSpace(parameters.IdempotencyKey))
                    {
                        refundPayment.IdempotencyKey = parameters.IdempotencyKey;
                    }

                    db.Payments.Add(refundPayment);
                    await db.SaveChangesAsync(cancellationToken);

                    result.ResultObject = refundPayment;
                    logger.LogInformation(
                        "Manual refund recorded: {RefundId} for payment {PaymentId}, amount {Amount}, reason: {Reason}",
                        refundPayment.Id, paymentId, amount, reason);

                    return true;
                });
                writeScope.Complete();
            }
        }
        finally
        {
            refundLock.Release();
        }

        // Publish "After" notification
        if (result.ResultObject != null && originalPayment != null)
        {
            await notificationPublisher.PublishAsync(
                new PaymentRefundedNotification(originalPayment, result.ResultObject),
                cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// Helper method to clear refund idempotency processing marker on early return.
    /// </summary>
    private void ClearRefundIdempotencyMarker(string? idempotencyKey)
    {
        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            idempotencyService.ClearProcessingMarker(idempotencyKey);
        }
    }

    private async Task<List<Payment>> QueryPaymentsAsync(
        Func<IQueryable<Payment>, IOrderedQueryable<Payment>> queryBuilder,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var payments = await scope.ExecuteWithContextAsync(async db =>
            await queryBuilder(
                    db.Payments
                        .AsNoTracking()
                        .Include(p => p.Refunds))
                .ToListAsync(cancellationToken));
        scope.Complete();
        return payments;
    }

    private async Task<Payment?> GetPaymentByIdempotencyKeyAsync(
        string idempotencyKey,
        CancellationToken cancellationToken,
        params PaymentType[] paymentTypes)
    {
        return await QuerySinglePaymentAsync(
            query => query.Where(p => p.IdempotencyKey == idempotencyKey && paymentTypes.Contains(p.PaymentType)),
            cancellationToken);
    }

    private async Task<Payment?> GetAnyPaymentByIdempotencyKeyAsync(
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        return await QuerySinglePaymentAsync(
            query => query.Where(p => p.IdempotencyKey == idempotencyKey),
            cancellationToken);
    }

    private async Task<Guid?> GetPaymentInvoiceIdAsync(
        Guid paymentId,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var invoiceId = await scope.ExecuteWithContextAsync(async db =>
            await db.Payments
                .AsNoTracking()
                .Where(p => p.Id == paymentId)
                .Select(p => (Guid?)p.InvoiceId)
                .FirstOrDefaultAsync(cancellationToken));
        scope.Complete();
        return invoiceId;
    }

    private async Task<bool> TryHandleExistingRefundIdempotencyAsync(
        string idempotencyKey,
        Guid paymentId,
        Guid? expectedInvoiceId,
        CrudResult<Payment> result,
        CancellationToken cancellationToken)
    {
        var cachedResult = await idempotencyService.GetCachedRefundResultAsync(idempotencyKey, cancellationToken);
        if (cachedResult != null)
        {
            var targetInvoiceId = expectedInvoiceId ?? await GetPaymentInvoiceIdAsync(paymentId, cancellationToken);

            if ((cachedResult.ParentPaymentId.HasValue && cachedResult.ParentPaymentId.Value != paymentId) ||
                (cachedResult.InvoiceId.HasValue && targetInvoiceId.HasValue && cachedResult.InvoiceId.Value != targetInvoiceId.Value))
            {
                logger.LogWarning(
                    "Refund idempotency key {Key} is already associated with payment {ExistingParentPaymentId} / invoice {ExistingInvoiceId}; rejecting refund for payment {RequestedPaymentId}.",
                    idempotencyKey, cachedResult.ParentPaymentId, cachedResult.InvoiceId, paymentId);
                result.AddErrorMessage("Idempotency key has already been used for a different payment or invoice.");
                return true;
            }

            var existingRefund = await GetPaymentByIdempotencyKeyAsync(
                idempotencyKey,
                cancellationToken,
                PaymentType.Refund,
                PaymentType.PartialRefund);

            if (existingRefund != null &&
                (existingRefund.ParentPaymentId != paymentId ||
                 (targetInvoiceId.HasValue && existingRefund.InvoiceId != targetInvoiceId.Value)))
            {
                logger.LogWarning(
                    "Refund idempotency key {Key} belongs to payment {ExistingParentPaymentId} / invoice {ExistingInvoiceId}; rejecting refund for payment {RequestedPaymentId}.",
                    idempotencyKey, existingRefund.ParentPaymentId, existingRefund.InvoiceId, paymentId);
                result.AddErrorMessage("Idempotency key has already been used for a different payment or invoice.");
                return true;
            }

            logger.LogInformation(
                "Returning cached refund result for idempotency key {Key}",
                idempotencyKey);

            if (cachedResult.Success)
            {
                result.ResultObject = existingRefund;
                result.AddSuccessMessage("Refund already processed (idempotent request).");
            }
            else
            {
                result.AddErrorMessage(cachedResult.ErrorMessage ?? "Refund previously failed.");
            }

            return true;
        }

        var existingAnyByKey = await GetAnyPaymentByIdempotencyKeyAsync(idempotencyKey, cancellationToken);
        if (existingAnyByKey != null)
        {
            var targetInvoiceId = expectedInvoiceId ?? await GetPaymentInvoiceIdAsync(paymentId, cancellationToken);
            var isMatchingRefund =
                (existingAnyByKey.PaymentType == PaymentType.Refund || existingAnyByKey.PaymentType == PaymentType.PartialRefund) &&
                existingAnyByKey.ParentPaymentId == paymentId &&
                (!targetInvoiceId.HasValue || existingAnyByKey.InvoiceId == targetInvoiceId.Value);

            if (!isMatchingRefund)
            {
                logger.LogWarning(
                    "Refund idempotency key {Key} is already associated with payment {ExistingParentPaymentId} / invoice {ExistingInvoiceId} ({PaymentType}); rejecting refund for payment {RequestedPaymentId}.",
                    idempotencyKey, existingAnyByKey.ParentPaymentId, existingAnyByKey.InvoiceId, existingAnyByKey.PaymentType, paymentId);
                result.AddErrorMessage("Idempotency key has already been used for a different payment or invoice.");
                return true;
            }

            result.ResultObject = existingAnyByKey;
            result.AddSuccessMessage("Refund already processed (idempotent request).");
            return true;
        }

        return false;
    }

    private async Task<string?> CheckInvoicePayableInsideLockAsync(
        Guid invoiceId,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var state = await scope.ExecuteWithContextAsync(async db =>
        {
            var invoice = await db.Invoices
                .AsNoTracking()
                .Where(i => i.Id == invoiceId)
                .Select(i => new { i.IsDeleted, i.IsCancelled, i.Total, i.CurrencyCode })
                .FirstOrDefaultAsync(cancellationToken);

            if (invoice == null)
            {
                return (Found: false, IsDeleted: false, IsCancelled: false, Total: 0m, CurrencyCode: string.Empty, Payments: (List<Payment>)[]);
            }

            var payments = await db.Payments
                .AsNoTracking()
                .Where(p => p.InvoiceId == invoiceId && p.PaymentSuccess)
                .ToListAsync(cancellationToken);

            return (Found: true, invoice.IsDeleted, invoice.IsCancelled, invoice.Total, invoice.CurrencyCode, Payments: payments);
        });
        scope.Complete();

        if (!state.Found)
        {
            return null;
        }

        if (state.IsDeleted || state.IsCancelled)
        {
            return "Cannot process payment for a cancelled or deleted invoice.";
        }

        var details = CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = state.Payments,
            InvoiceTotal = state.Total,
            CurrencyCode = state.CurrencyCode
        });

        if (details.Status == InvoicePaymentStatus.Refunded)
        {
            return "This invoice has been refunded and cannot accept new payments.";
        }

        if (details.Status == InvoicePaymentStatus.Paid &&
            (state.Total > 0m || state.Payments.Count > 0))
        {
            return "This invoice has already been paid.";
        }

        return null;
    }

    private async Task<Payment?> QuerySinglePaymentAsync(
        Func<IQueryable<Payment>, IQueryable<Payment>> queryBuilder,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var payment = await scope.ExecuteWithContextAsync(async db =>
            await queryBuilder(
                    db.Payments
                        .AsNoTracking()
                        .Include(p => p.Refunds))
                .FirstOrDefaultAsync(cancellationToken));
        scope.Complete();
        return payment;
    }

    /// <summary>
    /// Gets the display name for a payment method from the provider.
    /// </summary>
    /// <param name="provider">The payment provider.</param>
    /// <param name="methodAlias">The method alias (e.g., "purchaseorder", "cards").</param>
    /// <returns>The method display name, or the provider display name if method not found.</returns>
    private static string? GetMethodDisplayName(IPaymentProvider provider, string? methodAlias)
    {
        if (string.IsNullOrEmpty(methodAlias))
            return provider.Metadata.DisplayName;

        var method = provider.GetAvailablePaymentMethods()
            .FirstOrDefault(m => m.Alias == methodAlias);

        return method?.DisplayName ?? provider.Metadata.DisplayName;
    }

    /// <inheritdoc />
    public async Task<CrudResult<List<Payment>>> BatchMarkAsPaidAsync(
        BatchMarkAsPaidParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<List<Payment>>();
        var createdPayments = new List<Payment>();

        if (parameters.InvoiceIds.Count == 0)
        {
            result.AddErrorMessage("No invoice IDs provided.");
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            // Load all invoices with their payments
            var invoices = await db.Invoices
                .Include(i => i.Payments)
                .Where(i => parameters.InvoiceIds.Contains(i.Id) && !i.IsDeleted && !i.IsCancelled)
                .ToListAsync(cancellationToken);

            // Track which invoices weren't found
            var foundIds = invoices.Select(i => i.Id).ToHashSet();
            var missingIds = parameters.InvoiceIds.Where(id => !foundIds.Contains(id)).ToList();

            foreach (var missingId in missingIds)
            {
                result.AddWarningMessage($"Invoice {missingId} not found, deleted, or cancelled.");
            }

            var paymentDate = parameters.DateReceived.HasValue
                ? ResolvePaymentReceivedTimestamp(parameters.DateReceived.Value)
                : DateTime.UtcNow;
            var normalizedMethod = PaymentFactory.NormalizeManualPaymentMethod(parameters.PaymentMethod);

            foreach (var invoice in invoices)
            {
                // Calculate outstanding balance
                var status = CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = invoice.Payments ?? [],
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode
                });

                if (status.Status == InvoicePaymentStatus.Refunded || status.BalanceDue <= 0)
                {
                    result.AddWarningMessage($"Invoice {invoice.InvoiceNumber} has no outstanding balance.");
                    continue;
                }

                // Create payment for outstanding balance
                var description = !string.IsNullOrWhiteSpace(parameters.Reference)
                    ? $"{normalizedMethod} - Ref: {parameters.Reference.Trim()}"
                    : normalizedMethod;

                var payment = paymentFactory.CreateManualPayment(
                    invoiceId: invoice.Id,
                    amount: status.BalanceDue,
                    currencyCode: invoice.CurrencyCode,
                    storeCurrencyCode: invoice.StoreCurrencyCode,
                    pricingExchangeRate: invoice.PricingExchangeRate,
                    paymentMethod: normalizedMethod,
                    description: description);

                // Override the date created if custom date provided
                if (parameters.DateReceived.HasValue)
                {
                    payment.DateCreated = paymentDate;
                }

                // Publish "Before" notification - handlers can cancel or modify
                var creatingNotification = new PaymentCreatingNotification(payment);
                if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
                {
                    result.AddWarningMessage($"Payment for invoice {invoice.InvoiceNumber} cancelled: {creatingNotification.CancelReason}");
                    continue;
                }

                db.Payments.Add(payment);
                createdPayments.Add(payment);

                logger.LogInformation(
                    "Batch payment created: {PaymentId} for invoice {InvoiceId} ({InvoiceNumber}), amount {Amount}",
                    payment.Id, invoice.Id, invoice.InvoiceNumber, status.BalanceDue);
            }

            if (createdPayments.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken);
            }

            return true;
        });
        scope.Complete();

        // Publish notifications AFTER scope completion to avoid nested scope issues
        foreach (var payment in createdPayments)
        {
            await notificationPublisher.PublishAsync(new PaymentCreatedNotification(payment), cancellationToken);
        }

        result.ResultObject = createdPayments;

        if (createdPayments.Count > 0)
        {
            result.AddSuccessMessage($"Successfully marked {createdPayments.Count} invoice(s) as paid.");
        }
        else if (result.Messages.All(m => m.ResultMessageType == ResultMessageType.Warning))
        {
            // If we only have warnings and no payments created, it's an error overall
            result.AddErrorMessage("No invoices were marked as paid.");
        }

        return result;
    }

    private static DateTime ResolvePaymentReceivedTimestamp(DateTime dateReceived)
    {
        var utc = dateReceived.Kind == DateTimeKind.Local
            ? dateReceived.ToUniversalTime()
            : DateTime.SpecifyKind(dateReceived, DateTimeKind.Utc);

        // Date-only values (midnight) should not sort ahead of same-day invoices on statements.
        if (utc.TimeOfDay == TimeSpan.Zero)
        {
            var now = DateTime.UtcNow;
            var withTime = utc.Date.Add(now.TimeOfDay);
            return withTime > now ? now : withTime;
        }

        return utc;
    }

    private static bool BackfillSettlementAndRisk(Payment existingPayment, RecordPaymentParameters parameters)
    {
        var changed = false;
        var hasSettlementData = !string.IsNullOrWhiteSpace(parameters.SettlementCurrencyCode) ||
                                parameters.SettlementExchangeRate.HasValue ||
                                parameters.SettlementAmount.HasValue;

        if (hasSettlementData)
        {
            if (string.IsNullOrWhiteSpace(existingPayment.SettlementCurrencyCode) &&
                !string.IsNullOrWhiteSpace(parameters.SettlementCurrencyCode))
            {
                existingPayment.SettlementCurrencyCode = parameters.SettlementCurrencyCode.Trim().ToUpperInvariant();
                changed = true;
            }

            if (!existingPayment.SettlementExchangeRate.HasValue && parameters.SettlementExchangeRate.HasValue)
            {
                existingPayment.SettlementExchangeRate = parameters.SettlementExchangeRate;
                changed = true;
            }

            if (!existingPayment.SettlementAmount.HasValue && parameters.SettlementAmount.HasValue)
            {
                existingPayment.SettlementAmount = parameters.SettlementAmount;
                changed = true;
            }

            if (changed && string.IsNullOrWhiteSpace(existingPayment.SettlementExchangeRateSource))
            {
                existingPayment.SettlementExchangeRateSource = parameters.SettlementExchangeRateSource ?? parameters.ProviderAlias;
            }
        }

        if (!existingPayment.RiskScore.HasValue && parameters.RiskScore.HasValue)
        {
            existingPayment.RiskScore = parameters.RiskScore;
            if (string.IsNullOrWhiteSpace(existingPayment.RiskScoreSource) && !string.IsNullOrWhiteSpace(parameters.RiskScoreSource))
            {
                existingPayment.RiskScoreSource = parameters.RiskScoreSource;
            }

            changed = true;
        }

        return changed;
    }

    private static string? BuildWebhookUrl(string? returnUrl, string? webhookPath)
    {
        if (string.IsNullOrWhiteSpace(returnUrl) || string.IsNullOrWhiteSpace(webhookPath))
        {
            return null;
        }

        if (!Uri.TryCreate(returnUrl, UriKind.Absolute, out var returnUri) ||
            (!string.Equals(returnUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(returnUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var origin = returnUri.GetLeftPart(UriPartial.Authority);
        var normalizedPath = webhookPath.StartsWith('/') ? webhookPath : $"/{webhookPath}";
        return $"{origin}{normalizedPath}";
    }
}
