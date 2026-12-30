using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Helpers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Locking;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upsells.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Service for handling payment operations.
/// </summary>
public partial class PaymentService(
    IPaymentProviderManager providerManager,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    PaymentFactory paymentFactory,
    ICurrencyService currencyService,
    IMerchelloNotificationPublisher notificationPublisher,
    IRateLimiter rateLimiter,
    IPaymentIdempotencyService idempotencyService,
    IOptions<MerchelloSettings> settings,
    ILogger<PaymentService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IRefundAuthorizationService? refundAuthorizationService = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IInventoryService? inventoryService = null) : IPaymentService
{
    /// <summary>Everything that charges an invoice asks here first.</summary>
    internal PaymentAttemptLedger Attempts { get; } = new(
        efCoreScopeProvider,
        providerManager,
        logger,
        storeSettingsService,
        storeContext,
        multiStoreService);

    /// <summary>Every refund that is sent to a gateway asks here first.</summary>
    private RefundAttemptLedger RefundLedger { get; } = new(efCoreScopeProvider, logger);

    private readonly MerchelloSettings _settings = settings.Value;
    private readonly ICurrencyService _currencyService = currencyService;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    /// <summary>
    /// Called before money moves or is recorded, so that tax, subscriptions and messages about it can rely on the
    /// settings of the invoices' stores. Throws when they cannot be read.
    /// </summary>
    private async Task EnsureStoreSettingsReadableAsync(IReadOnlyCollection<Guid> invoiceIds, CancellationToken cancellationToken)
    {
        if (_storeSettingsService == null)
        {
            return;
        }

        var storeIds = new HashSet<Guid>();
        foreach (var chunk in invoiceIds.Chunk(500))
        {
            var chunkIds = chunk.ToList();
            using var scope = efCoreScopeProvider.CreateScope();
            storeIds.UnionWith(await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .Where(i => chunkIds.Contains(i.Id))
                    .Select(i => i.StoreId ?? Guid.Empty)
                    .Distinct()
                    .ToListAsync(cancellationToken)));
            scope.Complete();
        }

        foreach (var storeId in storeIds)
        {
            await _storeSettingsService.EnsureReadableAsync(storeContext, storeId, multiStoreService, cancellationToken);
        }
    }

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
    /// Rate limit: max 15 payment processing attempts per minute per invoice.
    /// </summary>
    private const int MaxPaymentProcessAttemptsPerMinute = 15;

    /// <summary>
    /// Rate limit window duration.
    /// </summary>
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);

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

        // Check if this is a deferred DirectForm method that doesn't require an invoice up front
        // (e.g., Purchase Order defers invoice creation until form submission to prevent ghost orders).
        // DirectForm methods with RequiresInvoiceBeforeSession = true fall through to load the invoice
        // so they receive the real InvoiceId, balance due, and currency.
        var targetMethodAlias = parameters.MethodAlias ?? parameters.ProviderAlias;
        var methodDefinition = registeredProvider.Provider.GetAvailablePaymentMethods()
            .FirstOrDefault(m => string.Equals(m.Alias, targetMethodAlias, StringComparison.OrdinalIgnoreCase));

        if (methodDefinition?.IntegrationType == PaymentIntegrationType.DirectForm &&
            !methodDefinition.RequiresInvoiceBeforeSession)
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

        // Load the invoice (including existing payments and orders/line items for itemized gateway payloads)
        Invoice? invoice;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoice = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Payments)
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.LineItems)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken));
            scope.Complete();
        }

        if (invoice == null)
        {
            return PaymentSessionResult.Failed("Invoice not found.");
        }

        var sessionAmount = parameters.AmountOverride ?? invoice.Total;
        if (!parameters.AmountOverride.HasValue && invoice.Payments is { Count: > 0 })
        {
            var paymentStatus = CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = invoice.Payments,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });
            if (paymentStatus.BalanceDue > 0m && paymentStatus.BalanceDue < invoice.Total)
            {
                sessionAmount = paymentStatus.BalanceDue;
            }
        }

        // Create the payment request — NEVER derive WebhookUrl from client-supplied ReturnUrl
        var runtimeWebsiteUrl = _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.Store.WebsiteUrl
            : _settings.Store.WebsiteUrl;
        var activeStoreKey = storeContext != null && !storeContext.IsDefaultStore
            ? storeContext.CurrentStoreKey
            : null;
        var webhookUrl = !string.IsNullOrWhiteSpace(parameters.WebhookUrl)
            ? parameters.WebhookUrl
            : BuildWebhookUrl(runtimeWebsiteUrl, registeredProvider.Metadata.WebhookPath, activeStoreKey);

        var orderLines = BuildPaymentRequestLineItems(invoice, sessionAmount);

        var ownCustomerId = parameters.SignedInCustomerId == invoice.CustomerId && invoice.CustomerId != Guid.Empty
            ? parameters.SignedInCustomerId
            : null;
        var request = new PaymentRequest
        {
            InvoiceId = parameters.InvoiceId,
            MethodAlias = parameters.MethodAlias,
            Amount = sessionAmount,
            Currency = invoice.CurrencyCode,
            ReturnUrl = parameters.ReturnUrl,
            CancelUrl = parameters.CancelUrl,
            WebhookUrl = webhookUrl,
            CustomerId = OrderPaymentMethod.GetGatewayCustomerId(ownCustomerId, invoice.Id, parameters.SavePaymentMethod),
            CustomerEmail = parameters.CustomerEmail ?? invoice.BillingAddress?.Email,
            CustomerName = parameters.CustomerName ?? invoice.BillingAddress?.Name,
            Description = $"Payment for Invoice {invoice.InvoiceNumber}",
            SavePaymentMethod = parameters.SavePaymentMethod,
            BillingCountryCode = invoice.BillingAddress?.CountryCode,
            BillingAddressOne = invoice.BillingAddress?.AddressOne,
            BillingAddressTwo = invoice.BillingAddress?.AddressTwo,
            BillingTownCity = invoice.BillingAddress?.TownCity,
            BillingPostalCode = invoice.BillingAddress?.PostalCode,
            BillingRegionCode = invoice.BillingAddress?.CountyState?.RegionCode ?? invoice.BillingAddress?.CountyState?.Name,
            BillingPhone = invoice.BillingAddress?.Phone,
            ShippingCountryCode = invoice.ShippingAddress?.CountryCode,
            Locale = invoice.Culture,
            TaxAmount = invoice.Tax > 0m && sessionAmount == invoice.Total ? invoice.Tax : null,
            OrderLines = orderLines,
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
        // The same key for all 3D Secure steps of a payment. The gateway gets each step's own key.
        var idempotencyKey = PaymentAttempts.GetKey(request.IdempotencyKey);
        var gatewayKey = PaymentIdempotencyKeyHelper.Normalize(request.IdempotencyKey);

        try
        {
            return await InvoicePaymentLocks.ExecuteLockedAsync(request.InvoiceId, ProcessAsync, cancellationToken);
        }
        catch (LockBusyException ex)
        {
            // The gateway was not asked for this payment, but whoever has the lock may be charging the shopper right now
            return CreateUnconfirmedResult(request, PaymentResult.TransientFailure(ex.Message));
        }

        async Task<CrudResult<Payment>> ProcessAsync()
        {
            var result = new CrudResult<Payment>();
            var hasProcessingMarker = false;
            PaymentResult? takenPayment = null;
            PaymentAttemptClaim? claim = null;

            try
            {
            // Check idempotency if key provided
            if (!string.IsNullOrEmpty(idempotencyKey))
            {
                if (UnrecordedGatewayCharges.Find(idempotencyKey) is { } unrecordedCharge)
                {
                    takenPayment = unrecordedCharge.PaymentResult ?? PaymentResult.Completed(unrecordedCharge.TransactionId, unrecordedCharge.Amount);
                    var savedCharge = await RecordPaymentAsync(unrecordedCharge, CancellationToken.None);
                    if (savedCharge.ResultObject is not { } savedPayment)
                    {
                        return await CreateUnsavedPaymentResultAsync(request, takenPayment, idempotencyKey);
                    }

                    if (savedPayment.InvoiceId != request.InvoiceId)
                    {
                        return await CreateKeyUsedElsewhereResultAsync(request, savedPayment.InvoiceId, cancellationToken);
                    }

                    savedPayment.PaymentResult = takenPayment;
                    return savedCharge;
                }

                var cachedResult = await idempotencyService.GetCachedPaymentResultAsync(idempotencyKey, cancellationToken);
                if (cachedResult != null)
                {
                    if (cachedResult.InvoiceId.HasValue && cachedResult.InvoiceId.Value != request.InvoiceId)
                    {
                        logger.LogWarning(
                            "Idempotency key {Key} is already associated with invoice {ExistingInvoiceId}; rejecting payment attempt for invoice {RequestedInvoiceId}.",
                            idempotencyKey, cachedResult.InvoiceId.Value, request.InvoiceId);
                        return await CreateKeyUsedElsewhereResultAsync(request, cachedResult.InvoiceId.Value, cancellationToken);
                    }

                    var existingPayment = await GetPaymentByIdempotencyKeyAsync(
                        idempotencyKey,
                        cancellationToken,
                        PaymentType.Payment);

                    if (existingPayment != null && existingPayment.InvoiceId != request.InvoiceId)
                    {
                        logger.LogWarning(
                            "Idempotency key {Key} belongs to invoice {ExistingInvoiceId}; rejecting payment attempt for invoice {RequestedInvoiceId}.",
                            idempotencyKey, existingPayment.InvoiceId, request.InvoiceId);
                        return await CreateKeyUsedElsewhereResultAsync(request, existingPayment.InvoiceId, cancellationToken);
                    }

                    logger.LogInformation(
                        "Returning cached payment result for idempotency key {Key}",
                        idempotencyKey);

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
                        result.ResultObject = paymentFactory.CreateNonPersistedResultCarrier(
                            request.InvoiceId,
                            request.ProviderAlias,
                            cachedResult);
                        result.AddErrorMessage(cachedResult.ErrorMessage ?? "Payment previously failed.");
                    }
                    return result;
                }

                // Fail closed if the idempotency key already belongs to another invoice or payment type in DB
                var existingAnyByKey = await GetAnyPaymentByIdempotencyKeyAsync(idempotencyKey, cancellationToken);
                if (existingAnyByKey != null)
                {
                    if (existingAnyByKey.InvoiceId != request.InvoiceId || existingAnyByKey.PaymentType != PaymentType.Payment)
                    {
                        logger.LogWarning(
                            "Idempotency key {Key} is already associated with invoice {ExistingInvoiceId} ({PaymentType}); rejecting payment attempt for invoice {RequestedInvoiceId}.",
                            idempotencyKey, existingAnyByKey.InvoiceId, existingAnyByKey.PaymentType, request.InvoiceId);
                        return await CreateKeyUsedElsewhereResultAsync(request, existingAnyByKey.InvoiceId, cancellationToken);
                    }

                    result.ResultObject = existingAnyByKey;
                    result.AddSuccessMessage("Payment already processed (idempotent request).");
                    return result;
                }

                // Mark as processing to prevent concurrent duplicates
                if (!await idempotencyService.TryMarkAsProcessingAsync(idempotencyKey, cancellationToken))
                {
                    // The other request may be charging the shopper right now, so this is no decline
                    return CreateUnconfirmedResult(request, PaymentResult.TransientFailure("Payment is already being processed. Please wait."));
                }

                hasProcessingMarker = true;
            }

            // Rate limit live payment processing attempts per invoice (after idempotency replay checks)
            var processRateKey = request.InvoiceId != Guid.Empty
                ? $"payment_process_{request.InvoiceId}"
                : $"payment_process_direct_{request.ProviderAlias}:{(request.CustomerEmail ?? "anonymous").Trim().ToLowerInvariant()}";
            var processRateResult = rateLimiter.TryAcquire(processRateKey, MaxPaymentProcessAttemptsPerMinute, RateLimitWindow);
            if (!processRateResult.IsAllowed)
            {
                logger.LogWarning(
                    "Rate limit exceeded for payment processing on invoice {InvoiceId}. Count: {Count}",
                    request.InvoiceId, processRateResult.CurrentCount);
                result.AddErrorMessage("Too many payment attempts. Please wait a moment before trying again.");
                return result;
            }

            // Inside the per-invoice lock, ensure concurrent requests cannot charge an already-settled invoice
            Guid? invoiceStoreId = null;
            string? invoiceCurrency = null;
            var isInvoiceKnown = false;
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

                using var storeLookupScope = efCoreScopeProvider.CreateScope();
                var knownInvoice = await storeLookupScope.ExecuteWithContextAsync(async db =>
                    await db.Invoices
                        .AsNoTracking()
                        .Where(i => i.Id == request.InvoiceId)
                        .Select(i => new { i.StoreId, i.CurrencyCode })
                        .FirstOrDefaultAsync(cancellationToken));
                storeLookupScope.Complete();
                isInvoiceKnown = knownInvoice != null;
                invoiceStoreId = knownInvoice?.StoreId;
                invoiceCurrency = knownInvoice?.CurrencyCode;
            }

            var (currency, currencyError) = PaymentCurrency.Resolve(request.CurrencyCode, invoiceCurrency, isInvoiceKnown);
            if (currency == null)
            {
                logger.LogError("Blocking payment attempt for invoice {InvoiceId}: {Reason}", request.InvoiceId, currencyError);
                if (request.IsConfirmation)
                {
                    // The customer was at the gateway already, so the money may have moved
                    return CreateUnconfirmedResult(request, PaymentResult.TransientFailure(currencyError!));
                }

                result.AddErrorMessage(currencyError!);
                return result;
            }

            if (!string.Equals(request.CurrencyCode, currency, StringComparison.Ordinal))
            {
                request = Clone(request, request.InvoiceId, request.IdempotencyKey, currency);
            }

            var processStoreScopeTarget = invoiceStoreId.HasValue
                ? await storeContext.ResolveStoreScopeTargetAsync(invoiceStoreId, multiStoreService, cancellationToken)
                : null;
            using var processInvoiceStoreScope = processStoreScopeTarget.HasValue
                ? storeContext.BeginResolvedStoreScope(processStoreScopeTarget)
                : null;

            // Get the provider
            var registeredProvider = await providerManager.GetProviderAsync(request.ProviderAlias, requireEnabled: true, cancellationToken);
            if (registeredProvider == null)
            {
                result.AddErrorMessage($"Payment provider '{request.ProviderAlias}' is not available or not enabled.");
                return result;
            }

            // Enrich authorization-token processing requests (e.g. Klarna widget orders) with authoritative invoice lines & tax
            if (request.InvoiceId != Guid.Empty &&
                !string.IsNullOrWhiteSpace(request.AuthorizationToken) &&
                request.OrderLines == null &&
                request.TaxAmount == null)
            {
                Invoice? invoiceForLines;
                using (var lineScope = efCoreScopeProvider.CreateScope())
                {
                    invoiceForLines = await lineScope.ExecuteWithContextAsync(async db =>
                        await db.Invoices
                            .AsNoTracking()
                            .ApplyStoreScope(storeContext, i => i.StoreId)
                            .Include(i => i.Orders!)
                                .ThenInclude(o => o.LineItems)
                            .AsSplitQuery()
                            .FirstOrDefaultAsync(i => i.Id == request.InvoiceId, cancellationToken));
                    lineScope.Complete();
                }

                if (invoiceForLines != null)
                {
                    var processAmount = request.Amount ?? invoiceForLines.Total;
                    request.OrderLines = BuildPaymentRequestLineItems(invoiceForLines, processAmount);
                    if (invoiceForLines.Tax > 0m && processAmount == invoiceForLines.Total)
                    {
                        request.TaxAmount = invoiceForLines.Tax;
                    }
                }
            }

            // Save that this payment is being made before the gateway hears about it
            claim = await Attempts.StartAsync(
                new PaymentAttemptRequest
                {
                    InvoiceId = request.InvoiceId,
                    ProviderAlias = request.ProviderAlias,
                    Key = idempotencyKey ?? PaymentAttempts.GetDerivedKey(request.ProviderAlias, request.SessionId, request.PaymentMethodToken, request.AuthorizationToken),
                    IsClientKey = idempotencyKey != null,
                    IsConfirmation = request.IsConfirmation,
                    References = request.IsConfirmation ? [request.SessionId, request.PaymentMethodToken] : []
                },
                cancellationToken);
            if (claim.Refusal is { } refusal)
            {
                claim = null;
                return CreateUnconfirmedResult(request, refusal);
            }

            // Another server may have saved a payment since the check above
            if (claim.Attempt != null &&
                await CheckInvoicePayableInsideLockAsync(request.InvoiceId, cancellationToken) is { } paidMeanwhile)
            {
                result.AddErrorMessage(paidMeanwhile);
                return result;
            }

            var providerRequest = claim.GatewayInvoiceId == request.InvoiceId &&
                                  string.Equals(gatewayKey, request.IdempotencyKey, StringComparison.Ordinal)
                ? request
                : Clone(request, claim.GatewayInvoiceId, gatewayKey, currency);
            var answer = await GatewayCallBudget.RunAsync(
                token => registeredProvider.Provider.ProcessPaymentAsync(providerRequest, token),
                message => PaymentResult.TransientFailure(message),
                logger,
                $"Payment for invoice {request.InvoiceId} via {request.ProviderAlias}");
            var paymentResult = await Attempts.FinishAsync(claim, answer, providerRequest.WasSentWithoutKey);
            claim = null;

            if (paymentResult is { Success: false, IsTransientFailure: true })
            {
                // Never cached: the same key must be able to ask the gateway again
                return CreateUnconfirmedResult(request, paymentResult);
            }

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

                if (!string.IsNullOrEmpty(idempotencyKey))
                {
                    idempotencyService.CachePaymentResult(idempotencyKey, paymentResult);
                    hasProcessingMarker = false;
                }

                // Attach the unpersisted outcome so callers can tell a confirmed decline from an unverified one
                result.ResultObject = paymentFactory.CreateNonPersistedResultCarrier(
                    request.InvoiceId,
                    request.ProviderAlias,
                    paymentResult);
                result.AddErrorMessage(paymentResult.ErrorMessage ?? "Payment processing failed.");
                return result;
            }

            // Check if provider explicitly wants to skip payment recording (e.g., Purchase Order)
            if (paymentResult.SkipPaymentRecording)
            {
                if (!string.IsNullOrEmpty(idempotencyKey))
                {
                    idempotencyService.CachePaymentResult(idempotencyKey, paymentResult);
                    hasProcessingMarker = false;
                }

                await MarkAcceptedWithoutPaymentAsync(request.InvoiceId);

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
                var recordedAmount = paymentResult.Amount ?? request.Amount ?? 0m;
                // Fail-closed $0 trial vault verification BEFORE persisting any $0 Completed/Authorized payment
                // or publishing PaymentCreatedNotification (prevents unvaulted $0 freebies).
                if (recordedAmount <= 0m &&
                    (!request.SavePaymentMethod ||
                     paymentResult.VaultedMethodDetails is not { Success: true } ||
                     string.IsNullOrWhiteSpace(paymentResult.VaultedMethodDetails.ProviderMethodId)))
                {
                    logger.LogWarning(
                        "Rejected $0 payment confirmation for invoice {InvoiceId} via {Provider} because no verified vaulted payment method was captured.",
                        request.InvoiceId,
                        request.ProviderAlias);
                    await Attempts.EndAsync(request.InvoiceId, idempotencyKey, request.ProviderAlias);
                    result.AddErrorMessage("A verified payment method must be vaulted to complete a $0 trial order.");
                    return result;
                }

                // Look up the method display name from the provider
                var methodDisplayName = GetMethodDisplayName(registeredProvider.Provider, request.MethodAlias);

                var captureStatus = paymentResult.Status == PaymentResultStatus.Authorized
                    ? PaymentCaptureStatus.Authorized
                    : PaymentCaptureStatus.Captured;

                // Money has been charged or authorized at the provider: never let caller disconnect abort persistence.
                var postChargeCt = CancellationToken.None;
                takenPayment = paymentResult;

                var recordResult = await RecordPaymentAsync(
                    new RecordPaymentParameters
                    {
                        InvoiceId = request.InvoiceId,
                        ProviderAlias = request.ProviderAlias,
                        TransactionId = paymentResult.TransactionId ?? Guid.NewGuid().ToString("N"),
                        GatewayReference = paymentResult.GatewayReference,
                        AdditionalGatewayReferences = paymentResult.AdditionalGatewayReferences,
                        IdempotencyKey = idempotencyKey,
                        Amount = paymentResult.Amount ?? request.Amount ?? 0,
                        SettlementCurrencyCode = paymentResult.SettlementCurrency,
                        SettlementExchangeRate = paymentResult.SettlementExchangeRate,
                        SettlementAmount = paymentResult.SettlementAmount,
                        SettlementExchangeRateSource = request.ProviderAlias,
                        RiskScore = paymentResult.RiskScore,
                        RiskScoreSource = paymentResult.RiskScoreSource,
                        MethodAlias = request.MethodAlias,
                        MethodDisplayName = methodDisplayName,
                        CaptureStatus = captureStatus,
                        PaymentResult = paymentResult,
                        Refunds = paymentResult.Refunds
                    },
                    postChargeCt);

                if (recordResult.Success && recordResult.ResultObject != null)
                {
                    // RecordPaymentAsync already cached/cleared the idempotency marker
                    hasProcessingMarker = false;
                    if (registeredProvider.Provider is IPaymentAcknowledgementProvider acknowledger && paymentResult.TransactionId is { } takenId)
                    {
                        try
                        {
                            await acknowledger.AcknowledgePaymentAsync(takenId, postChargeCt);
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex, "Payment {TransactionId} is on record but {Provider} was not told.", takenId, request.ProviderAlias);
                        }
                    }

                    // Attach the PaymentResult to the Payment so controller can access VaultedMethodDetails
                    recordResult.ResultObject.PaymentResult = paymentResult;
                    return recordResult;
                }

                return await CreateUnsavedPaymentResultAsync(request, paymentResult, idempotencyKey);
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

            // No answer from the gateway led here, so an earlier attempt with this key may still have been charged
            return takenPayment != null
                ? await CreateUnsavedPaymentResultAsync(request, takenPayment, idempotencyKey)
                : CreateUnconfirmedResult(request, PaymentResult.TransientFailure($"Payment processing failed: {ex.Message}"));
        }
            finally
            {
                if (claim != null)
                {
                    await Attempts.CancelAsync(claim);
                }

                if (hasProcessingMarker && !string.IsNullOrEmpty(idempotencyKey))
                {
                    idempotencyService.ClearProcessingMarker(idempotencyKey);
                }
            }
        }
    }

    /// <summary>
    /// Records that the order stands although nothing was paid. When the process stops before the order is announced, a job
    /// can tell it from an order that was refused.
    /// </summary>
    private async Task MarkAcceptedWithoutPaymentAsync(Guid invoiceId)
    {
        try
        {
            await TransientDatabaseRetry.ExecuteAsync(async () =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, CancellationToken.None);
                    if (await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, CancellationToken.None) is { } invoice)
                    {
                        invoice.ExtendedData = new Dictionary<string, object>(invoice.ExtendedData)
                        {
                            [Constants.ExtendedDataKeys.AcceptedWithoutPayment] = true
                        };
                        await db.SaveChangesAsync(CancellationToken.None);
                    }
                });
                scope.Complete();
            }, logger, $"Marking invoice {invoiceId} as accepted", CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The caller announces the order now. Only a process that stops before that would need the mark.
            logger.LogError(ex, "Invoice {InvoiceId} was accepted without a payment, but that could not be recorded.", invoiceId);
        }
    }

    private CrudResult<Payment> CreateUnconfirmedResult(ProcessPaymentRequest request, PaymentResult paymentResult)
    {
        var result = new CrudResult<Payment>
        {
            ResultObject = paymentFactory.CreateNonPersistedResultCarrier(request.InvoiceId, request.ProviderAlias, paymentResult)
        };
        result.AddErrorMessage(paymentResult.ErrorMessage ?? "Payment could not be confirmed.");
        return result;
    }

    /// <summary>
    /// The gateway took the money but the payment could not be saved. That is never a decline.
    /// </summary>
    private async Task<CrudResult<Payment>> CreateUnsavedPaymentResultAsync(
        ProcessPaymentRequest request,
        PaymentResult takenPayment,
        string? attemptKey)
    {
        await Attempts.MarkUnsavedAsync(request.InvoiceId, request.ProviderAlias, attemptKey, takenPayment);
        return CreateUnconfirmedResult(request, PaymentResult.TransientFailure("Payment was taken but could not be saved."));
    }

    /// <summary>
    /// The key belongs to another invoice. When that is an earlier invoice of the same basket, the shopper may have paid
    /// already, so this is no decline.
    /// </summary>
    private async Task<CrudResult<Payment>> CreateKeyUsedElsewhereResultAsync(
        ProcessPaymentRequest request,
        Guid otherInvoiceId,
        CancellationToken cancellationToken)
    {
        const string message = "Idempotency key has already been used for a different invoice.";
        using var scope = efCoreScopeProvider.CreateScope();
        var isSameBasket = await scope.ExecuteWithContextAsync(async db =>
        {
            var basketId = await db.Invoices.Where(i => i.Id == request.InvoiceId).Select(i => i.BasketId).FirstOrDefaultAsync(cancellationToken);
            return basketId is { } id && id != Guid.Empty &&
                   await db.Invoices.AnyAsync(i => i.Id == otherInvoiceId && i.BasketId == id, cancellationToken);
        });
        scope.Complete();
        if (isSameBasket)
        {
            return CreateUnconfirmedResult(request, PaymentResult.TransientFailure(message));
        }

        var result = new CrudResult<Payment>();
        result.AddErrorMessage(message);
        return result;
    }

    private static async Task<bool> IsReferenceKnownElsewhereAsync(
        MerchelloDbContext db,
        IEnumerable<Guid> basketInvoiceIds,
        Guid invoiceId,
        string gatewayReference,
        CancellationToken cancellationToken) =>
        (await LatePaymentHandler.LoadEachAsync(db.Invoices.AsNoTracking(), basketInvoiceIds.Where(id => id != invoiceId), cancellationToken))
            .Any(i => PaymentGatewayReferences.IsKnown(i, gatewayReference));

    /// <summary>
    /// The invoice and the others of its basket: itself first, then the newest first.
    /// </summary>
    private async Task<List<Invoice>> GetBasketInvoicesAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var invoices = await scope.ExecuteWithContextAsync(async db =>
        {
            var basketId = await db.Invoices.Where(i => i.Id == invoiceId).Select(i => i.BasketId).FirstOrDefaultAsync(cancellationToken);
            var ids = await LatePaymentHandler.GetInvoiceIdsAsync(db, basketId, invoiceId, cancellationToken);
            return await LatePaymentHandler.LoadEachAsync(db.Invoices.AsNoTracking().Where(i => !i.IsDeleted), ids, cancellationToken);
        });
        scope.Complete();
        return invoices
            .OrderByDescending(i => i.Id == invoiceId)
            .ThenByDescending(i => i.DateCreated)
            .ToList();
    }

    private static ProcessPaymentRequest Clone(
        ProcessPaymentRequest request,
        Guid invoiceId,
        string? idempotencyKey,
        string currencyCode) => new()
    {
        InvoiceId = invoiceId,
        ProviderAlias = request.ProviderAlias,
        MethodAlias = request.MethodAlias,
        SessionId = request.SessionId,
        Amount = request.Amount,
        RedirectParams = request.RedirectParams,
        PaymentMethodToken = request.PaymentMethodToken,
        AuthorizationToken = request.AuthorizationToken,
        FormData = request.FormData,
        CustomerEmail = request.CustomerEmail,
        CustomerName = request.CustomerName,
        Metadata = request.Metadata,
        IsTestMode = request.IsTestMode,
        IdempotencyKey = idempotencyKey,
        CustomerId = request.CustomerId,
        CurrencyCode = currencyCode,
        ReturnUrl = request.ReturnUrl,
        CancelUrl = request.CancelUrl,
        Description = request.Description,
        SavePaymentMethod = request.SavePaymentMethod,
        SetAsDefaultMethod = request.SetAsDefaultMethod,
        SavedPaymentMethodId = request.SavedPaymentMethodId,
        IsConfirmation = request.IsConfirmation,
        TaxAmount = request.TaxAmount,
        OrderLines = request.OrderLines
    };

    /// <inheritdoc />
    public async Task<CrudResult<Payment>> RecordPaymentAsync(
        RecordPaymentParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var idempotencyKey = PaymentAttempts.GetKey(parameters.IdempotencyKey);
        var result = string.IsNullOrEmpty(idempotencyKey) || !IsGatewayMoney(parameters)
            ? await RecordPaymentOrLateCaptureAsync(parameters, idempotencyKey, cancellationToken)
            : await RecordOrRememberAsync(parameters, idempotencyKey, cancellationToken);
        if (result is { Success: true, ResultObject: { } payment })
        {
            foreach (var refund in parameters.Refunds ?? [])
            {
                await RecordWebhookRefundAsync(
                    new RecordWebhookRefundParameters
                    {
                        ProviderAlias = parameters.ProviderAlias,
                        RefundTransactionId = refund.TransactionId,
                        OriginalTransactionId = payment.TransactionId,
                        InvoiceId = payment.InvoiceId,
                        Amount = refund.Amount,
                        CurrencyCode = refund.CurrencyCode ?? payment.CurrencyCode,
                        Reason = refund.Reason
                    },
                    CancellationToken.None);
            }
        }

        return result;
    }

    private async Task<CrudResult<Payment>> RecordPaymentOrLateCaptureAsync(
        RecordPaymentParameters parameters,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (await Attempts.FindLateCaptureAsync(parameters, cancellationToken) is not { } late)
        {
            return await RecordPaymentCoreAsync(parameters, idempotencyKey, cancellationToken);
        }

        if (late.Total is { } total)
        {
            return await RecordLateCaptureAsync(late.Payment, total, cancellationToken);
        }

        // The gateway sends the event again
        var unclear = new CrudResult<Payment>();
        unclear.AddErrorMessage("The payment provider did not say how much it has captured.");
        return unclear;
    }

    private async Task<CrudResult<Payment>> RecordLateCaptureAsync(Payment payment, decimal total, CancellationToken cancellationToken)
    {
        var result = await RecordPaymentCoreAsync(
            new RecordPaymentParameters
            {
                InvoiceId = payment.InvoiceId,
                ProviderAlias = payment.PaymentProviderAlias!,
                TransactionId = payment.TransactionId!,
                Amount = total,
                CurrencyCode = payment.CurrencyCode,
                IsCapturedTotal = true
            },
            null,
            cancellationToken);
        if (result.Success)
        {
            await Attempts.AddCaptureNoteAsync(
                payment.InvoiceId,
                $"An earlier capture went through after all. {payment.PaymentProviderAlias} has captured {_currencyService.FormatAmount(total, payment.CurrencyCode)} of this payment in total (transaction {payment.TransactionId}). Refund what the order does not owe.");
        }

        return result;
    }

    /// <summary>
    /// Remembers a charge that cannot be saved, so a retry saves it instead of charging again.
    /// </summary>
    private async Task<CrudResult<Payment>> RecordOrRememberAsync(
        RecordPaymentParameters parameters,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var isRecorded = false;
        try
        {
            var result = await RecordPaymentOrLateCaptureAsync(parameters, idempotencyKey, cancellationToken);
            isRecorded = result.Success || await Attempts.EndIfRecordedElsewhereAsync(parameters);
            return result;
        }
        finally
        {
            if (isRecorded)
            {
                UnrecordedGatewayCharges.Forget(idempotencyKey);
            }
            else
            {
                UnrecordedGatewayCharges.Remember(idempotencyKey, parameters);
                logger.LogCritical(
                    "A {Provider} payment of {Amount} for invoice {InvoiceId} was taken but not saved. Transaction {TransactionId}, reference {GatewayReference}.",
                    parameters.ProviderAlias,
                    parameters.Amount,
                    parameters.InvoiceId,
                    parameters.TransactionId,
                    parameters.GatewayReference);
            }
        }
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment>?> RecordUnrecordedChargeAsync(
        string? idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        if (UnrecordedGatewayCharges.Find(PaymentAttempts.GetKey(idempotencyKey)) is not { } charge)
        {
            return null;
        }

        try
        {
            return await RecordPaymentAsync(charge, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The earlier payment for invoice {InvoiceId} still can't be saved.", charge.InvoiceId);
            var result = new CrudResult<Payment>();
            result.AddErrorMessage("The payment was taken but could not be saved.");
            return result;
        }
    }

    /// <summary>
    /// False on most sites: a payment is then checked and saved in one transaction, without reading everything twice.
    /// </summary>
    private bool HasPaymentCreatingHandlers() =>
        notificationPublisher is not INotificationHandlerLookup lookup || lookup.HasHandlers<PaymentCreatingNotification>();

    private async Task<CrudResult<Payment>> RecordPaymentCoreAsync(
        RecordPaymentParameters parameters,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<Payment>();
        Payment? createdPayment = null;
        Payment? capturedTransitionPayment = null;
        decimal capturedTransitionAmount = 0m;
        IReadOnlyList<InvoiceService.StockReleaseItem> neededStock = [];
        List<(Order Order, OrderStatus Before)> heldOrders = [];
        Payment? proposedPayment = null;
        Payment? approvedPayment = null;

        if (parameters.Amount < 0)
        {
            result.AddErrorMessage("Payment amount cannot be negative.");
            return result;
        }

        var account = await DescribeAccountAsync(parameters, cancellationToken);

        // Serialize all payment writes on this invoice against concurrent checkout payments,
        // captures, voids, refunds, webhooks, and invoice expiration (re-entrant when already held).
        await InvoicePaymentLocks.ExecuteLockedAsync(parameters.InvoiceId, async () =>
        {
            // The gateway has the money, so losing to another write must never lose the payment
            Task RecordAsync() => TransientDatabaseRetry.ExecuteAsync(async () =>
            {
                result = new CrudResult<Payment>();
                createdPayment = null;
                capturedTransitionPayment = null;
                capturedTransitionAmount = 0m;
                neededStock = [];
                heldOrders.Clear();

                using var scope = efCoreScopeProvider.CreateScope();
                await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                    var basketInvoiceIds = await LatePaymentHandler.LockInvoiceAndBasketAsync(db, parameters.InvoiceId, cancellationToken);
                    var invoice = await db.Invoices
                        .AsNoTracking()
                        .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken);
                    if (invoice == null)
                    {
                        result.AddErrorMessage("Invoice not found.");
                        return false;
                    }

                    if (invoice.IsDeleted &&
                        (!IsGatewayMoney(parameters) ||
                         !await db.Invoices.ApplyStoreScope(storeContext, i => i.StoreId).AnyAsync(i => i.Id == invoice.Id, cancellationToken)))
                    {
                        logger.LogWarning(
                            "Refusing to record payment {TransactionId} against deleted invoice {InvoiceId}.",
                            parameters.TransactionId,
                            parameters.InvoiceId);
                        result.AddErrorMessage("Cannot record payment for a cancelled or deleted invoice.");
                        return false;
                    }

                    if (invoice.IsCancelled && !IsGatewayMoney(parameters))
                    {
                        logger.LogWarning(
                            "Refusing to record payment {TransactionId} against cancelled invoice {InvoiceId}.",
                            parameters.TransactionId,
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
                    if (!string.IsNullOrEmpty(idempotencyKey))
                    {
                        var existingByIdempotency = await db.Payments
                            .FirstOrDefaultAsync(p => p.IdempotencyKey == idempotencyKey, cancellationToken);
                        if (existingByIdempotency != null)
                        {
                            if (existingByIdempotency.InvoiceId != parameters.InvoiceId)
                            {
                                logger.LogWarning(
                                    "Idempotency key {IdempotencyKey} is already associated with invoice {ExistingInvoiceId}; rejecting payment recording for invoice {RequestedInvoiceId}.",
                                    idempotencyKey, existingByIdempotency.InvoiceId, parameters.InvoiceId);
                                result.ResultObject = null;
                                result.AddErrorMessage("Payment identifier is already associated with a different invoice.");
                                return false;
                            }

                            logger.LogWarning(
                                "Duplicate idempotency key {IdempotencyKey} for invoice {InvoiceId}. Ignoring.",
                                idempotencyKey, parameters.InvoiceId);

                            result.ResultObject = existingByIdempotency;
                            result.AddWarningMessage("Payment already recorded for this idempotency key.");
                            return true;
                        }
                    }

                    // Check for duplicate transaction ID (single query to avoid race condition)
                    var matchedViaOriginalTransactionId = false;
                    var existingPayment = await db.Payments
                        .FirstOrDefaultAsync(p => p.TransactionId == parameters.TransactionId, cancellationToken);
                    if (existingPayment == null && !string.IsNullOrWhiteSpace(parameters.OriginalTransactionId))
                    {
                        existingPayment = await db.Payments
                            .FirstOrDefaultAsync(
                                p => p.TransactionId == parameters.OriginalTransactionId &&
                                     p.PaymentType == PaymentType.Payment &&
                                     p.InvoiceId == parameters.InvoiceId &&
                                     (string.IsNullOrWhiteSpace(parameters.ProviderAlias) ||
                                      p.PaymentProviderAlias == parameters.ProviderAlias),
                                cancellationToken);
                        matchedViaOriginalTransactionId = existingPayment != null;
                    }

                    // Correlate async pending captures (e.g., PayPal eCheck/review, Mollie pending capture,
                    // Amazon Pay CaptureInitiated) recorded in invoice ExtendedData when settlement webhooks
                    // arrive carrying only the capture transaction ID.
                    if (existingPayment == null &&
                        !string.IsNullOrWhiteSpace(parameters.TransactionId) &&
                        TryResolvePendingCapturePaymentId(invoice.ExtendedData, parameters.TransactionId, out var pendingCapturePaymentId))
                    {
                        existingPayment = await db.Payments
                            .FirstOrDefaultAsync(
                                p => p.Id == pendingCapturePaymentId &&
                                     p.InvoiceId == parameters.InvoiceId &&
                                     p.PaymentType == PaymentType.Payment &&
                                     p.CaptureStatus == PaymentCaptureStatus.Authorized &&
                                     (string.IsNullOrWhiteSpace(parameters.ProviderAlias) ||
                                      p.PaymentProviderAlias == parameters.ProviderAlias),
                                cancellationToken);
                        matchedViaOriginalTransactionId = existingPayment != null;
                    }

                    var gatewayReference = parameters.GatewayReference?.Trim();
                    var allGatewayReferences = new List<string>();
                    if (!string.IsNullOrEmpty(gatewayReference))
                    {
                        allGatewayReferences.Add(gatewayReference);
                    }

                    if (parameters.AdditionalGatewayReferences is { Count: > 0 })
                    {
                        foreach (var extraRef in parameters.AdditionalGatewayReferences)
                        {
                            var trimmed = extraRef?.Trim();
                            if (!string.IsNullOrEmpty(trimmed) &&
                                !allGatewayReferences.Contains(trimmed, StringComparer.Ordinal))
                            {
                                allGatewayReferences.Add(trimmed);
                            }
                        }
                    }

                    var isWebhook = !string.IsNullOrEmpty(parameters.WebhookEventId);
                    if (existingPayment == null && allGatewayReferences.Count > 0)
                    {
                        foreach (var candidateRef in allGatewayReferences)
                        {
                            if (await IsReferenceKnownElsewhereAsync(db, basketInvoiceIds, parameters.InvoiceId, candidateRef, cancellationToken))
                            {
                                logger.LogWarning(
                                    "Payment {GatewayReference} is already recorded on another invoice of the same basket; not recording it on invoice {InvoiceId}.",
                                    candidateRef,
                                    parameters.InvoiceId);
                                result.AddErrorMessage("Payment identifier is already associated with a different invoice.");
                                return false;
                            }
                        }

                        var providerPayments = await db.Payments
                            .Where(p => p.InvoiceId == parameters.InvoiceId &&
                                        p.PaymentType == PaymentType.Payment &&
                                        p.PaymentProviderAlias == parameters.ProviderAlias)
                            .ToListAsync(cancellationToken);
                        // Checkout knows it has just made a new charge. A webhook may be about one saved without its reference.
                        existingPayment = allGatewayReferences
                            .Select(candidateRef => PaymentGatewayReferences.Find(invoice, providerPayments, candidateRef))
                            .FirstOrDefault(matched => matched != null) ??
                            (isWebhook ? PaymentGatewayReferences.FindWithoutReference(invoice, providerPayments, roundedPaymentAmount) : null);
                        if (existingPayment != null)
                        {
                            foreach (var candidateRef in allGatewayReferences)
                            {
                                await SaveGatewayReferenceAsync(db, parameters.InvoiceId, candidateRef, existingPayment.Id, cancellationToken);
                            }

                            if (!isWebhook)
                            {
                                // The webhook was faster than the response, which has the ID that captures and refunds need
                                existingPayment.TransactionId = parameters.TransactionId;
                                existingPayment.IdempotencyKey ??= idempotencyKey;
                            }
                        }
                    }

                    // Without its Admin API, Shop Pay's answer to the charge does not have the reference that its webhook uses
                    Payment? possibleDuplicate = null;
                    if (existingPayment == null && !isWebhook && string.IsNullOrEmpty(gatewayReference) &&
                        IsAlias(parameters.ProviderAlias, "shoppay"))
                    {
                        possibleDuplicate = PaymentGatewayReferences.FindPossibleDuplicate(
                            invoice,
                            await db.Payments
                                .Where(p => p.InvoiceId == parameters.InvoiceId &&
                                            p.PaymentType == PaymentType.Payment &&
                                            p.PaymentProviderAlias == parameters.ProviderAlias)
                                .ToListAsync(cancellationToken),
                            roundedPaymentAmount);
                    }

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

                        if (!IsAlias(parameters.ProviderAlias, Constants.PaymentProviders.Aliases.GiftCard))
                        {
                            await PaymentAttemptLedger.MarkPaidAsync(db, existingPayment, idempotencyKey, gatewayReference, cancellationToken);
                        }

                        // The gateway's own total also corrects a payment that was recorded too low, or as voided
                        var isRevived = parameters.IsCapturedTotal && existingPayment.CaptureStatus == PaymentCaptureStatus.Voided;
                        var isRaised = parameters.IsCapturedTotal &&
                                       existingPayment is { CaptureStatus: PaymentCaptureStatus.Captured, PaymentSuccess: true } &&
                                       roundedPaymentAmount > existingPayment.Amount;
                        if (existingPayment.PaymentType == PaymentType.Payment &&
                            parameters.CaptureStatus == PaymentCaptureStatus.Captured &&
                            (existingPayment.CaptureStatus == PaymentCaptureStatus.Authorized || isRevived || isRaised))
                        {
                            if (isRevived)
                            {
                                await NoteSecondPaymentAsync(db, invoice.Id, existingPayment, parameters.TransactionId, cancellationToken);
                            }

                            if (parameters.IsCapturedAmountUnknown &&
                                CaptureAttempts.FindOpen(invoice, existingPayment) is { SendsAmount: true } sent)
                            {
                                roundedPaymentAmount = Math.Min(roundedPaymentAmount, sent.Amount);
                            }

                            var newlyCaptured = isRaised ? roundedPaymentAmount - existingPayment.Amount : roundedPaymentAmount;
                            if (!isRaised)
                            {
                                existingPayment.AuthorizedAmount ??= existingPayment.Amount;
                            }

                            existingPayment.Amount = roundedPaymentAmount;
                            existingPayment.AmountInStoreCurrency = paymentFactory.CalculateAmountInStoreCurrency(
                                roundedPaymentAmount,
                                invoice.CurrencyCode,
                                invoice.StoreCurrencyCode,
                                invoice.PricingExchangeRate);
                            existingPayment.CaptureStatus = PaymentCaptureStatus.Captured;
                            existingPayment.DateCapturedUtc = DateTime.UtcNow;
                            existingPayment.PaymentSuccess = true;
                            if (matchedViaOriginalTransactionId &&
                                !string.IsNullOrWhiteSpace(parameters.TransactionId) &&
                                !string.Equals(existingPayment.TransactionId, parameters.TransactionId, StringComparison.Ordinal))
                            {
                                existingPayment.TransactionId = parameters.TransactionId;
                            }
                            if (parameters.PaymentResult != null)
                            {
                                existingPayment.PaymentResult = parameters.PaymentResult;
                            }
                            BackfillSettlementAndRisk(existingPayment, parameters);

                            if (invoice.IsDeleted)
                            {
                                await DeletedInvoiceRestorer.RestoreAsync(db, invoice.Id, cancellationToken);
                            }

                            if (invoice.IsCancelled || invoice.IsDeleted)
                            {
                                neededStock = await LatePaymentHandler.ApplyAsync(db, parameters.InvoiceId, existingPayment, logger, cancellationToken, heldOrders);
                            }

                            if (isRevived)
                            {
                                (await db.Invoices.FirstAsync(i => i.Id == parameters.InvoiceId, cancellationToken)).Notes.Add(new InvoiceNote
                                {
                                    DateCreated = DateTime.UtcNow,
                                    Author = "System",
                                    VisibleToCustomer = false,
                                    Description = $"{parameters.ProviderAlias} confirmed that {_currencyService.FormatAmount(roundedPaymentAmount, invoice.CurrencyCode)} was captured (transaction {existingPayment.TransactionId}). The payment was recorded as voided and counts as paid again."
                                });
                            }

                            // Clear any pending async capture marker on the invoice once settled.
                            if (invoice.ExtendedData.ContainsKey(PendingCapturesExtendedDataKey))
                            {
                                var trackedInvoiceForCapture = await db.Invoices
                                    .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken);
                                if (trackedInvoiceForCapture != null &&
                                    RemovePendingCaptureEntry(trackedInvoiceForCapture.ExtendedData, parameters.TransactionId, existingPayment.Id))
                                {
                                    trackedInvoiceForCapture.DateUpdated = DateTime.UtcNow;
                                }
                            }

                            await PaidOrderSubmission.StartAsync(db, [parameters.InvoiceId], cancellationToken);
                            await PaymentFollowUp.StartAsync(
                                db,
                                [(parameters.InvoiceId, PaymentFollowUp.CapturedEntry(existingPayment.Id, newlyCaptured))],
                                cancellationToken);
                            await db.SaveChangesAsync(cancellationToken);

                            capturedTransitionPayment = existingPayment;
                            capturedTransitionAmount = newlyCaptured;
                            result.ResultObject = existingPayment;

                            logger.LogInformation(
                                "Payment {PaymentId} ({TransactionId}) of invoice {InvoiceId} is now captured for {Amount}, {NewlyCaptured} more than before.",
                                existingPayment.Id, existingPayment.TransactionId, parameters.InvoiceId, roundedPaymentAmount, newlyCaptured);
                            return true;
                        }

                        // Backfill missing settlement or risk data (e.g., webhook arriving after sync capture)
                        var updated = BackfillSettlementAndRisk(existingPayment, parameters);
                        if (updated || db.ChangeTracker.HasChanges())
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

                    var payment = approvedPayment ?? paymentFactory.CreatePayment(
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
                        methodDisplayName: parameters.MethodDisplayName,
                        captureStatus: parameters.CaptureStatus);

                    if (approvedPayment == null)
                    {
                        payment.IdempotencyKey = idempotencyKey;
                        payment.WebhookEventId = parameters.WebhookEventId;
                        if (parameters.PaymentResult != null)
                        {
                            payment.PaymentResult = parameters.PaymentResult;
                        }

                        if (HasPaymentCreatingHandlers())
                        {
                            // Handlers see it first, when this transaction is over. Nothing was changed so far.
                            proposedPayment = payment;
                            return false;
                        }

                        approvedPayment = payment;
                    }

                    // Forget the invoice of a try that was rolled back
                    payment.Invoice = null!;

                    if (invoice.IsDeleted)
                    {
                        await DeletedInvoiceRestorer.RestoreAsync(db, invoice.Id, cancellationToken);
                    }

                    var isCancelledBefore = parameters.CaptureStatus == PaymentCaptureStatus.Authorized &&
                        CancelledAuthorizations.Contains(invoice, parameters.ProviderAlias, parameters.TransactionId);
                    if (isCancelledBefore)
                    {
                        payment.AuthorizedAmount ??= payment.Amount;
                        payment.CaptureStatus = PaymentCaptureStatus.Voided;
                        payment.PaymentSuccess = false;
                    }
                    else
                    {
                        neededStock = await LatePaymentHandler.ApplyAsync(db, parameters.InvoiceId, payment, logger, cancellationToken, heldOrders);
                    }

                    foreach (var candidateRef in allGatewayReferences)
                    {
                        await SaveGatewayReferenceAsync(db, parameters.InvoiceId, candidateRef, payment.Id, cancellationToken);
                    }

                    if (account.IsTest)
                    {
                        TestModePayments.Add(await db.Invoices.FirstAsync(i => i.Id == parameters.InvoiceId, cancellationToken), payment.Id);
                    }

                    if (account.IsAccountKnown)
                    {
                        PaymentAccounts.Add(
                            await db.Invoices.FirstAsync(i => i.Id == parameters.InvoiceId, cancellationToken), payment.Id, account.AccountStoreId);
                    }

                    if (possibleDuplicate != null)
                    {
                        await NotePossibleDuplicateAsync(db, invoice.Id, payment, possibleDuplicate, cancellationToken);
                    }
                    else if (!isCancelledBefore && IsGatewayMoney(parameters) && !IsChargeForAddedItem(invoice, idempotencyKey, parameters.TransactionId, gatewayReference))
                    {
                        await NoteSecondPaymentAsync(db, invoice.Id, payment, gatewayReference ?? parameters.TransactionId, cancellationToken);
                    }

                    if (!IsAlias(parameters.ProviderAlias, Constants.PaymentProviders.Aliases.GiftCard))
                    {
                        await PaymentAttemptLedger.MarkPaidAsync(db, payment, idempotencyKey, gatewayReference, cancellationToken);
                    }

                    if (payment.PaymentSuccess)
                    {
                        await PaidOrderSubmission.StartAsync(db, [parameters.InvoiceId], cancellationToken);
                        if (!isCancelledBefore && payment.PaymentType == PaymentType.Payment)
                        {
                            await PaymentFollowUp.StartAsync(
                                db,
                                [(parameters.InvoiceId, PaymentFollowUp.CreatedEntry(payment.Id))],
                                cancellationToken);
                        }
                    }

                    db.Payments.Add(payment);

                    try
                    {
                        await db.SaveChangesAsync(cancellationToken);

                        result.ResultObject = payment;
                        createdPayment = isCancelledBefore ? null : payment;
                        logger.LogInformation(
                            "Payment recorded: {PaymentId} for invoice {InvoiceId}, amount {Amount}, transaction {TransactionId}",
                            payment.Id, parameters.InvoiceId, parameters.Amount, parameters.TransactionId);
                    }
                    catch (DbUpdateException dbEx) when (!TransientDatabaseRetry.IsTransient(dbEx) &&
                                                         (!string.IsNullOrEmpty(parameters.TransactionId) ||
                                                          !string.IsNullOrEmpty(idempotencyKey) ||
                                                          !string.IsNullOrEmpty(parameters.WebhookEventId)))
                    {
                        // Unique constraint violation - concurrent insert detected
                        // Fetch the existing payment and return it (idempotent behavior)
                        db.ChangeTracker.Clear();
                        neededStock = [];
                        heldOrders.Clear();
                        Payment? concurrentPayment = null;

                        if (!string.IsNullOrEmpty(parameters.TransactionId))
                        {
                            concurrentPayment = await db.Payments
                                .FirstOrDefaultAsync(p => p.TransactionId == parameters.TransactionId, cancellationToken);
                        }

                        if (concurrentPayment == null && !string.IsNullOrEmpty(idempotencyKey))
                        {
                            concurrentPayment = await db.Payments
                                .FirstOrDefaultAsync(p => p.IdempotencyKey == idempotencyKey, cancellationToken);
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
                    }, cancellationToken);
                scope.Complete();
            }, logger, $"Recording a payment for invoice {parameters.InvoiceId}", cancellationToken);

            await RecordAsync();
            if (proposedPayment != null)
            {
                // Publish "Before" notification - handlers can cancel or modify
                var creatingNotification = new PaymentCreatingNotification(proposedPayment);
                if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
                {
                    result.AddErrorMessage(creatingNotification.CancelReason ?? "Payment creation cancelled");
                    return;
                }

                approvedPayment = proposedPayment;
                await RecordAsync();
            }

            if (neededStock.Count > 0)
            {
                await ReserveReopenedStockAsync(parameters.InvoiceId, neededStock);
            }
        }, cancellationToken, goOnWhenBusy: logger);

        // Clear in-flight idempotency marker as soon as the payment is durably committed,
        // before best-effort post-commit notifications run.
        if (!string.IsNullOrEmpty(idempotencyKey) && result.Success && result.ResultObject != null)
        {
            idempotencyService.CachePaymentResult(
                idempotencyKey,
                new PaymentResult
                {
                    Success = result.ResultObject.PaymentSuccess,
                    InvoiceId = result.ResultObject.InvoiceId
                });
        }

        // Publish notification AFTER scope completion using CancellationToken.None, resolved invoice store scope,
        // and fault isolation so committed payments are never reported as failed or mis-scoped (S07-03, XB-04).
        if (createdPayment != null && !parameters.DeferCreatedNotification)
        {
            await PublishPaymentCreatedNotificationAsync(createdPayment, CancellationToken.None);
        }
        else if (capturedTransitionPayment != null)
        {
            try
            {
                await HydratePaymentInvoiceAsync(capturedTransitionPayment, CancellationToken.None, forceReload: true);
                var notifyScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                    capturedTransitionPayment.Invoice?.StoreId,
                    multiStoreService,
                    CancellationToken.None);
                using var notifyStoreScope = storeContext.BeginResolvedStoreScope(notifyScopeTarget);
                await notificationPublisher.PublishAsync(
                    new PaymentCapturedNotification(capturedTransitionPayment, capturedTransitionAmount),
                    CancellationToken.None);
                await PaymentFollowUp.FinishAfterPublishAsync(
                    efCoreScopeProvider,
                    capturedTransitionPayment.InvoiceId,
                    PaymentFollowUp.CapturedEntry(capturedTransitionPayment.Id, capturedTransitionAmount),
                    logger);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error during post-commit hydration/notification for captured payment {PaymentId} on invoice {InvoiceId}. Payment remains committed.",
                    capturedTransitionPayment.Id,
                    capturedTransitionPayment.InvoiceId);
            }
        }

        if (heldOrders.Count > 0)
        {
            try
            {
                var orderStoreScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                    heldOrders[0].Order.StoreId,
                    multiStoreService,
                    CancellationToken.None);
                using var orderStoreScope = storeContext.BeginResolvedStoreScope(orderStoreScopeTarget);
                await OrderStatusChangePublisher.PublishAllAsync(
                    notificationPublisher, heldOrders, OrderStatusChangeSource.LatePayment, logger);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to announce the orders of invoice {InvoiceId} that a late payment put on hold.", parameters.InvoiceId);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task PublishPaymentCreatedNotificationAsync(
        Payment payment,
        CancellationToken cancellationToken = default)
    {
        if (payment == null)
        {
            return;
        }

        try
        {
            // Force fresh invoice hydration so callers that edited the invoice after recording the payment
            // (e.g. post-purchase upsells) publish the complete post-edit invoice graph.
            await HydratePaymentInvoiceAsync(payment, CancellationToken.None, forceReload: true);
            var notifyScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                payment.Invoice?.StoreId,
                multiStoreService,
                CancellationToken.None);
            using var notifyStoreScope = storeContext.BeginResolvedStoreScope(notifyScopeTarget);
            await notificationPublisher.PublishAsync(new PaymentCreatedNotification(payment), CancellationToken.None);
            if (payment.PaymentSuccess && payment.PaymentType == PaymentType.Payment)
            {
                await PaymentFollowUp.FinishAfterPublishAsync(
                    efCoreScopeProvider,
                    payment.InvoiceId,
                    PaymentFollowUp.CreatedEntry(payment.Id),
                    logger);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Error during post-commit hydration/notification for created payment {PaymentId} on invoice {InvoiceId}. Payment remains committed.",
                payment.Id,
                payment.InvoiceId);
        }
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment>> ProcessRefundAsync(
        ProcessRefundParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var paymentId = parameters.PaymentId;
        var amount = parameters.Amount;
        var reason = parameters.Reason;
        var idempotencyKey = PaymentIdempotencyKeyHelper.Normalize(parameters.IdempotencyKey);

        var result = new PaymentRefundResult();

        // Check idempotency if key provided
        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            if (await TryHandleExistingRefundIdempotencyAsync(idempotencyKey, paymentId, expectedInvoiceId: null, amount, result, cancellationToken))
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

        // Resolve the target invoice ID & store scope BEFORE resolving store currency or acquiring locks
        // so concurrent refunds across ALL payments on the same invoice serialize on the same invoice-level lock
        // and resolve the invoice's own store currency & gateway credentials (even under All-Stores scope).
        var targetInvoiceScope = await GetPaymentInvoiceScopeInfoAsync(paymentId, cancellationToken);
        if (!targetInvoiceScope.HasValue)
        {
            result.AddErrorMessage($"Payment '{paymentId}' not found.");
            return result;
        }

        var targetInvoiceId = targetInvoiceScope.Value.InvoiceId;
        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
            targetInvoiceScope.Value.StoreId,
            multiStoreService,
            cancellationToken);
        using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        // Resolve effective store currency inside the invoice's store scope BEFORE acquiring locks or opening DB scopes.
        var effectiveStoreCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        Payment? originalPayment = null;
        var hasProcessingMarker = false;
        var providerRefundSucceeded = false;
        var matchedConcurrentRefund = false;
        await InvoicePaymentLocks.ExecuteLockedAsync(targetInvoiceId, async () =>
        {
            try
            {
            // Re-check idempotency and acquire in-flight marker inside the per-invoice refund lock
            if (!string.IsNullOrEmpty(idempotencyKey))
            {
                if (await TryHandleExistingRefundIdempotencyAsync(idempotencyKey, paymentId, expectedInvoiceId: targetInvoiceId, amount, result, cancellationToken))
                {
                    return;
                }

                if (!await idempotencyService.TryMarkAsProcessingAsync(idempotencyKey, cancellationToken))
                {
                    result.IsOutcomeUnknown = true;
                    result.AddErrorMessage("Refund is already being processed. Please wait.");
                    return;
                }

                hasProcessingMarker = true;
            }

            // Load the original payment and invoice settlement ceiling in a short-lived read scope
            // (closed BEFORE notifications & external HTTP calls)
            decimal existingRefunds = 0m;
            decimal refundableAmount = 0m;
            string? blockedBecause = null;
            string paymentCurrency = effectiveStoreCurrency;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                (originalPayment, paymentCurrency, existingRefunds, refundableAmount) = await readScope.ExecuteWithContextAsync(async db =>
                {
                    var payment = await db.Payments
                        .AsNoTracking()
                        .Include(p => p.Invoice)
                        .Include(p => p.Refunds)
                        .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken);
                    if (payment == null)
                    {
                        return ((Payment?)null, effectiveStoreCurrency, 0m, 0m);
                    }

                    var currency = string.IsNullOrWhiteSpace(payment.CurrencyCode)
                        ? effectiveStoreCurrency
                        : payment.CurrencyCode;
                    if (RefundAttempts.FindBlocker(payment.Invoice, idempotencyKey) is { } blocker)
                    {
                        blockedBecause = RefundAttemptLedger.DescribeBlocker(blocker, blocked => _currencyService.FormatAmount(blocked, currency));
                    }
                    else if (!RefundAttempts.IsReturnRefund(idempotencyKey) &&
                             RefundAttemptLedger.FindLeftBehind(await RefundAttemptLedger.FindReturnsInProgressAsync(db, payment.InvoiceId, cancellationToken)) is { } leftBehind)
                    {
                        blockedBecause = RefundAttemptLedger.DescribeReturnLeftBehind(leftBehind);
                    }

                    var ceiling = await CalculateRefundableCeilingAsync(db, payment, currency, cancellationToken, idempotencyKey);
                    return (payment, currency, ceiling.ExistingRefunds, ceiling.RefundableAmount);
                });
                readScope.Complete();
            }

            if (originalPayment == null)
            {
                result.AddErrorMessage($"Payment '{paymentId}' not found.");
                return;
            }

            if (blockedBecause != null)
            {
                result.AddErrorMessage(blockedBecause);
                return;
            }

            if (originalPayment.PaymentType != PaymentType.Payment)
            {
                result.AddErrorMessage("Cannot refund a refund payment.");
                return;
            }

            if (!originalPayment.PaymentSuccess)
            {
                result.AddErrorMessage("Cannot refund an unsuccessful payment.");
                return;
            }

            if (originalPayment.CaptureStatus != PaymentCaptureStatus.Captured)
            {
                result.AddErrorMessage(originalPayment.CaptureStatus == PaymentCaptureStatus.Authorized
                    ? "Cannot refund an uncaptured authorization. Void the authorization instead."
                    : "Cannot refund a voided payment.");
                return;
            }

            // Calculate refund amount using currency-aware rounding
            var refundAmount = _currencyService.Round(amount ?? refundableAmount, paymentCurrency);

            if (refundAmount <= 0)
            {
                result.AddErrorMessage("Refund amount must be greater than zero.");
                return;
            }

            if (refundAmount > refundableAmount)
            {
                result.AddErrorMessage(
                    $"Refund amount ({_currencyService.FormatAmount(refundAmount, paymentCurrency)}) exceeds refundable amount ({_currencyService.FormatAmount(refundableAmount, paymentCurrency)}).");
                return;
            }

            // Re-evaluate user's refund cap authoritatively INSIDE the per-invoice refund lock
            // against the latest DB state so parallel refund requests cannot bypass cumulative caps.
            if (parameters.AuthorizingUser != null && refundAuthorizationService != null)
            {
                var authDecision = await refundAuthorizationService.AuthorizeRefundAsync(
                    new AuthorizeRefundParameters
                    {
                        User = parameters.AuthorizingUser,
                        PaymentId = paymentId,
                        RequestedAmount = refundAmount,
                        ExceptRefundKey = idempotencyKey
                    },
                    cancellationToken);

                if (!authDecision.IsAllowed)
                {
                    result.AddErrorMessage(
                        authDecision.DenialReason ?? "You are not authorized to issue a refund of this amount.");
                    return;
                }
            }

            // Get the provider to process the refund
            if (string.IsNullOrEmpty(originalPayment.PaymentProviderAlias))
            {
                result.AddErrorMessage("Payment has no provider alias. Use RecordManualRefundAsync instead.");
                return;
            }

            // Publish "Before" notification - handlers can cancel (outside DB scope)
            var refundingNotification = new PaymentRefundingNotification(originalPayment, refundAmount, reason);
            if (await notificationPublisher.PublishCancelableAsync(refundingNotification, cancellationToken))
            {
                result.AddErrorMessage(refundingNotification.CancelReason ?? "Refund cancelled");
                return;
            }

            // Also when the provider is disabled
            var (registeredProvider, accountHint) = await GetProviderOfPaymentAsync(originalPayment, cancellationToken);

            if (registeredProvider == null)
            {
                result.AddErrorMessage($"Payment provider '{originalPayment.PaymentProviderAlias}' not found.");
                return;
            }

            if (!registeredProvider.Metadata.SupportsRefunds)
            {
                result.AddErrorMessage($"Provider '{originalPayment.PaymentProviderAlias}' does not support refunds.");
                return;
            }

            if (refundAmount < refundableAmount && !registeredProvider.Metadata.SupportsPartialRefunds)
            {
                result.AddErrorMessage($"Provider '{originalPayment.PaymentProviderAlias}' does not support partial refunds.");
                return;
            }

            // From here on the refund counts as made until the gateway says otherwise
            var nowUtc = DateTime.UtcNow;
            var claim = await RefundLedger.StartAsync(
                originalPayment,
                new RefundAttempt
                {
                    Id = GuidExtensions.NewSequentialGuid,
                    PaymentId = paymentId,
                    Key = idempotencyKey ?? $"refund-{Guid.NewGuid():N}",
                    Amount = refundAmount,
                    IsPartialRefund = refundAmount < originalPayment.Amount || existingRefunds > 0,
                    Reason = reason,
                    StartedUtc = nowUtc,
                    SentUtc = nowUtc,
                    StartedBy = parameters.StartedBy ?? parameters.AuthorizingUser?.Key
                },
                registeredProvider.Metadata.SupportsRefundIdempotency,
                async (db, payment) => (await CalculateRefundableCeilingAsync(db, payment, paymentCurrency, cancellationToken, idempotencyKey)).RefundableAmount,
                claimed => _currencyService.FormatAmount(claimed, paymentCurrency),
                cancellationToken);
            if (claim.IsRecorded &&
                await TryHandleExistingRefundIdempotencyAsync(idempotencyKey!, paymentId, expectedInvoiceId: targetInvoiceId, amount, result, cancellationToken))
            {
                matchedConcurrentRefund = true;
                return;
            }

            if (claim.Attempt is not { } attempt)
            {
                result.IsOutcomeUnknown = claim.IsOutcomeUnknown;
                result.AddErrorMessage(claim.Refusal ?? "The refund could not be started.");
                return;
            }

            reason = attempt.Reason ?? reason;
            var isPartialRefund = attempt.IsPartialRefund;

            // Outside any DB scope. Leaving the page does not stop it, because the gateway may have the refund already.
            var refundRequest = new RefundRequest
            {
                PaymentId = paymentId,
                TransactionId = originalPayment.TransactionId!,
                Amount = refundAmount,
                CurrencyCode = originalPayment.CurrencyCode,
                OriginalAmount = originalPayment.Amount,
                IsPartialRefund = isPartialRefund,
                Reason = reason,
                IdempotencyKey = attempt.Key
            };
            var refundResult = await GatewayCallBudget.RunAsync(
                async token => await registeredProvider.Provider.RefundPaymentAsync(refundRequest, token) ??
                    RefundResult.Failure("The payment provider gave no answer."),
                message => RefundResult.Failure(message),
                logger,
                $"Refund of payment {paymentId}");
            if (!refundResult.Success)
            {
                if (!string.IsNullOrEmpty(idempotencyKey))
                {
                    idempotencyService.CacheRefundResult(idempotencyKey, refundResult);
                    hasProcessingMarker = false;
                }

                // A gift card and a manual payment ask no gateway, so they are always sure
                result.IsOutcomeUnknown = claim.IsRepeat || !(refundResult.IsRefused || originalPayment.PaymentProviderAlias is
                    Constants.PaymentProviders.Aliases.GiftCard or Constants.PaymentProviders.Aliases.Manual);
                await RefundLedger.FinishAsync(
                    originalPayment, attempt, result.IsOutcomeUnknown, refundResult.RefundTransactionId, _currencyService.FormatAmount(refundAmount, paymentCurrency));
                result.AddErrorMessage(result.IsOutcomeUnknown
                    ? $"It is not known yet whether the money went back: {refundResult.ErrorMessage} Check {originalPayment.PaymentProviderAlias}, and record the answer in the refund window before you refund anything else.{accountHint}"
                    : $"Provider refund failed: {refundResult.ErrorMessage}{accountHint}");
                return;
            }

            // Money has been refunded at the provider: never allow client disconnect to abort persistence,
            // and keep the in-flight processing marker active if persistence unexpectedly throws.
            providerRefundSucceeded = true;

            // The gateway has paid, so whatever happens now, nothing may be thrown: staff must know, and nobody may pay again
            try
            {
                (result.ResultObject, matchedConcurrentRefund) = await RecordSentRefundAsync(
                    originalPayment, attempt, refundResult, refundAmount, reason, isPartialRefund, effectiveStoreCurrency);
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex,
                    "{Provider} refunded {Amount} of payment {PaymentId} ({TransactionId}), but it could not be saved.",
                    originalPayment.PaymentProviderAlias, refundAmount, paymentId, refundResult.RefundTransactionId);
                await RefundLedger.FinishAsync(
                    originalPayment, attempt, isUnknown: true, refundResult.RefundTransactionId, _currencyService.FormatAmount(refundAmount, paymentCurrency));
                providerRefundSucceeded = false;
                result.IsOutcomeUnknown = true;
                result.AddErrorMessage(
                    $"{originalPayment.PaymentProviderAlias} made the refund, but it could not be saved. It counts as refunded. Record it in the refund window as refunded, and do not refund it again.");
                return;
            }

            // Clear the idempotency marker only AFTER durable persistence + scope.Complete()
            if (!string.IsNullOrEmpty(idempotencyKey))
            {
                idempotencyService.CacheRefundResult(idempotencyKey, refundResult);
                hasProcessingMarker = false;
            }

            // The gateway can report the end of a refund before it answers the request
            if (result.ResultObject is { PaymentSuccess: false } failedAlready)
            {
                ReportFailedRefund(result, failedAlready);
            }
        }
            finally
            {
                if (hasProcessingMarker && !providerRefundSucceeded)
                {
                    ClearRefundIdempotencyMarker(idempotencyKey);
                }
            }
        }, cancellationToken);

        // Publish "After" notification outside lock and scope with CancellationToken.None and fault isolation
        // Skip when reconciled against a concurrent webhook-recorded refund (which already published it).
        if (result.ResultObject != null && originalPayment != null && !matchedConcurrentRefund)
        {
            try
            {
                await HydratePaymentInvoicesAsync(originalPayment, result.ResultObject, CancellationToken.None);
                await notificationPublisher.PublishAsync(
                    new PaymentRefundedNotification(originalPayment, result.ResultObject),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error during post-commit hydration/notification for refund {RefundId} on payment {PaymentId}. Refund remains committed.",
                    result.ResultObject.Id,
                    originalPayment.Id);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Dtos.RefundPreviewDto>> PreviewRefundAsync(
        PreviewRefundParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Dtos.RefundPreviewDto>();

        // Load the original payment and invoice settlement ceiling in a short-lived read scope
        Payment? originalPayment;
        decimal existingRefunds = 0m;
        decimal refundableAmount = 0m;
        List<Return> returnsInProgress = [];
        Dictionary<Guid, string?> providerAliases = [];
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (originalPayment, existingRefunds, refundableAmount) = await scope.ExecuteWithContextAsync(async db =>
            {
                var payment = await db.Payments
                    .AsNoTracking()
                    .Include(p => p.Invoice)
                    .Include(p => p.Refunds)
                    .FirstOrDefaultAsync(p => p.Id == parameters.PaymentId, cancellationToken);
                if (payment == null)
                {
                    return ((Payment?)null, 0m, 0m);
                }

                var currency = string.IsNullOrWhiteSpace(payment.CurrencyCode)
                    ? (payment.Invoice?.CurrencyCode ?? "USD")
                    : payment.CurrencyCode;
                returnsInProgress = await RefundAttemptLedger.FindReturnsInProgressAsync(db, payment.InvoiceId, cancellationToken);
                if (RefundAttempts.GetUnanswered(payment.Invoice).Count > 0)
                {
                    providerAliases = await db.Payments
                        .Where(p => p.InvoiceId == payment.InvoiceId && p.PaymentType == PaymentType.Payment)
                        .ToDictionaryAsync(p => p.Id, p => p.PaymentProviderAlias, cancellationToken);
                }

                var ceiling = await CalculateRefundableCeilingAsync(db, payment, currency, cancellationToken, parameters.RefundKeysNotMade);
                return (payment, ceiling.ExistingRefunds, ceiling.RefundableAmount);
            });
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

        if (originalPayment.CaptureStatus != PaymentCaptureStatus.Captured)
        {
            result.AddErrorMessage(originalPayment.CaptureStatus == PaymentCaptureStatus.Authorized
                ? "Cannot refund an uncaptured authorization. Void the authorization instead."
                : "Cannot refund a voided payment.");
            return result;
        }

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
        List<Dtos.UnconfirmedRefundDto> unconfirmedRefunds = [];
        var previewStoreScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
            originalPayment.Invoice?.StoreId,
            multiStoreService,
            cancellationToken);
        using var previewStoreScope = storeContext.BeginResolvedStoreScope(previewStoreScopeTarget);
        foreach (var attempt in RefundAttempts.GetUnanswered(originalPayment.Invoice))
        {
            var alias = providerAliases.GetValueOrDefault(attempt.PaymentId);
            var provider = string.IsNullOrEmpty(alias)
                ? null
                : await providerManager.GetProviderAsync(alias, requireEnabled: false, cancellationToken);
            var nowUtc = DateTime.UtcNow;
            unconfirmedRefunds.Add(new Dtos.UnconfirmedRefundDto
            {
                Id = attempt.Id,
                PaymentId = attempt.PaymentId,
                ProviderAlias = alias,
                Amount = attempt.Amount,
                FormattedAmount = _currencyService.FormatAmount(attempt.Amount, originalPayment.CurrencyCode),
                SentUtc = attempt.StartedUtc,
                IsBeingSent = RefundAttempts.IsBeingSent(attempt, nowUtc),
                CanSendAgain = RefundAttempts.CanSendAgain(attempt, provider?.Metadata.SupportsRefundIdempotency == true, nowUtc),
                IsReturnRefund = RefundAttemptLedger.FindReturn(returnsInProgress, attempt) != null,
                NotRefundedNeedsColleague = RefundAttemptLedger.GetNotMadeRefusal(attempt, parameters.ViewingUser, refundAuthorizationService) != null
            });
        }

        if (!string.IsNullOrEmpty(originalPayment.PaymentProviderAlias))
        {
            var (registeredProvider, _) = await GetProviderOfPaymentAsync(originalPayment, cancellationToken);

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
            UnconfirmedRefunds = unconfirmedRefunds,
            UnconfirmedReturn = RefundAttemptLedger.FindLeftBehind(returnsInProgress) is { } leftBehind
                ? RefundAttemptLedger.DescribeReturnLeftBehind(leftBehind)
                : null,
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
        var details = await GetInvoicePaymentStatusDetailsAsync(invoiceId, cancellationToken);
        return details?.Status ?? InvoicePaymentStatus.Unpaid;
    }

    /// <inheritdoc />
    public async Task<PaymentStatusDetails?> GetInvoicePaymentStatusDetailsAsync(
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
            return null;
        }

        return CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = statusInfo.Payments,
            InvoiceTotal = statusInfo.InvoiceTotal,
            CurrencyCode = statusInfo.CurrencyCode
        });
    }

    /// <inheritdoc />
    public PaymentStatusDetails CalculatePaymentStatus(CalculatePaymentStatusParameters parameters)
    {
        var paymentList = parameters.Payments.ToList();
        var invoiceTotal = parameters.InvoiceTotal;
        var currencyCode = parameters.CurrencyCode;
        var invoiceTotalInStoreCurrency = parameters.InvoiceTotalInStoreCurrency;
        var storeCurrencyCode = parameters.StoreCurrencyCode;

        // Calculate totals in invoice currency - only count successful captured payments as paid
        var totalPaid = paymentList
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Payment &&
                        p.CaptureStatus == PaymentCaptureStatus.Captured)
            .Sum(p => p.Amount);

        var totalAuthorized = paymentList
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Payment &&
                        p.CaptureStatus == PaymentCaptureStatus.Authorized)
            .Sum(p => p.Amount);

        var totalRefunded = paymentList
            .Where(p => p.PaymentSuccess &&
                  (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund))
            .Sum(p => Math.Abs((decimal)p.Amount));

        var totalChargedBack = paymentList
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Chargeback)
            .Sum(p => Math.Abs((decimal)p.Amount));

        // Round to avoid floating-point precision issues using currency-aware rounding
        totalPaid = _currencyService.Round(totalPaid, currencyCode);
        totalAuthorized = _currencyService.Round(totalAuthorized, currencyCode);
        totalRefunded = _currencyService.Round(totalRefunded, currencyCode);
        totalChargedBack = _currencyService.Round(totalChargedBack, currencyCode);
        invoiceTotal = _currencyService.Round(invoiceTotal, currencyCode);

        var netPayment = totalPaid - totalRefunded - totalChargedBack;
        var providerRoundingTolerance = totalRefunded == 0m && totalChargedBack == 0m
            ? GetProviderCurrencyRoundingTolerance(paymentList, currencyCode, _currencyService)
            : 0m;
        var refundedNotOwed = Math.Min(
            RefundedMoney.GetNotOwed(paymentList, totalPaid, netPayment, parameters.InvoiceTotalBefore ?? invoiceTotal),
            Math.Max(0m, invoiceTotal - netPayment));
        var rawBalanceDue = Math.Max(0m, invoiceTotal - netPayment - refundedNotOwed);
        var settledByProviderRounding = providerRoundingTolerance > 0m &&
                                        netPayment > 0m &&
                                        rawBalanceDue > 0m &&
                                        rawBalanceDue <= providerRoundingTolerance;
        var balanceDue = settledByProviderRounding ? 0m : rawBalanceDue;
        var rawCreditDue = _currencyService.Round(Math.Max(0m, netPayment - invoiceTotal), currencyCode);
        var creditDue = providerRoundingTolerance > 0m && rawCreditDue > 0m && rawCreditDue <= providerRoundingTolerance
            ? 0m
            : rawCreditDue;
        var hasActiveDispute = paymentList.Any(p => p.IsDisputed);

        // Calculate store currency totals if store currency is provided
        decimal? storeTotalPaid = null;
        decimal? storeTotalAuthorized = null;
        decimal? storeTotalRefunded = null;
        decimal? storeTotalChargedBack = null;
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
                    .Where(p => p.PaymentSuccess &&
                                p.PaymentType == PaymentType.Payment &&
                                p.CaptureStatus == PaymentCaptureStatus.Captured)
                    .Select(ResolvePaymentStoreAmount)
                    .ToList();

                var authorizedStoreAmounts = paymentList
                    .Where(p => p.PaymentSuccess &&
                                p.PaymentType == PaymentType.Payment &&
                                p.CaptureStatus == PaymentCaptureStatus.Authorized)
                    .Select(ResolvePaymentStoreAmount)
                    .ToList();

                var refundedStoreAmounts = paymentList
                    .Where(p => p.PaymentSuccess &&
                          (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund))
                    .Select(ResolvePaymentStoreAmount)
                    .ToList();

                var chargedBackStoreAmounts = paymentList
                    .Where(p => p.PaymentSuccess &&
                                p.PaymentType == PaymentType.Chargeback)
                    .Select(ResolvePaymentStoreAmount)
                    .ToList();

                if (paidStoreAmounts.All(a => a.HasValue) &&
                    authorizedStoreAmounts.All(a => a.HasValue) &&
                    refundedStoreAmounts.All(a => a.HasValue) &&
                    chargedBackStoreAmounts.All(a => a.HasValue))
                {
                    storeTotalPaid = _currencyService.Round(paidStoreAmounts.Sum(a => a!.Value), storeCurrencyCode);
                    storeTotalAuthorized = _currencyService.Round(authorizedStoreAmounts.Sum(a => a!.Value), storeCurrencyCode);
                    storeTotalRefunded = _currencyService.Round(refundedStoreAmounts.Sum(a => Math.Abs(a!.Value)), storeCurrencyCode);
                    storeTotalChargedBack = _currencyService.Round(chargedBackStoreAmounts.Sum(a => Math.Abs(a!.Value)), storeCurrencyCode);
                    storeNetPayment = storeTotalPaid - storeTotalRefunded - storeTotalChargedBack;
                    storeBalanceDue = Math.Max(0m, storeInvoiceTotal - storeNetPayment.Value);
                    if (refundedNotOwed > 0m)
                    {
                        // The same share of what is open as in the currency of the invoice
                        storeBalanceDue = _currencyService.Round(storeBalanceDue.Value * balanceDue / (balanceDue + refundedNotOwed), storeCurrencyCode);
                    }

                    storeCreditDue = _currencyService.Round(Math.Max(0m, storeNetPayment.Value - storeInvoiceTotal), storeCurrencyCode);
                }
            }
        }

        // Determine status (based on invoice currency, not store currency)
        // Any lost chargeback surfaces ChargedBack consistently across status checks, filters,
        // dunning reminders, and statements (never falling through to PartiallyPaid or PartiallyRefunded).
        InvoicePaymentStatus status;
        if (totalChargedBack > 0)
        {
            status = InvoicePaymentStatus.ChargedBack;
        }
        else if (totalRefunded > 0 && netPayment <= 0)
        {
            status = InvoicePaymentStatus.Refunded;
        }
        else if (totalRefunded > 0 && netPayment < totalPaid)
        {
            status = InvoicePaymentStatus.PartiallyRefunded;
        }
        else if (netPayment >= invoiceTotal || settledByProviderRounding)
        {
            status = InvoicePaymentStatus.Paid;
        }
        else if (netPayment > 0)
        {
            status = InvoicePaymentStatus.PartiallyPaid;
        }
        else if (totalAuthorized > 0)
        {
            status = InvoicePaymentStatus.Authorized;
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
            TotalAuthorized = totalAuthorized,
            TotalRefunded = totalRefunded,
            TotalChargedBack = totalChargedBack,
            NetPayment = netPayment,
            BalanceDue = balanceDue,
            RefundedNotOwed = refundedNotOwed,
            CreditDue = creditDue,
            TotalPaidInStoreCurrency = storeTotalPaid,
            TotalAuthorizedInStoreCurrency = storeTotalAuthorized,
            TotalRefundedInStoreCurrency = storeTotalRefunded,
            TotalChargedBackInStoreCurrency = storeTotalChargedBack,
            NetPaymentInStoreCurrency = storeNetPayment,
            BalanceDueInStoreCurrency = storeBalanceDue,
            CreditDueInStoreCurrency = storeCreditDue,
            HasActiveDispute = hasActiveDispute,
            MaxRiskScore = maxRiskPayment?.RiskScore,
            MaxRiskScoreSource = maxRiskPayment?.RiskScoreSource,
            RiskLevel = PaymentStatusDetails.GetRiskLevel(maxRiskPayment?.RiskScore)
        };
    }

    /// <summary>
    /// Returns the maximum mandatory currency-step rounding delta for payment providers that require
    /// coarser minor-unit quantization than ISO 4217 (Stripe 3-decimal currencies rounded to 0.010;
    /// PayPal HUF/TWD rounded to whole units).
    /// </summary>
    public static decimal GetProviderCurrencyRoundingTolerance(
        IEnumerable<Payment> payments,
        string? currencyCode,
        ICurrencyService currencyService)
    {
        if (string.IsNullOrWhiteSpace(currencyCode))
        {
            return 0m;
        }

        var normalizedCurrency = currencyCode.Trim().ToUpperInvariant();
        var decimalPlaces = currencyService.GetDecimalPlaces(normalizedCurrency);
        var tolerance = 0m;

        foreach (var payment in payments)
        {
            if (!payment.PaymentSuccess || payment.PaymentType != PaymentType.Payment)
            {
                continue;
            }

            if (decimalPlaces == 3 &&
                string.Equals(payment.PaymentProviderAlias, "stripe", StringComparison.OrdinalIgnoreCase))
            {
                tolerance = Math.Max(tolerance, 0.005m);
            }
            else if ((normalizedCurrency is "HUF" or "TWD") &&
                     string.Equals(payment.PaymentProviderAlias, "paypal", StringComparison.OrdinalIgnoreCase))
            {
                tolerance = Math.Max(tolerance, 0.50m);
            }
        }

        return tolerance;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment>> RecordManualPaymentAsync(
        RecordManualPaymentParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var idempotencyKey = PaymentIdempotencyKeyHelper.Normalize(parameters.IdempotencyKey);
        var result = new CrudResult<Payment>();
        Payment? createdPayment = null;

        if (parameters.Amount <= 0)
        {
            result.AddErrorMessage("Payment amount must be greater than zero.");
            return result;
        }

        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            var existingByKey = await GetAnyPaymentByIdempotencyKeyAsync(
                idempotencyKey,
                cancellationToken);
            if (existingByKey != null)
            {
                if (existingByKey.InvoiceId != parameters.InvoiceId || existingByKey.PaymentType != PaymentType.Payment)
                {
                    logger.LogWarning(
                        "Manual payment idempotency key {Key} is already associated with invoice {ExistingInvoiceId} ({PaymentType}); rejecting for invoice {RequestedInvoiceId}.",
                        idempotencyKey, existingByKey.InvoiceId, existingByKey.PaymentType, parameters.InvoiceId);
                    result.AddErrorMessage("Idempotency key has already been used for a different invoice.");
                    return result;
                }

                result.ResultObject = existingByKey;
                return result;
            }
        }

        await EnsureStoreSettingsReadableAsync([parameters.InvoiceId], cancellationToken);

        Payment? proposedPayment = null;
        Payment? approvedPayment = null;
        await InvoicePaymentLocks.ExecuteLockedAsync(parameters.InvoiceId, async () =>
        {
            if (!string.IsNullOrEmpty(idempotencyKey))
            {
                var existingByKey = await GetAnyPaymentByIdempotencyKeyAsync(
                    idempotencyKey,
                    cancellationToken);
                if (existingByKey != null)
                {
                    if (existingByKey.InvoiceId != parameters.InvoiceId || existingByKey.PaymentType != PaymentType.Payment)
                    {
                        logger.LogWarning(
                            "Manual payment idempotency key {Key} is already associated with invoice {ExistingInvoiceId} ({PaymentType}); rejecting for invoice {RequestedInvoiceId}.",
                            idempotencyKey, existingByKey.InvoiceId, existingByKey.PaymentType, parameters.InvoiceId);
                        result.AddErrorMessage("Idempotency key has already been used for a different invoice.");
                        return;
                    }

                    result.ResultObject = existingByKey;
                    return;
                }
            }

            try
            {
                await RecordAsync();
                if (proposedPayment != null)
                {
                    // Publish "Before" notification - handlers can cancel or modify
                    var creatingNotification = new PaymentCreatingNotification(proposedPayment);
                    if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
                    {
                        result.AddErrorMessage(creatingNotification.CancelReason ?? "Payment creation cancelled");
                        return;
                    }

                    approvedPayment = proposedPayment;
                    await RecordAsync();
                }

                Task RecordAsync() => SaveWithRetryAsync(
                    result, RecordOnceAsync, $"Recording a payment of invoice {parameters.InvoiceId}", cancellationToken);

                async Task RecordOnceAsync()
                {
                    proposedPayment = null;
                    createdPayment = null;
                    if (approvedPayment != null)
                    {
                        // A failed try linked it to an invoice of its own database context
                        approvedPayment.Invoice = null!;
                    }

                    using var scope = efCoreScopeProvider.CreateScope();
                    await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        await OrderRowLock.AcquireInvoiceAsync(db, parameters.InvoiceId, cancellationToken);
                        var invoice = await db.Invoices
                            .AsNoTracking()
                            .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken);
                        if (invoice == null)
                        {
                            result.AddErrorMessage("Invoice not found.");
                            return false;
                        }

                        var existingPayments = await db.Payments
                            .AsNoTracking()
                            .Where(p => p.InvoiceId == parameters.InvoiceId && p.PaymentSuccess)
                            .ToListAsync(cancellationToken);

                        if (ManualPaymentRule.Check(invoice, existingPayments, this).Refusal is { } refusal)
                        {
                            logger.LogWarning("Refusing to record manual payment for invoice {InvoiceId}: {Reason}", parameters.InvoiceId, refusal);
                            result.AddErrorMessage(refusal);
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

                        var payment = approvedPayment ?? paymentFactory.CreateManualPayment(
                            invoiceId: parameters.InvoiceId,
                            amount: roundedManualAmount,
                            currencyCode: invoice.CurrencyCode,
                            storeCurrencyCode: invoice.StoreCurrencyCode,
                            pricingExchangeRate: invoice.PricingExchangeRate,
                            paymentMethod: normalizedMethod,
                            description: combinedDescription);

                        if (approvedPayment == null)
                        {
                            if (!string.IsNullOrEmpty(idempotencyKey))
                            {
                                payment.IdempotencyKey = idempotencyKey;
                            }

                            if (parameters.DateReceived.HasValue)
                            {
                                payment.DateCreated = ResolvePaymentReceivedTimestamp(parameters.DateReceived.Value);
                            }

                            if (HasPaymentCreatingHandlers())
                            {
                                // Handlers see it first, when this transaction is over. Nothing was changed so far.
                                proposedPayment = payment;
                                return false;
                            }
                        }

                        await PaymentAttemptLedger.MarkSettledByStaffAsync(db, payment, cancellationToken);
                        await PaidOrderSubmission.StartAsync(db, [parameters.InvoiceId], cancellationToken);
                        await PaymentFollowUp.StartAsync(
                            db,
                            [(parameters.InvoiceId, PaymentFollowUp.CreatedEntry(payment.Id))],
                            cancellationToken);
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
                }
            }
            catch (DbUpdateException ex) when (!string.IsNullOrEmpty(idempotencyKey) && !TransientDatabaseRetry.IsTransient(ex))
            {
                var existingByKey = await GetAnyPaymentByIdempotencyKeyAsync(
                    idempotencyKey,
                    cancellationToken);
                if (existingByKey == null)
                {
                    throw;
                }

                if (existingByKey.InvoiceId != parameters.InvoiceId || existingByKey.PaymentType != PaymentType.Payment)
                {
                    logger.LogWarning(
                        "Concurrent manual payment idempotency key {Key} is already associated with invoice {ExistingInvoiceId} ({PaymentType}); rejecting for invoice {RequestedInvoiceId}.",
                        idempotencyKey, existingByKey.InvoiceId, existingByKey.PaymentType, parameters.InvoiceId);
                    result.AddErrorMessage("Idempotency key has already been used for a different invoice.");
                    return;
                }

                result.ResultObject = existingByKey;
            }
        }, cancellationToken, goOnWhenBusy: logger);

        // Publish notification AFTER scope completion using CancellationToken.None, resolved invoice store scope,
        // and fault isolation (S07-03, XB-04).
        if (createdPayment != null)
        {
            try
            {
                await HydratePaymentInvoiceAsync(createdPayment, CancellationToken.None, forceReload: true);
                var notifyScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                    createdPayment.Invoice?.StoreId,
                    multiStoreService,
                    CancellationToken.None);
                using var notifyStoreScope = storeContext.BeginResolvedStoreScope(notifyScopeTarget);
                await notificationPublisher.PublishAsync(new PaymentCreatedNotification(createdPayment), CancellationToken.None);
                await PaymentFollowUp.FinishAfterPublishAsync(
                    efCoreScopeProvider,
                    createdPayment.InvoiceId,
                    PaymentFollowUp.CreatedEntry(createdPayment.Id),
                    logger);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error during post-commit hydration/notification for manual payment {PaymentId} on invoice {InvoiceId}. Payment remains committed.",
                    createdPayment.Id,
                    createdPayment.InvoiceId);
            }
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
        var idempotencyKey = PaymentIdempotencyKeyHelper.Normalize(parameters.IdempotencyKey);

        var result = new CrudResult<Payment>();

        if (!parameters.RefundRemainingBalance && amount <= 0)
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

        var targetInvoiceScope = await GetPaymentInvoiceScopeInfoAsync(paymentId, cancellationToken);
        if (!targetInvoiceScope.HasValue)
        {
            if (!string.IsNullOrEmpty(idempotencyKey))
            {
                var existingByKey = await GetAnyPaymentByIdempotencyKeyAsync(
                    idempotencyKey,
                    cancellationToken);
                if (existingByKey != null)
                {
                    logger.LogWarning(
                        "Manual refund idempotency key {Key} is already associated with payment {ExistingParentPaymentId} / invoice {ExistingInvoiceId}; rejecting for payment {RequestedPaymentId}.",
                        idempotencyKey, existingByKey.ParentPaymentId, existingByKey.InvoiceId, paymentId);
                    result.AddErrorMessage("Idempotency key has already been used for a different payment or invoice.");
                    return result;
                }
            }

            result.AddErrorMessage($"Payment '{paymentId}' not found.");
            return result;
        }

        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
            targetInvoiceScope.Value.StoreId,
            multiStoreService,
            cancellationToken);
        using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        // Resolve effective store currency inside the invoice's store scope BEFORE acquiring locks or opening DB scopes.
        var effectiveStoreCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        Payment? originalPayment = null;
        var isRepeat = false;
        await InvoicePaymentLocks.ExecuteLockedAsync(targetInvoiceScope.Value.InvoiceId, async () =>
        {
            // Staff may be recording a refund that got no clear answer from the gateway
            isRepeat = false;
            var keyToSave = idempotencyKey;
            var requestedAmount = parameters.RefundRemainingBalance ? (decimal?)null : amount;
            RefundAttempt? recordedAttempt = null;
            decimal existingRefunds = 0m;
            decimal refundableAmount = 0m;
            string paymentCurrency = effectiveStoreCurrency;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                (originalPayment, paymentCurrency, existingRefunds, refundableAmount) = await readScope.ExecuteWithContextAsync(async db =>
                {
                    var payment = await db.Payments
                        .AsNoTracking()
                        .Include(p => p.Invoice)
                        .Include(p => p.Refunds)
                        .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken);
                    if (payment == null)
                    {
                        return ((Payment?)null, effectiveStoreCurrency, 0m, 0m);
                    }

                    var currency = string.IsNullOrWhiteSpace(payment.CurrencyCode)
                        ? effectiveStoreCurrency
                        : payment.CurrencyCode;
                    recordedAttempt = parameters.RefundRemainingBalance
                        ? null
                        : RefundAttempts.FindRecordedByHand(payment.Invoice, payment.Id, _currencyService.Round(amount, currency), idempotencyKey, DateTime.UtcNow);
                    var ceiling = await CalculateRefundableCeilingAsync(db, payment, currency, cancellationToken, recordedAttempt?.Key);
                    return (payment, currency, ceiling.ExistingRefunds, ceiling.RefundableAmount);
                });
                readScope.Complete();
            }

            if (!string.IsNullOrEmpty(idempotencyKey))
            {
                var existingByKey = await GetAnyPaymentByIdempotencyKeyAsync(
                    idempotencyKey,
                    cancellationToken);
                if (existingByKey != null)
                {
                    var isMatchingRefund =
                        (existingByKey.PaymentType == PaymentType.Refund || existingByKey.PaymentType == PaymentType.PartialRefund) &&
                        existingByKey.ParentPaymentId == paymentId &&
                        (originalPayment == null || existingByKey.InvoiceId == originalPayment.InvoiceId);
                    var answeredAttempt = recordedAttempt?.Key == idempotencyKey ? recordedAttempt : null;
                    var isRecordedAnswer = isMatchingRefund && existingByKey.PaymentSuccess && Math.Abs(existingByKey.Amount) == answeredAttempt?.Amount;

                    if (answeredAttempt != null && !isRecordedAnswer)
                    {
                        // Another refund took this key. Staff answer about the one that waits, so it is saved without a key.
                        keyToSave = null;
                    }
                    else if (!isMatchingRefund)
                    {
                        logger.LogWarning(
                            "Manual refund idempotency key {Key} is already associated with payment {ExistingParentPaymentId} / invoice {ExistingInvoiceId}; rejecting for payment {RequestedPaymentId}.",
                            idempotencyKey, existingByKey.ParentPaymentId, existingByKey.InvoiceId, paymentId);
                        result.AddErrorMessage("Idempotency key has already been used for a different payment or invoice.");
                        return;
                    }
                    else
                    {
                        isRepeat = true;
                        if (TryRefuseRepeat(result, existingByKey, requestedAmount))
                        {
                            return;
                        }

                        if (answeredAttempt != null)
                        {
                            await RefundLedger.CloseAsRecordedAsync(existingByKey.InvoiceId, answeredAttempt.Id);
                        }

                        result.ResultObject = existingByKey;
                        return;
                    }
                }
            }

            if (originalPayment == null)
            {
                result.AddErrorMessage($"Payment '{paymentId}' not found.");
                return;
            }

            if (originalPayment.PaymentType != PaymentType.Payment)
            {
                result.AddErrorMessage("Cannot refund a refund payment.");
                return;
            }

            if (!originalPayment.PaymentSuccess)
            {
                result.AddErrorMessage("Cannot refund an unsuccessful payment.");
                return;
            }

            if (originalPayment.CaptureStatus != PaymentCaptureStatus.Captured)
            {
                result.AddErrorMessage(originalPayment.CaptureStatus == PaymentCaptureStatus.Authorized
                    ? "Cannot refund an uncaptured authorization. Void the authorization instead."
                    : "Cannot refund a voided payment.");
                return;
            }

            // Calculate refundable amount using currency-aware rounding
            var effectiveAmount = parameters.RefundRemainingBalance ? refundableAmount : amount;
            var roundedAmount = _currencyService.Round(effectiveAmount, paymentCurrency);
            if (roundedAmount <= 0m)
            {
                result.AddErrorMessage(parameters.RefundRemainingBalance
                    ? "Payment has no refundable balance remaining."
                    : "Refund amount must be greater than zero.");
                return;
            }

            if (roundedAmount > refundableAmount)
            {
                result.AddErrorMessage(
                    $"Refund amount ({_currencyService.FormatAmount(roundedAmount, paymentCurrency)}) exceeds refundable amount ({_currencyService.FormatAmount(refundableAmount, paymentCurrency)}).");
                return;
            }

            // Re-evaluate user's refund cap authoritatively INSIDE the per-invoice refund lock
            if (parameters.AuthorizingUser != null && refundAuthorizationService != null)
            {
                var authDecision = await refundAuthorizationService.AuthorizeRefundAsync(
                    new AuthorizeRefundParameters
                    {
                        User = parameters.AuthorizingUser,
                        PaymentId = paymentId,
                        RequestedAmount = roundedAmount,
                        ExceptRefundKey = recordedAttempt?.Key
                    },
                    cancellationToken);

                if (!authDecision.IsAllowed)
                {
                    result.AddErrorMessage(
                        authDecision.DenialReason ?? "You are not authorized to issue a refund of this amount.");
                    return;
                }
            }

            // Publish "Before" notification - handlers can cancel (outside DB scope)
            var refundingNotification = new PaymentRefundingNotification(originalPayment, roundedAmount, reason);
            if (await notificationPublisher.PublishCancelableAsync(refundingNotification, cancellationToken))
            {
                result.AddErrorMessage(refundingNotification.CancelReason ?? "Refund cancelled");
                return;
            }

            await SaveWithRetryAsync(result, SaveRefundAsync, $"Recording a refund of payment {paymentId}", cancellationToken);

            async Task SaveRefundAsync()
            {
                isRepeat = false;
                using var writeScope = efCoreScopeProvider.CreateScope();
                await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    await OrderRowLock.AcquireInvoiceAsync(db, originalPayment.InvoiceId, cancellationToken);
                    if (!string.IsNullOrEmpty(keyToSave) &&
                        await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.IdempotencyKey == keyToSave, cancellationToken) is { } recordedElsewhere)
                    {
                        // Another server recorded the same request since this one looked
                        isRepeat = true;
                        if (recordedElsewhere.ParentPaymentId != originalPayment.Id)
                        {
                            result.AddErrorMessage("Idempotency key has already been used for a different payment or invoice.");
                        }
                        else if (!TryRefuseRepeat(result, recordedElsewhere, requestedAmount))
                        {
                            result.ResultObject = recordedElsewhere;
                        }

                        return true;
                    }

                    var isPartialRefund = roundedAmount < originalPayment.Amount || existingRefunds > 0;
                    var invoice = await db.Invoices
                        .FirstOrDefaultAsync(i => i.Id == originalPayment.InvoiceId, cancellationToken);
                    var answered = RefundAttempts.GetOpen(invoice).FirstOrDefault(a => a.Id == recordedAttempt?.Id);
                    if (recordedAttempt != null && answered == null)
                    {
                        isRepeat = true;
                        result.AddErrorMessage("The payment was refunded in the meantime. Reload the order and check what can still be refunded.");
                        return true;
                    }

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

                    if (!string.IsNullOrEmpty(keyToSave))
                    {
                        refundPayment.IdempotencyKey = keyToSave;
                    }

                    if (invoice != null && answered != null)
                    {
                        RefundAttempts.Save(invoice, answered with { State = RefundAttemptState.RecordedByStaff, RefundId = refundPayment.Id });
                    }

                    await RefundedMoney.KeepAsync(db, this, invoice, refundPayment, cancellationToken);
                    db.Payments.Add(refundPayment);
                    await db.SaveChangesAsync(cancellationToken);

                    result.ResultObject = refundPayment;
                    logger.LogInformation(
                        "Manual refund recorded: {RefundId} for payment {PaymentId}, amount {Amount}, reason: {Reason}",
                        refundPayment.Id, paymentId, roundedAmount, reason);

                    return true;
                });
                writeScope.Complete();
            }
        }, cancellationToken);

        // Publish "After" notification with CancellationToken.None and fault isolation
        if (result.ResultObject != null && originalPayment != null && !isRepeat)
        {
            try
            {
                await HydratePaymentInvoicesAsync(originalPayment, result.ResultObject, CancellationToken.None);
                await notificationPublisher.PublishAsync(
                    new PaymentRefundedNotification(originalPayment, result.ResultObject),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error during post-commit hydration/notification for manual refund {RefundId} on payment {PaymentId}. Refund remains committed.",
                    result.ResultObject.Id,
                    originalPayment.Id);
            }
        }

        return result;
    }

    /// <summary>
    /// Saves again when <paramref name="saveAsync"/> lost to another database write. It must create its own scope, reset
    /// its own variables, and never call a gateway. What a failed try left in <paramref name="result"/> is taken back here.
    /// </summary>
    /// <param name="isMoneyMoved">
    /// True when a gateway has already done its part. Then a SQLite lock is tried again too.
    /// </param>
    private Task SaveWithRetryAsync<T>(
        CrudResult<T> result,
        Func<Task> saveAsync,
        string operationName,
        CancellationToken cancellationToken,
        bool isMoneyMoved = false)
    {
        var earlierMessages = result.Messages.ToList();
        var earlierObject = result.ResultObject;
        return TransientDatabaseRetry.ExecuteAsync(
            async () =>
            {
                result.Messages.Clear();
                result.Messages.AddRange(earlierMessages);
                result.ResultObject = earlierObject;
                await saveAsync();
            },
            logger,
            operationName,
            cancellationToken,
            retriesSqliteLocks: isMoneyMoved);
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

    /// <inheritdoc />
    public async Task<Payment?> GetRefundByIdempotencyKeyAsync(
        Guid paymentId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var key = PaymentIdempotencyKeyHelper.Normalize(idempotencyKey);
        return key is null
            ? null
            : await QuerySinglePaymentAsync(
                query => query
                    .Include(p => p.Invoice)
                    .Where(p => p.IdempotencyKey == key &&
                                p.ParentPaymentId == paymentId &&
                                (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund)),
                cancellationToken);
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
        var scopeInfo = await GetPaymentInvoiceScopeInfoAsync(paymentId, cancellationToken);
        return scopeInfo?.InvoiceId;
    }

    private async Task<(Guid InvoiceId, Guid? StoreId)?> GetPaymentInvoiceScopeInfoAsync(
        Guid paymentId,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var info = await scope.ExecuteWithContextAsync(async db =>
            await db.Payments
                .AsNoTracking()
                .Where(p => p.Id == paymentId)
                .Select(p => new { p.InvoiceId, StoreId = p.Invoice != null ? p.Invoice.StoreId : null })
                .FirstOrDefaultAsync(cancellationToken));
        scope.Complete();
        return info != null ? (info.InvoiceId, info.StoreId) : null;
    }

    private async Task<bool> TryHandleExistingRefundIdempotencyAsync(
        string idempotencyKey,
        Guid paymentId,
        Guid? expectedInvoiceId,
        decimal? requestedAmount,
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

            if (existingRefund != null && TryRefuseRepeat(result, existingRefund, requestedAmount))
            {
                return true;
            }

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

            if (TryRefuseRepeat(result, existingAnyByKey, requestedAmount))
            {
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
                .ApplyStoreScope(storeContext, i => i.StoreId)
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

        if (details.Status == InvoicePaymentStatus.ChargedBack)
        {
            return "This invoice has a lost chargeback and cannot accept new payments.";
        }

        if (details.Status == InvoicePaymentStatus.Refunded)
        {
            return "This invoice has been refunded and cannot accept new payments.";
        }

        if (WasPaidInFull(details) ||
            details.Status == InvoicePaymentStatus.Paid &&
            (state.Total > 0m || state.Payments.Count > 0))
        {
            return "This invoice has already been paid.";
        }

        if (details.TotalAuthorized > 0m &&
            state.Total > 0m &&
            details.TotalAuthorized >= details.BalanceDue)
        {
            return "This invoice already has an authorized payment awaiting capture.";
        }

        return null;
    }

    /// <summary>
    /// Whether the order was paid and staff gave part of the money back. Checkout must not charge that part again.
    /// </summary>
    internal static bool WasPaidInFull(PaymentStatusDetails details) =>
        details.Status == InvoicePaymentStatus.PartiallyRefunded && details.BalanceDue <= 0m;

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
            .FirstOrDefault(m => m.Alias == methodAlias || m.ReplacesAliases.Contains(methodAlias, StringComparer.OrdinalIgnoreCase));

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

        var distinctInvoiceIds = parameters.InvoiceIds.Distinct().ToList();
        await EnsureStoreSettingsReadableAsync(distinctInvoiceIds, cancellationToken);
        Dictionary<Guid, (Payment Payment, decimal BalanceDue)> proposedPayments = [];
        Dictionary<Guid, string?> refusals = [];
        var isApproved = false;
        try
        {
            await InvoicePaymentLocks.ExecuteLockedAllAsync(distinctInvoiceIds, CreatePaymentsAsync, cancellationToken);
        }
        catch (LockBusyException ex)
        {
            result.AddErrorMessage(ex.Message);
            return result;
        }

        async Task CreatePaymentsAsync()
        {
            await RunWithRetryAsync();
            foreach (var (invoiceId, (payment, _)) in proposedPayments)
            {
                // Publish "Before" notification - handlers can cancel or modify
                var creatingNotification = new PaymentCreatingNotification(payment);
                if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
                {
                    refusals[invoiceId] = creatingNotification.CancelReason;
                }
            }

            isApproved = true;
            await RunWithRetryAsync();
        }

        Task RunWithRetryAsync() => SaveWithRetryAsync(result, RunAsync, "Marking invoices as paid", cancellationToken);

        // Runs twice: first to find what is due, then to save it. Handlers run in between, outside a transaction.
        async Task RunAsync()
        {
            result.Messages.Clear();
            createdPayments.Clear();
            if (!isApproved)
            {
                proposedPayments.Clear();
            }

            foreach (var (payment, _) in proposedPayments.Values)
            {
                // A failed try linked it to an invoice of its own database context
                payment.Invoice = null!;
            }

            using (var scope = efCoreScopeProvider.CreateScope())
            {
                await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    // Load all invoices with their payments (chunked for SQL Server parameter limits)
                    var invoices = new List<Invoice>();
                    if (isApproved)
                    {
                        foreach (var id in proposedPayments.Keys.Order())
                        {
                            await OrderRowLock.AcquireInvoiceAsync(db, id, cancellationToken);
                        }
                    }

                    foreach (var chunk in distinctInvoiceIds.Chunk(500))
                    {
                        var chunkIds = chunk.ToList();
                        var batch = await db.Invoices
                            .Include(i => i.Payments)
                            .Where(i => chunkIds.Contains(i.Id) && !i.IsDeleted && !i.IsCancelled)
                            .ToListAsync(cancellationToken);
                        invoices.AddRange(batch);
                    }

                    // Track which invoices weren't found
                    var foundIds = invoices.Select(i => i.Id).ToHashSet();
                    var missingIds = distinctInvoiceIds.Where(id => !foundIds.Contains(id)).ToList();

                    foreach (var missingId in missingIds)
                    {
                        result.AddWarningMessage($"Invoice {missingId} not found, deleted, or cancelled.");
                    }

                    foreach (var invoice in invoices)
                    {
                        // Calculate outstanding balance
                        var status = CalculatePaymentStatus(new CalculatePaymentStatusParameters
                        {
                            Payments = invoice.Payments ?? [],
                            InvoiceTotal = invoice.Total,
                            CurrencyCode = invoice.CurrencyCode
                        });

                        if (status.Status == InvoicePaymentStatus.ChargedBack)
                        {
                            result.AddWarningMessage($"Invoice {invoice.InvoiceNumber} has a lost chargeback and cannot be marked as paid.");
                            continue;
                        }

                        if (status.Status == InvoicePaymentStatus.Refunded || status.BalanceDue <= 0)
                        {
                            result.AddWarningMessage($"Invoice {invoice.InvoiceNumber} has no outstanding balance.");
                            continue;
                        }

                        if (!isApproved)
                        {
                            proposedPayments[invoice.Id] = (CreatePayment(invoice, status.BalanceDue), status.BalanceDue);
                            continue;
                        }

                        if (refusals.TryGetValue(invoice.Id, out var refusal))
                        {
                            result.AddWarningMessage($"Payment for invoice {invoice.InvoiceNumber} cancelled: {refusal}");
                            continue;
                        }

                        if (!proposedPayments.TryGetValue(invoice.Id, out var proposed) || proposed.BalanceDue != status.BalanceDue)
                        {
                            result.AddWarningMessage($"Invoice {invoice.InvoiceNumber} was changed by someone else at the same moment and is not marked as paid. Please try again.");
                            continue;
                        }

                        var payment = proposed.Payment;
                        PaymentAttemptLedger.MarkSettledByStaff(invoice, payment.Id);
                        db.Payments.Add(payment);
                        createdPayments.Add(payment);
                        if (invoice.Payments?.Where(p => p.PaymentSuccess && p.CaptureStatus == PaymentCaptureStatus.Authorized).ToList() is { Count: > 0 } authorized)
                        {
                            result.AddWarningMessage(
                                $"Invoice {invoice.InvoiceNumber} still has {_currencyService.FormatAmount(authorized.Sum(p => p.AuthorizedAmount ?? p.Amount), authorized[0].CurrencyCode ?? invoice.CurrencyCode)} authorized on the customer's payment method. Void the authorization, or the money stays reserved.");
                        }

                        logger.LogInformation(
                            "Batch payment created: {PaymentId} for invoice {InvoiceId} ({InvoiceNumber}), amount {Amount}",
                            payment.Id, invoice.Id, invoice.InvoiceNumber, status.BalanceDue);
                    }

                    if (createdPayments.Count > 0)
                    {
                        await PaidOrderSubmission.StartAsync(db, createdPayments.Select(p => p.InvoiceId), cancellationToken);
                        await PaymentFollowUp.StartAsync(
                            db,
                            createdPayments.Select(p => (p.InvoiceId, PaymentFollowUp.CreatedEntry(p.Id))),
                            cancellationToken);
                        await db.SaveChangesAsync(cancellationToken);
                    }

                    return true;
                });
                scope.Complete();
            }
        }

        Payment CreatePayment(Invoice invoice, decimal balanceDue)
        {
            var normalizedMethod = PaymentFactory.NormalizeManualPaymentMethod(parameters.PaymentMethod);
            var description = !string.IsNullOrWhiteSpace(parameters.Reference)
                ? $"{normalizedMethod} - Ref: {parameters.Reference.Trim()}"
                : normalizedMethod;

            var payment = paymentFactory.CreateManualPayment(
                invoiceId: invoice.Id,
                amount: balanceDue,
                currencyCode: invoice.CurrencyCode,
                storeCurrencyCode: invoice.StoreCurrencyCode,
                pricingExchangeRate: invoice.PricingExchangeRate,
                paymentMethod: normalizedMethod,
                description: description);

            // Override the date created if custom date provided
            if (parameters.DateReceived.HasValue)
            {
                payment.DateCreated = ResolvePaymentReceivedTimestamp(parameters.DateReceived.Value);
            }

            return payment;
        }

        // Publish notifications AFTER scope completion with CancellationToken.None, resolved invoice store scope,
        // and fault isolation (S07-03, XB-04).
        foreach (var payment in createdPayments)
        {
            try
            {
                await HydratePaymentInvoiceAsync(payment, CancellationToken.None);
                var notifyScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                    payment.Invoice?.StoreId,
                    multiStoreService,
                    CancellationToken.None);
                using var notifyStoreScope = storeContext.BeginResolvedStoreScope(notifyScopeTarget);
                await notificationPublisher.PublishAsync(new PaymentCreatedNotification(payment), CancellationToken.None);
                await PaymentFollowUp.FinishAfterPublishAsync(
                    efCoreScopeProvider,
                    payment.InvoiceId,
                    PaymentFollowUp.CreatedEntry(payment.Id),
                    logger);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error during post-commit hydration/notification for batch payment {PaymentId} on invoice {InvoiceId}. Payment remains committed.",
                    payment.Id,
                    payment.InvoiceId);
            }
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

    private static string? BuildWebhookUrl(string? trustedWebsiteUrl, string? webhookPath, string? storeKey = null)
    {
        if (string.IsNullOrWhiteSpace(trustedWebsiteUrl) || string.IsNullOrWhiteSpace(webhookPath))
        {
            return null;
        }

        if (!Uri.TryCreate(trustedWebsiteUrl.Trim(), UriKind.Absolute, out var siteUri) ||
            (!string.Equals(siteUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(siteUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var origin = siteUri.GetLeftPart(UriPartial.Authority);
        var normalizedPath = webhookPath.StartsWith('/') ? webhookPath.TrimEnd('/') : $"/{webhookPath.TrimEnd('/')}";
        if (!string.IsNullOrWhiteSpace(storeKey) &&
            !string.Equals(storeKey.Trim(), "default", StringComparison.OrdinalIgnoreCase))
        {
            normalizedPath = $"{normalizedPath}/{Uri.EscapeDataString(storeKey.Trim())}";
        }

        return $"{origin}{normalizedPath}";
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment>> CapturePaymentAsync(
        CapturePaymentParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CapturePaymentResult();
        var paymentId = parameters.PaymentId;

        if (parameters.Amount.HasValue && parameters.Amount.Value <= 0m)
        {
            result.AddErrorMessage("Capture amount must be greater than zero.");
            return result;
        }

        Payment? capturedPayment = null;
        decimal actualCapturedAmount = 0m;

        var targetInvoiceScope = await GetPaymentInvoiceScopeInfoAsync(paymentId, cancellationToken);
        if (!targetInvoiceScope.HasValue)
        {
            result.AddErrorMessage($"Payment '{paymentId}' not found.");
            return result;
        }

        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
            targetInvoiceScope.Value.StoreId,
            multiStoreService,
            cancellationToken);
        using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
        var effectiveStoreCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        await InvoicePaymentLocks.ExecuteLockedAsync(targetInvoiceScope.Value.InvoiceId, async () =>
        {
            Payment? existingPayment;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                existingPayment = await readScope.ExecuteWithContextAsync(async db =>
                    await db.Payments
                        .AsNoTracking()
                        .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken));
                readScope.Complete();
            }

            if (existingPayment == null)
            {
                result.AddErrorMessage($"Payment '{paymentId}' not found.");
                return;
            }

            if (existingPayment.PaymentType != PaymentType.Payment)
            {
                result.AddErrorMessage("Only payment transactions can be captured.");
                return;
            }

            if (existingPayment.CaptureStatus == PaymentCaptureStatus.Captured && string.IsNullOrWhiteSpace(parameters.IdempotencyKey))
            {
                result.AddErrorMessage("Payment has already been captured.");
                return;
            }

            if (existingPayment.CaptureStatus == PaymentCaptureStatus.Voided)
            {
                result.AddErrorMessage("Cannot capture a voided authorization.");
                return;
            }

            if (!existingPayment.PaymentSuccess)
            {
                result.AddErrorMessage("Cannot capture an unsuccessful payment.");
                return;
            }

            var paymentCurrency = string.IsNullOrWhiteSpace(existingPayment.CurrencyCode)
                ? effectiveStoreCurrency
                : existingPayment.CurrencyCode;
            var authorizedAmount = _currencyService.Round(
                existingPayment.AuthorizedAmount ?? existingPayment.Amount,
                paymentCurrency);
            if (parameters.Amount is { } amount && _currencyService.Round(amount, paymentCurrency) is var roundedAmount)
            {
                if (roundedAmount <= 0m)
                {
                    result.AddErrorMessage("Capture amount must be greater than zero.");
                    return;
                }

                if (roundedAmount > authorizedAmount)
                {
                    result.AddErrorMessage(
                        $"Capture amount ({_currencyService.FormatAmount(roundedAmount, paymentCurrency)}) exceeds authorized amount ({_currencyService.FormatAmount(authorizedAmount, paymentCurrency)}).");
                    return;
                }
            }

            IPaymentProvider? provider = null;
            string? accountHint = null;
            if (!parameters.IsManualCapture)
            {
                (var registeredProvider, accountHint) = await GetProviderOfPaymentAsync(existingPayment, cancellationToken);
                provider = registeredProvider?.Provider;
                if (GetCaptureBlocker(existingPayment, registeredProvider) is { } providerError)
                {
                    result.AddErrorMessage(providerError);
                    return;
                }
            }

            // What may be captured is decided, and saved, before the gateway is asked
            Task<CaptureClaim> StartCaptureAsync(CaptureAttempt? nothingTaken) => Attempts.StartCaptureAsync(
                existingPayment,
                parameters,
                paymentCurrency,
                invoice => CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = invoice.Payments ?? [],
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode
                }),
                _currencyService,
                nothingTaken,
                cancellationToken);
            var claim = await StartCaptureAsync(null);
            PaymentCaptureResult? earlierResult = null;
            if (claim.Before != null)
            {
                (claim, earlierResult) = await Attempts.FollowUpCaptureAsync(
                    provider!, existingPayment, claim, paymentCurrency, StartCaptureAsync);
            }

            if (claim.Repeated != null)
            {
                result.ResultObject = existingPayment;
                if (existingPayment.CaptureStatus == PaymentCaptureStatus.Authorized)
                {
                    result.AddWarningMessage("Capture has been submitted to the payment provider and is pending settlement.");
                }

                return;
            }

            if (claim.Refusal != null)
            {
                result.AddErrorMessage(claim.Refusal);
                return;
            }

            if (claim.Warning != null)
            {
                result.AddWarningMessage(claim.Warning);
            }

            var requestedAmount = claim.Amount;
            if (earlierResult == null)
            {
                var isCancelled = true;
                try
                {
                    var capturingNotification = new PaymentCapturingNotification(existingPayment, requestedAmount);
                    isCancelled = await notificationPublisher.PublishCancelableAsync(capturingNotification, cancellationToken);
                    if (isCancelled)
                    {
                        result.AddErrorMessage(capturingNotification.CancelReason ?? "Payment capture cancelled.");
                        return;
                    }
                }
                finally
                {
                    if (isCancelled)
                    {
                        await Attempts.CancelCaptureAsync(existingPayment.InvoiceId, claim);
                    }
                }
            }

            string? captureTransactionId = null;
            var shouldReplaceTransactionId = false;
            var isPendingCapture = false;
            actualCapturedAmount = requestedAmount;

            if (provider != null)
            {
                var (captureResult, isLookedUp) = earlierResult != null
                    ? (earlierResult, true)
                    : await Attempts.SendCaptureAsync(provider, existingPayment, claim, paymentCurrency);
                if (!captureResult.Success)
                {
                    if (earlierResult == null)
                    {
                        await Attempts.FinishCaptureAsync(
                            existingPayment, claim, captureResult, isLookedUp, _currencyService.FormatAmount(requestedAmount, paymentCurrency));
                    }

                    result.IsOutcomeUnknown = provider is not IPaymentCaptureProvider || OverriddenCapture.IsUsedBy(provider);
                    result.AddErrorMessage(PaymentAttemptLedger.IsUnknown(captureResult)
                        ? $"It is not known yet whether the money was captured: {captureResult.ErrorMessage} Capture again to find out. If that does not help, check {existingPayment.PaymentProviderAlias}: if the money was captured, use Mark Captured. If not, capture or void it there, and then use Mark Captured or Mark as Voided here.{accountHint}"
                        : $"Provider capture failed: {captureResult.ErrorMessage ?? "No capture response returned."}{accountHint}");
                    return;
                }

                if (captureResult.AmountCaptured.HasValue && captureResult.AmountCaptured.Value > 0m)
                {
                    actualCapturedAmount = _currencyService.Round(captureResult.AmountCaptured.Value, paymentCurrency);
                }

                captureTransactionId = captureResult.TransactionId;
                shouldReplaceTransactionId = captureResult.ReplacePaymentTransactionId ||
                    string.Equals(existingPayment.PaymentProviderAlias, "paypal", StringComparison.OrdinalIgnoreCase);
                isPendingCapture = captureResult.IsPending;
            }

            var recordedElsewhere = 0m;

            // Once an external provider capture succeeds, never allow caller disconnect to abort persistence.
            var postCaptureCt = parameters.IsManualCapture ? cancellationToken : CancellationToken.None;

            var takenAmount = actualCapturedAmount;
            await SaveWithRetryAsync(
                result, SaveCaptureAsync, $"Saving a capture of payment {paymentId}", postCaptureCt, isMoneyMoved: !parameters.IsManualCapture);

            async Task SaveCaptureAsync()
            {
                capturedPayment = null;
                actualCapturedAmount = takenAmount;
                recordedElsewhere = 0m;
                using var writeScope = efCoreScopeProvider.CreateScope();
                await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    await OrderRowLock.AcquireInvoiceAsync(db, existingPayment.InvoiceId, postCaptureCt);
                    var tracked = await db.Payments.FirstOrDefaultAsync(p => p.Id == paymentId, postCaptureCt);
                    if (tracked == null)
                    {
                        result.AddErrorMessage($"Payment '{paymentId}' not found.");
                        return false;
                    }

                    if (tracked.CaptureStatus != PaymentCaptureStatus.Authorized)
                    {
                        // The gateway's webhook can have saved this capture already
                        if (provider != null && tracked.CaptureStatus == PaymentCaptureStatus.Captured)
                        {
                            result.ResultObject = tracked;
                            return true;
                        }

                        result.AddErrorMessage("Payment is no longer awaiting capture.");
                        return false;
                    }

                    // A webhook that named only the capture has saved it as a payment of its own
                    var recorded = provider == null || string.IsNullOrWhiteSpace(captureTransactionId)
                        ? null
                        : await db.Payments.FirstOrDefaultAsync(
                            p => p.Id != tracked.Id &&
                                 p.InvoiceId == tracked.InvoiceId &&
                                 p.TransactionId == captureTransactionId &&
                                 p.PaymentType == PaymentType.Payment &&
                                 p.CaptureStatus == PaymentCaptureStatus.Captured,
                            postCaptureCt);
                    if (recorded != null && actualCapturedAmount <= recorded.Amount)
                    {
                        await CloseRecordedAuthorizationAsync(db, tracked, recorded, claim, actualCapturedAmount, postCaptureCt);
                        result.ResultObject = recorded;
                        result.AddWarningMessage("This capture was already recorded as a payment of its own, so nothing was added.");
                        return true;
                    }

                    recordedElsewhere = recorded?.Amount ?? 0m;
                    actualCapturedAmount -= recordedElsewhere;

                    if (isPendingCapture)
                    {
                        // Asynchronous capture accepted by gateway (e.g., PayPal eCheck/review PENDING, Mollie pending,
                        // Amazon Pay CaptureInitiated): keep Payment as Authorized until settlement webhook confirms capture.
                        var pendingInvoice = await db.Invoices
                            .FirstOrDefaultAsync(i => i.Id == tracked.InvoiceId, postCaptureCt);
                        if (pendingInvoice != null)
                        {
                            var nowUtc = DateTime.UtcNow;
                            var pendingCaptureKey = !string.IsNullOrWhiteSpace(captureTransactionId)
                                ? captureTransactionId.Trim()
                                : tracked.TransactionId ?? tracked.Id.ToString("N");
                            var updatedExt = new Dictionary<string, object>(pendingInvoice.ExtendedData);
                            RecordPendingCaptureEntry(updatedExt, pendingCaptureKey, tracked.Id);
                            pendingInvoice.ExtendedData = updatedExt;
                            CaptureAttempts.SaveOutcome(pendingInvoice, claim, PaymentAttemptState.Pending, actualCapturedAmount);
                            InFlightPayment.Mark(pendingInvoice, tracked.PaymentProviderAlias, pendingCaptureKey, nowUtc);
                            pendingInvoice.Notes.Add(new InvoiceNote
                            {
                                DateCreated = nowUtc,
                                Author = "System",
                                VisibleToCustomer = false,
                                Description = $"Asynchronous capture ({pendingCaptureKey}) for {_currencyService.FormatAmount(actualCapturedAmount, paymentCurrency)} submitted to {tracked.PaymentProviderAlias}; awaiting settlement webhook before marking invoice Paid."
                            });
                            pendingInvoice.DateUpdated = nowUtc;
                            await db.SaveChangesAsync(postCaptureCt);
                        }

                        result.ResultObject = tracked;
                        result.AddWarningMessage("Capture has been submitted to the payment provider and is pending settlement.");
                        logger.LogInformation(
                            "Payment capture pending settlement: {PaymentId} for invoice {InvoiceId}, captureTransactionId={CaptureTxId}, amount={Amount}",
                            tracked.Id, tracked.InvoiceId, captureTransactionId, actualCapturedAmount);
                        return true;
                    }

                    var invoice = await db.Invoices
                        .FirstOrDefaultAsync(i => i.Id == tracked.InvoiceId, postCaptureCt);
                    if (invoice != null)
                    {
                        CaptureAttempts.SaveOutcome(invoice, claim, PaymentAttemptState.Paid, actualCapturedAmount);
                    }

                    var storeCurrency = invoice?.StoreCurrencyCode ?? effectiveStoreCurrency;
                    tracked.AuthorizedAmount ??= tracked.Amount;
                    tracked.Amount = actualCapturedAmount;
                    tracked.AmountInStoreCurrency = paymentFactory.CalculateAmountInStoreCurrency(
                        actualCapturedAmount,
                        paymentCurrency,
                        storeCurrency,
                        invoice?.PricingExchangeRate);
                    tracked.CaptureStatus = PaymentCaptureStatus.Captured;
                    tracked.DateCapturedUtc = DateTime.UtcNow;
                    tracked.PaymentSuccess = true;

                    // Gateways whose capture creates a distinct capture ID (PayPal, Buckaroo)
                    // require subsequent refunds and refund webhooks to target the capture ID.
                    if (shouldReplaceTransactionId &&
                        !string.IsNullOrWhiteSpace(captureTransactionId) &&
                        !string.Equals(tracked.TransactionId, captureTransactionId, StringComparison.Ordinal))
                    {
                        var txExists = await db.Payments.AnyAsync(
                            p => p.Id != tracked.Id && p.TransactionId == captureTransactionId,
                            postCaptureCt);
                        if (!txExists)
                        {
                            tracked.TransactionId = captureTransactionId;
                        }
                    }

                    await PaidOrderSubmission.StartAsync(db, [tracked.InvoiceId], postCaptureCt);
                    await PaymentFollowUp.StartAsync(
                        db,
                        [(tracked.InvoiceId, PaymentFollowUp.CapturedEntry(tracked.Id, actualCapturedAmount))],
                        postCaptureCt);
                    await db.SaveChangesAsync(postCaptureCt);

                    capturedPayment = tracked;
                    result.ResultObject = tracked;
                    logger.LogInformation(
                        "Payment captured: {PaymentId} for invoice {InvoiceId}, captured {Amount} (authorized {AuthorizedAmount}, manual={IsManual})",
                        tracked.Id, tracked.InvoiceId, actualCapturedAmount, tracked.AuthorizedAmount, parameters.IsManualCapture);
                    return true;
                });
                writeScope.Complete();
            }

            var capturedInTotal = actualCapturedAmount + recordedElsewhere;
            if (result.ResultObject != null && capturedInTotal < authorizedAmount)
            {
                // While the capture is still being processed, giving back the rest could stop it
                var isReleased = !isPendingCapture && await Attempts.ReleaseRemainderAsync(
                    provider, existingPayment, authorizedAmount, capturedInTotal, claim, existingPayment.TransactionId ?? string.Empty);
                var rest = _currencyService.FormatAmount(authorizedAmount - capturedInTotal, paymentCurrency);
                var message = $"{_currencyService.FormatAmount(capturedInTotal, paymentCurrency)} of the authorized {_currencyService.FormatAmount(authorizedAmount, paymentCurrency)} was captured. " +
                    (isReleased
                        ? $"The remaining {rest} is released to the customer."
                        : $"The remaining {rest} can stay reserved on the customer's account until the authorization expires. Release it at your payment provider if you will not use it.");
                result.AddWarningMessage(message);
                await Attempts.AddCaptureNoteAsync(existingPayment.InvoiceId, message);
            }
        }, cancellationToken);

        if (capturedPayment != null)
        {
            try
            {
                await HydratePaymentInvoiceAsync(capturedPayment, CancellationToken.None, forceReload: true);
                await notificationPublisher.PublishAsync(
                    new PaymentCapturedNotification(capturedPayment, actualCapturedAmount),
                    CancellationToken.None);
                await PaymentFollowUp.FinishAfterPublishAsync(
                    efCoreScopeProvider,
                    capturedPayment.InvoiceId,
                    PaymentFollowUp.CapturedEntry(capturedPayment.Id, actualCapturedAmount),
                    logger);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error during post-commit hydration/notification for captured payment {PaymentId} on invoice {InvoiceId}. Capture remains committed.",
                    capturedPayment.Id,
                    capturedPayment.InvoiceId);
            }
        }

        return result;
    }

    /// <summary>
    /// Closes an authorisation whose capture is on record as another payment, so that it is never captured again.
    /// </summary>
    private async Task CloseRecordedAuthorizationAsync(
        MerchelloDbContext db,
        Payment authorization,
        Payment recorded,
        CaptureClaim claim,
        decimal amount,
        CancellationToken cancellationToken)
    {
        authorization.AuthorizedAmount ??= authorization.Amount;
        authorization.CaptureStatus = PaymentCaptureStatus.Voided;
        authorization.PaymentSuccess = false;
        if (await db.Invoices.FirstOrDefaultAsync(i => i.Id == authorization.InvoiceId, cancellationToken) is { } invoice)
        {
            CaptureAttempts.SaveOutcome(invoice, claim, PaymentAttemptState.Paid, amount);
            RemovePendingCaptureEntry(invoice.ExtendedData, null, authorization.Id);
            invoice.Notes.Add(new InvoiceNote
            {
                DateCreated = DateTime.UtcNow,
                Author = "System",
                VisibleToCustomer = false,
                Description = $"The capture of authorization {authorization.TransactionId} is on record as payment {recorded.TransactionId}, so the authorization is closed. No money was given back."
            });
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private static string? GetCaptureBlocker(Payment payment, RegisteredPaymentProvider? provider)
    {
        if (string.IsNullOrWhiteSpace(payment.PaymentProviderAlias) ||
            string.Equals(payment.PaymentProviderAlias, "manual", StringComparison.OrdinalIgnoreCase))
        {
            return "Payment has no external provider. Use Mark Captured instead.";
        }

        if (string.IsNullOrWhiteSpace(payment.TransactionId))
        {
            return "Payment does not have a provider transaction ID for capture.";
        }

        if (provider == null)
        {
            return $"Payment provider '{payment.PaymentProviderAlias}' not found.";
        }

        return provider.Metadata.SupportsAuthAndCapture
            ? null
            : $"Provider '{payment.PaymentProviderAlias}' does not support auth-and-capture.";
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment>> VoidAuthorizationAsync(
        VoidPaymentParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Payment>();
        var paymentId = parameters.PaymentId;
        Payment? voidedPayment = null;

        var targetInvoiceScope = await GetPaymentInvoiceScopeInfoAsync(paymentId, cancellationToken);
        if (!targetInvoiceScope.HasValue)
        {
            result.AddErrorMessage($"Payment '{paymentId}' not found.");
            return result;
        }

        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
            targetInvoiceScope.Value.StoreId,
            multiStoreService,
            cancellationToken);
        using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
        await _storeSettingsService.EnsureReadableAsync(cancellationToken);

        await InvoicePaymentLocks.ExecuteLockedAsync(targetInvoiceScope.Value.InvoiceId, async () =>
        {
            Payment? existingPayment;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                existingPayment = await readScope.ExecuteWithContextAsync(async db =>
                    await db.Payments
                        .AsNoTracking()
                        .Include(p => p.Refunds)
                        .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken));
                readScope.Complete();
            }

            if (existingPayment == null)
            {
                result.AddErrorMessage($"Payment '{paymentId}' not found.");
                return;
            }

            if (existingPayment.PaymentType != PaymentType.Payment)
            {
                result.AddErrorMessage("Only payment authorizations can be voided.");
                return;
            }

            if (existingPayment.CaptureStatus == PaymentCaptureStatus.Voided)
            {
                if (parameters.AllowCapturedGiftCardReversal &&
                    string.Equals(existingPayment.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase))
                {
                    result.ResultObject = existingPayment;
                    return;
                }

                result.AddErrorMessage("Authorization has already been voided.");
                return;
            }

            var isGiftCardReversal = parameters.AllowCapturedGiftCardReversal &&
                parameters.IsManualVoid &&
                existingPayment.CaptureStatus == PaymentCaptureStatus.Captured &&
                string.Equals(existingPayment.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase);

            if (isGiftCardReversal && existingPayment.Refunds?.Any(r => r.PaymentSuccess) == true)
            {
                result.AddErrorMessage("Cannot void a gift card payment that already has refunds.");
                return;
            }

            if (existingPayment.CaptureStatus != PaymentCaptureStatus.Authorized && !isGiftCardReversal)
            {
                result.AddErrorMessage("Cannot void a captured payment. Issue a refund instead.");
                return;
            }

            if (!parameters.IsManualVoid && await Attempts.SettleBeforeVoidAsync(
                    existingPayment,
                    existingPayment.CurrencyCode ?? string.Empty,
                    async () => (await GetProviderOfPaymentAsync(existingPayment, cancellationToken)).Provider?.Provider,
                    cancellationToken) is { } voidBlocker)
            {
                result.AddErrorMessage(voidBlocker);
                return;
            }

            var voidingNotification = new PaymentVoidingNotification(existingPayment, parameters.Reason);
            if (await notificationPublisher.PublishCancelableAsync(voidingNotification, cancellationToken))
            {
                result.AddErrorMessage(voidingNotification.CancelReason ?? "Authorization void cancelled.");
                return;
            }

            if (!parameters.IsManualVoid &&
                !string.IsNullOrWhiteSpace(existingPayment.PaymentProviderAlias) &&
                !string.Equals(existingPayment.PaymentProviderAlias, "manual", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(existingPayment.TransactionId))
            {
                var (registeredProvider, accountHint) = await GetProviderOfPaymentAsync(existingPayment, cancellationToken);

                if (registeredProvider == null)
                {
                    result.AddErrorMessage(
                        $"Payment provider '{existingPayment.PaymentProviderAlias}' was not found. Use Mark as Voided if the authorization was already released in the provider dashboard.");
                    return;
                }

                PaymentVoidResult voidResult;
                try
                {
                    voidResult = await registeredProvider.Provider.VoidPaymentAsync(
                        existingPayment.TransactionId,
                        cancellationToken);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Provider void failed for payment {PaymentId}", paymentId);
                    result.AddErrorMessage($"Void processing failed: {ex.Message}");
                    return;
                }

                if (voidResult is null || !voidResult.Success)
                {
                    result.AddErrorMessage(
                        $"Provider void failed: {voidResult?.ErrorMessage ?? "No void response returned."} Use Mark as Voided if the authorization was already released in the provider dashboard.{accountHint}");
                    return;
                }
            }

            // Once provider void succeeded (or during gift-card compensation reversal), never abort persistence on disconnect.
            var postVoidCt = parameters.IsManualVoid && !isGiftCardReversal ? cancellationToken : CancellationToken.None;

            await SaveWithRetryAsync(
                result, SaveVoidAsync, $"Voiding payment {paymentId}", postVoidCt, isMoneyMoved: !parameters.IsManualVoid || isGiftCardReversal);

            async Task SaveVoidAsync()
            {
                voidedPayment = null;
                using var writeScope = efCoreScopeProvider.CreateScope();
                await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    await OrderRowLock.AcquireInvoiceAsync(db, existingPayment.InvoiceId, postVoidCt);
                    var tracked = await db.Payments.FirstOrDefaultAsync(p => p.Id == paymentId, postVoidCt);
                    if (tracked == null)
                    {
                        result.AddErrorMessage($"Payment '{paymentId}' not found.");
                        return false;
                    }

                    if (tracked.CaptureStatus == PaymentCaptureStatus.Voided &&
                        parameters.AllowCapturedGiftCardReversal &&
                        string.Equals(tracked.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase))
                    {
                        result.ResultObject = tracked;
                        return true;
                    }

                    if (tracked.CaptureStatus != PaymentCaptureStatus.Authorized && !isGiftCardReversal)
                    {
                        result.AddErrorMessage("Payment is no longer awaiting capture.");
                        return false;
                    }

                    tracked.AuthorizedAmount ??= tracked.Amount;
                    tracked.CaptureStatus = PaymentCaptureStatus.Voided;
                    tracked.PaymentSuccess = false;

                    if (!string.IsNullOrWhiteSpace(parameters.Reason))
                    {
                        var voidNote = $"Voided: {parameters.Reason.Trim()}";
                        var combined = string.IsNullOrWhiteSpace(tracked.Description)
                            ? voidNote
                            : $"{tracked.Description} | {voidNote}";
                        tracked.Description = combined.Length > 1000 ? combined[..1000] : combined;
                    }

                    await db.SaveChangesAsync(postVoidCt);

                    voidedPayment = tracked;
                    result.ResultObject = tracked;
                    logger.LogInformation(
                        "Payment voided: {PaymentId} for invoice {InvoiceId}, manual={IsManual}, giftCardReversal={IsGiftCardReversal}, reason={Reason}",
                        tracked.Id, tracked.InvoiceId, parameters.IsManualVoid, isGiftCardReversal, parameters.Reason);
                    return true;
                });
                writeScope.Complete();
            }
        }, cancellationToken);

        if (voidedPayment != null)
        {
            try
            {
                await notificationPublisher.PublishAsync(
                    new PaymentVoidedNotification(voidedPayment, parameters.Reason),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error publishing PaymentVoidedNotification for payment {PaymentId} on invoice {InvoiceId}. Void remains committed.",
                    voidedPayment.Id,
                    voidedPayment.InvoiceId);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment?>> RecordWebhookRefundAsync(
        RecordWebhookRefundParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Payment?>();
        var effectiveStoreCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        Payment? existingDuplicate = null;
        Guid? parentPaymentId = null;
        Guid? parentInvoiceId = null;

        using (var lookupScope = efCoreScopeProvider.CreateScope())
        {
            await lookupScope.ExecuteWithContextAsync<bool>(async db =>
            {
                if (!string.IsNullOrWhiteSpace(parameters.WebhookEventId))
                {
                    existingDuplicate = await db.Payments
                        .AsNoTracking()
                        .FirstOrDefaultAsync(p => p.WebhookEventId == parameters.WebhookEventId, cancellationToken);
                    if (existingDuplicate != null)
                    {
                        return true;
                    }
                }

                if (!string.IsNullOrWhiteSpace(parameters.RefundTransactionId))
                {
                    existingDuplicate = await db.Payments
                        .AsNoTracking()
                        .FirstOrDefaultAsync(
                            p => p.TransactionId == parameters.RefundTransactionId &&
                                 (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund),
                            cancellationToken);
                    if (existingDuplicate is { ParentPaymentId: { } refundedPaymentId })
                    {
                        // The event can still say something new about it
                        parentPaymentId = refundedPaymentId;
                        parentInvoiceId = existingDuplicate.InvoiceId;
                        existingDuplicate = null;
                        return true;
                    }

                    if (existingDuplicate != null)
                    {
                        return true;
                    }
                }

                var parent = await FindOriginalPaymentForWebhookAsync(
                    db,
                    parameters.ProviderAlias,
                    parameters.OriginalTransactionId,
                    parameters.RefundTransactionId,
                    parameters.InvoiceId,
                    cancellationToken,
                    alternateOriginalTransactionIds: parameters.FallbackOriginalTransactionIds);
                parentPaymentId = parent?.Id;
                parentInvoiceId = parent?.InvoiceId;
                return true;
            });
            lookupScope.Complete();
        }

        if (existingDuplicate != null)
        {
            result.ResultObject = existingDuplicate;
            result.AddWarningMessage("Refund already recorded.");
            return result;
        }

        if (!parentPaymentId.HasValue || !parentInvoiceId.HasValue)
        {
            logger.LogWarning(
                "Inbound refund webhook from {Provider} could not match an existing payment (RefundTx={RefundTx}, OriginalTx={OriginalTx}, InvoiceId={InvoiceId}).",
                parameters.ProviderAlias, parameters.RefundTransactionId, parameters.OriginalTransactionId, parameters.InvoiceId);
            if (await IsKnownInvoiceAsync(parameters.InvoiceId, cancellationToken))
            {
                // Events can arrive in the wrong order. As an error, the gateway sends the refund again after the payment.
                result.AddErrorMessage("The refunded payment is not recorded yet.");
                return result;
            }

            if (parameters.OrderLookupError is { } lookupError)
            {
                result.AddErrorMessage(lookupError);
                return result;
            }

            result.AddWarningMessage("No matching original payment found for webhook refund.");
            return result;
        }

        Payment? originalPayment = null;
        Payment? createdRefund = null;

        await InvoicePaymentLocks.ExecuteLockedAsync(parentInvoiceId.Value, () => SaveWithRetryAsync(result, async () =>
        {
            originalPayment = null;
            createdRefund = null;
            using var writeScope = efCoreScopeProvider.CreateScope();
            await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    await OrderRowLock.AcquireInvoiceAsync(db, parentInvoiceId.Value, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(parameters.WebhookEventId))
                    {
                        var dupByEvent = await db.Payments
                            .AsNoTracking()
                            .FirstOrDefaultAsync(p => p.WebhookEventId == parameters.WebhookEventId, cancellationToken);
                        if (dupByEvent != null)
                        {
                            result.ResultObject = dupByEvent;
                            result.AddWarningMessage("Refund already recorded for this webhook event.");
                            return true;
                        }
                    }

                    originalPayment = await db.Payments
                        .AsNoTracking()
                        .Include(p => p.Refunds)
                        .FirstOrDefaultAsync(p => p.Id == parentPaymentId.Value, cancellationToken);

                    if (originalPayment == null)
                    {
                        result.AddWarningMessage("Original payment no longer exists.");
                        return true;
                    }

                    if (!string.IsNullOrWhiteSpace(parameters.CurrencyCode) &&
                        !string.IsNullOrWhiteSpace(originalPayment.CurrencyCode) &&
                        !string.Equals(parameters.CurrencyCode.Trim(), originalPayment.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        logger.LogWarning(
                            "Rejecting refund webhook from {Provider} for payment {PaymentId}: webhook currency {WebhookCurrency} does not match original payment currency {OriginalCurrency}.",
                            parameters.ProviderAlias, originalPayment.Id, parameters.CurrencyCode, originalPayment.CurrencyCode);
                        result.AddErrorMessage($"Refund currency '{parameters.CurrencyCode}' does not match original payment currency '{originalPayment.CurrencyCode}'.");
                        return false;
                    }

                    // Check if a child refund already carries this provider refund transaction ID
                    // (exact match or component ID within a comma-delimited split refund such as Nets Easy).
                    if (!string.IsNullOrWhiteSpace(parameters.RefundTransactionId) &&
                        originalPayment.Refunds?.FirstOrDefault(r =>
                            MatchesRefundTransactionId(r.TransactionId, parameters.RefundTransactionId)) is { } matchedRefund)
                    {
                        // Counts as refunded again when it had failed
                        createdRefund = await ConfirmRecordedRefundAsync(db, matchedRefund.Id, parameters, cancellationToken);
                        result.ResultObject = createdRefund ?? matchedRefund;
                        result.AddWarningMessage(createdRefund == null ? "Refund already recorded." : "The failed refund was made after all.");
                        return true;
                    }

                    var invoice = await db.Invoices
                        .FirstOrDefaultAsync(i => i.Id == originalPayment.InvoiceId, cancellationToken);

                    var paymentCurrency = !string.IsNullOrWhiteSpace(originalPayment.CurrencyCode)
                        ? originalPayment.CurrencyCode
                        : (invoice?.CurrencyCode ?? effectiveStoreCurrency);
                    var storeCurrency = invoice?.StoreCurrencyCode ?? effectiveStoreCurrency;

                    if (RefundAttempts.IsKnownEvent(invoice, GetReportReference(parameters), parameters.WebhookEventId))
                    {
                        result.AddWarningMessage("Refund already recorded for this webhook event.");
                        return true;
                    }

                    var hadFailed = RefundAttempts.FindReport(invoice, parameters.RefundTransactionId) is { IsReportedMade: false, IsUnknown: false };
                    var recordedReferences = originalPayment.Refunds?.Select(r => r.TransactionId).OfType<string>().ToHashSet() ?? [];
                    var match = new RefundReportMatch();
                    if (invoice != null && parameters is { IsCumulativeAmount: false, Amount: { } reported and > 0m })
                    {
                        var roundedAmount = _currencyService.Round(reported, paymentCurrency);
                        match = RefundReportMatch.Find(invoice, originalPayment.Id, roundedAmount, parameters.RefundTransactionId, recordedReferences, isOnRecordIncluded: true);
                        if (match.Possible.Count > 0)
                        {
                            await AskWhichRefundWasMadeAsync(db, invoice, originalPayment, match, parameters, roundedAmount, cancellationToken);
                            result.AddWarningMessage("Staff have to check which refund was made.");
                            return true;
                        }
                    }

                    // Staff recorded this refund already, when its answer was lost. Now its ID at the gateway is known.
                    if (invoice != null &&
                        parameters is { RefundTransactionId: { Length: > 0 } gatewayRefundId } &&
                        match.Attempt is { State: RefundAttemptState.RecordedByStaff or RefundAttemptState.Questioned } recorded)
                    {
                        var recordedRefund = await db.Payments
                            .FirstOrDefaultAsync(p => p.Id == recorded.RefundId && p.PaymentSuccess, cancellationToken);
                        if (recordedRefund != null && hadFailed && recorded.State == RefundAttemptState.Questioned)
                        {
                            KeepQuestion(invoice, recordedRefund, parameters);
                            await db.SaveChangesAsync(cancellationToken);
                            result.ResultObject = recordedRefund;
                            result.AddWarningMessage("Staff have to check the refund.");
                            return true;
                        }

                        if (recordedRefund != null)
                        {
                            recordedRefund.TransactionId = await ResolveUniqueWebhookRefundTransactionIdAsync(
                                db,
                                gatewayRefundId,
                                originalPayment.TransactionId,
                                parameters.WebhookEventId,
                                cancellationToken);
                            recordedRefund.WebhookEventId ??= parameters.WebhookEventId;
                            RefundAttempts.MarkMade(invoice, recorded, recordedRefund);
                            SaveMadeReport(invoice, recordedRefund, parameters);
                            if (recorded.State == RefundAttemptState.Questioned)
                            {
                                NoteConfirmed(invoice, recordedRefund, parameters.ProviderAlias);
                            }

                            await db.SaveChangesAsync(cancellationToken);
                            result.ResultObject = recordedRefund;
                            result.AddWarningMessage("Refund already recorded.");
                            return true;
                        }

                        RefundAttempts.Remove(invoice, recorded.Id);
                        match = new RefundReportMatch();
                    }

                    var existingRefundsOnly = _currencyService.Round(
                        originalPayment.Refunds?
                            .Where(r => r.PaymentSuccess &&
                                        r.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
                            .Sum(r => Math.Abs(r.Amount)) ?? 0m,
                        paymentCurrency);
                    var existingAllReversals = _currencyService.Round(
                        originalPayment.Refunds?
                            .Where(r => r.PaymentSuccess &&
                                        r.PaymentType is PaymentType.Refund or PaymentType.PartialRefund or PaymentType.Chargeback)
                            .Sum(r => Math.Abs(r.Amount)) ?? 0m,
                        paymentCurrency);
                    var refundableAmount = _currencyService.Round(
                        Math.Max(0m, originalPayment.Amount - existingAllReversals),
                        paymentCurrency);

                    if (refundableAmount <= 0m)
                    {
                        logger.LogInformation(
                            "Inbound refund webhook for payment {PaymentId} skipped because payment is already fully reversed.",
                            originalPayment.Id);
                        result.AddWarningMessage("Payment is already fully refunded.");
                        var madeTwice = match.Attempt is { State: RefundAttemptState.Refused or RefundAttemptState.StatedNotMade } ? match.Attempt : null;
                        var isStatedNotMade = match.IsStatedNotMade && RefundAttempts.FindReport(invoice, GetReportReference(parameters)) is not { IsReportedMade: true };
                        if (invoice != null && parameters is { IsCumulativeAmount: false, Amount: { } amountTwice } && (madeTwice != null || hadFailed || isStatedNotMade))
                        {
                            // The customer has the money twice, and there is no room to record it
                            if (madeTwice != null)
                            {
                                RefundAttempts.Save(invoice, madeTwice with { State = RefundAttemptState.Made, GatewayReference = parameters.RefundTransactionId });
                            }

                            if (GetReportReference(parameters) is { } reference)
                            {
                                RefundAttempts.SaveReport(invoice, CreateReport(originalPayment.Id, reference, amountTwice) with { IsReportedMade = true }, parameters.WebhookEventId);
                            }

                            AddStaffNote(
                                invoice,
                                $"{parameters.ProviderAlias} now says that the refund of {_currencyService.FormatAmount(amountTwice, paymentCurrency)} ({parameters.RefundTransactionId}), which had failed or was recorded as not made, was made after all. The payment was fully refunded in the meantime, so the customer may have the money twice. Check {parameters.ProviderAlias}.");
                            await db.SaveChangesAsync(cancellationToken);
                        }

                        return true;
                    }

                    decimal refundAmount;
                    if (parameters.IsCumulativeAmount && parameters.Amount.HasValue)
                    {
                        var delta = _currencyService.Round(parameters.Amount.Value - existingRefundsOnly, paymentCurrency);
                        if (delta <= 0m)
                        {
                            logger.LogInformation(
                                "Inbound cumulative refund webhook for payment {PaymentId} ({ReportedTotal}) already accounted for by existing refunds ({ExistingRefunds}).",
                                originalPayment.Id, parameters.Amount.Value, existingRefundsOnly);
                            result.AddWarningMessage("Refund amount already accounted for.");
                            return true;
                        }

                        refundAmount = Math.Min(delta, refundableAmount);
                    }
                    else if (parameters.Amount.HasValue && parameters.Amount.Value > 0m)
                    {
                        var reportedAmount = _currencyService.Round(parameters.Amount.Value, paymentCurrency);
                        refundAmount = Math.Min(reportedAmount, refundableAmount);
                    }
                    else if (parameters.IsFullRefund)
                    {
                        refundAmount = refundableAmount;
                    }
                    else
                    {
                        logger.LogWarning(
                            "Inbound refund webhook from {Provider} for payment {PaymentId} omitted or reported a non-positive amount ({Amount}); ignoring to prevent unintended full refund.",
                            parameters.ProviderAlias, originalPayment.Id, parameters.Amount);
                        result.AddWarningMessage("Refund webhook did not report a positive refund amount.");
                        return true;
                    }

                    if (refundAmount <= 0m)
                    {
                        result.AddWarningMessage("Refund amount rounds to zero.");
                        return true;
                    }

                    var storedTransactionId = await ResolveUniqueWebhookRefundTransactionIdAsync(
                        db,
                        parameters.RefundTransactionId,
                        originalPayment.TransactionId,
                        parameters.WebhookEventId,
                        cancellationToken);

                    // A refund that was sent from here, and whose answer was lost
                    if (invoice != null && parameters.IsCumulativeAmount)
                    {
                        match = RefundReportMatch.Find(invoice, originalPayment.Id, refundAmount, parameters.RefundTransactionId, recordedReferences, isOnRecordIncluded: false);
                        if (match.Possible.Count > 0)
                        {
                            await AskWhichRefundWasMadeAsync(db, invoice, originalPayment, match, parameters, refundAmount, cancellationToken);
                            result.AddWarningMessage("Staff have to check which refund was made.");
                            return true;
                        }
                    }

                    var reportedAttempt = match.Attempt is { State: RefundAttemptState.RecordedByStaff or RefundAttemptState.Questioned } ? null : match.Attempt;
                    var answered = reportedAttempt is { State: RefundAttemptState.Open } ? reportedAttempt : null;

                    var isPartialRefund = refundAmount < originalPayment.Amount || existingAllReversals > 0m;
                    var reason = answered?.Reason ?? (string.IsNullOrWhiteSpace(parameters.Reason)
                        ? $"External refund via {parameters.ProviderAlias} webhook"
                        : parameters.Reason.Trim());

                    var refundPayment = paymentFactory.CreateRefund(
                        originalPayment: originalPayment,
                        refundAmount: refundAmount,
                        reason: reason,
                        transactionId: storedTransactionId,
                        currencyCode: paymentCurrency,
                        storeCurrencyCode: storeCurrency,
                        pricingExchangeRate: invoice?.PricingExchangeRate,
                        isPartialRefund: isPartialRefund);

                    refundPayment.IdempotencyKey = await GetFreeKeyAsync(db, reportedAttempt?.Key, cancellationToken);
                    refundPayment.WebhookEventId = parameters.WebhookEventId;
                    refundPayment.Description = $"Webhook refund ({parameters.ProviderAlias}) for payment {originalPayment.TransactionId}";
                    if (reportedAttempt != null)
                    {
                        RefundAttempts.MarkMade(invoice!, reportedAttempt, refundPayment);
                    }

                    if (invoice != null && (hadFailed || match.IsStatedNotMade || reportedAttempt is { State: RefundAttemptState.Refused or RefundAttemptState.StatedNotMade }))
                    {
                        NoteMadeAfterAll(invoice, refundPayment, parameters.ProviderAlias);
                    }

                    await RefundedMoney.KeepAsync(db, this, invoice, refundPayment, cancellationToken);
                    db.Payments.Add(refundPayment);
                    try
                    {
                        await db.SaveChangesAsync(cancellationToken);
                        createdRefund = refundPayment;
                        result.ResultObject = refundPayment;
                        logger.LogInformation(
                            "Reconciled external refund {RefundId} ({TransactionId}) for payment {PaymentId}, amount {Amount} {Currency}",
                            refundPayment.Id, storedTransactionId, originalPayment.Id, refundAmount, paymentCurrency);
                    }
                    catch (DbUpdateException ex) when (!TransientDatabaseRetry.IsTransient(ex))
                    {
                        db.ChangeTracker.Clear();
                        var concurrent = !string.IsNullOrWhiteSpace(parameters.WebhookEventId)
                            ? await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.WebhookEventId == parameters.WebhookEventId, cancellationToken)
                            : await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.TransactionId == storedTransactionId, cancellationToken);

                        if (concurrent == null)
                        {
                            throw;
                        }

                        result.ResultObject = concurrent;
                        result.AddWarningMessage("Refund already recorded concurrently.");
                    }

                    return true;
                });
            writeScope.Complete();
        }, $"Recording a refund that {parameters.ProviderAlias} reported", cancellationToken), cancellationToken);

        if (createdRefund != null && originalPayment != null)
        {
            try
            {
                await HydratePaymentInvoicesAsync(originalPayment, createdRefund, CancellationToken.None);
                await notificationPublisher.PublishAsync(
                    new PaymentRefundedNotification(originalPayment, createdRefund),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error during post-commit hydration/notification for webhook refund {RefundId} on payment {PaymentId}. Refund remains committed.",
                    createdRefund.Id,
                    originalPayment.Id);
            }
        }

        return result;
    }

    private async Task<bool> IsKnownInvoiceAsync(Guid? invoiceId, CancellationToken cancellationToken)
    {
        if (invoiceId is not { } id || id == Guid.Empty)
        {
            return false;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var isKnown = await scope.ExecuteWithContextAsync(async db => await db.Invoices.AnyAsync(i => i.Id == id, cancellationToken));
        scope.Complete();
        return isKnown;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment?>> RecordPaymentDisputeAsync(
        RecordPaymentDisputeParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Payment?>();
        Payment? updatedPayment = null;
        Payment? reversedChargeback = null;
        string? previousDisputeStatus = null;
        var wasNeverOpened = false;

        // Resolve invoice ID up front so we can serialize dispute mutations under the per-invoice lock
        var lockInvoiceId = parameters.InvoiceId;
        if (!lockInvoiceId.HasValue)
        {
            using var lookupScope = efCoreScopeProvider.CreateScope();
            var lookupPayment = await lookupScope.ExecuteWithContextAsync(async db =>
                await FindOriginalPaymentForWebhookAsync(
                    db,
                    parameters.ProviderAlias,
                    parameters.OriginalTransactionId,
                    parameters.DisputeId,
                    parameters.InvoiceId,
                    cancellationToken,
                    trackEntity: false,
                    alternateOriginalTransactionIds: parameters.FallbackOriginalTransactionIds));
            lookupScope.Complete();
            lockInvoiceId = lookupPayment?.InvoiceId;
        }

        await InvoicePaymentLocks.ExecuteLockedAsync(lockInvoiceId ?? Guid.Empty, () => SaveWithRetryAsync(result, async () =>
        {
            updatedPayment = null;
            reversedChargeback = null;
            previousDisputeStatus = null;
            wasNeverOpened = false;
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    if (lockInvoiceId is { } lockedInvoiceId)
                    {
                        await OrderRowLock.AcquireInvoiceAsync(db, lockedInvoiceId, cancellationToken);
                    }

                    var payment = await FindOriginalPaymentForWebhookAsync(
                        db,
                        parameters.ProviderAlias,
                        parameters.OriginalTransactionId,
                        parameters.DisputeId,
                        parameters.InvoiceId,
                        cancellationToken,
                        trackEntity: true,
                        alternateOriginalTransactionIds: parameters.FallbackOriginalTransactionIds);

                    if (payment == null)
                    {
                        logger.LogWarning(
                            "Inbound dispute webhook from {Provider} could not match an existing payment (DisputeId={DisputeId}, OriginalTx={OriginalTx}, InvoiceId={InvoiceId}).",
                            parameters.ProviderAlias, parameters.DisputeId, parameters.OriginalTransactionId, parameters.InvoiceId);
                        if (parameters.OrderLookupError is { } lookupError)
                        {
                            result.AddErrorMessage(lookupError);
                        }
                        else
                        {
                            result.AddWarningMessage("No matching payment found for dispute webhook.");
                        }

                        return true;
                    }

                    var owningInvoice = await db.Invoices.FirstOrDefaultAsync(
                        i => i.Id == payment.InvoiceId,
                        cancellationToken);
                    var disputeIdNormalized = string.IsNullOrWhiteSpace(parameters.DisputeId)
                        ? null
                        : parameters.DisputeId.Trim();
                    var history = owningInvoice != null && disputeIdNormalized != null
                        ? DisputeHistory.Read(owningInvoice.ExtendedData, payment.Id, disputeIdNormalized)
                        : null;
                    var outcome = parameters.IsResolved
                        ? (string.IsNullOrWhiteSpace(parameters.Outcome) ? "resolved" : parameters.Outcome.Trim())
                        : null;
                    var normalizedOutcome = outcome != null
                        ? (outcome.Length > 100 ? outcome[..100] : outcome)
                        : null;
                    var isLost = IsLostDisputeOutcome(normalizedOutcome);
                    var chargebackTxId = GetChargebackTransactionId(payment, disputeIdNormalized);
                    var earlierChargebacks = isLost || IsWonDisputeOutcome(normalizedOutcome)
                        ? await GetChargebacksOfDisputeAsync(db, payment.Id, chargebackTxId, cancellationToken)
                        : [];
                    Payment? pendingChargebackPayment = null;

                    if (parameters.IsResolved)
                    {
                        // Won after it was lost. Earlier versions kept the chargeback, so a repeat can still take it back.
                        var chargebackToReverse = isLost ? null : earlierChargebacks.FirstOrDefault(p => p.PaymentSuccess);
                        var alreadyResolved = history is { IsEmpty: false }
                            ? history.IsKnown(normalizedOutcome!, parameters.OccurredAtUtc) &&
                              !(chargebackToReverse != null && history.IsLast(normalizedOutcome!))
                            : !payment.IsDisputed &&
                              chargebackToReverse == null &&
                              string.Equals(payment.DisputeStatus, normalizedOutcome, StringComparison.OrdinalIgnoreCase);
                        if (alreadyResolved)
                        {
                            if (history?.KeepLaterTime(normalizedOutcome!, parameters.OccurredAtUtc) == true)
                            {
                                await db.SaveChangesAsync(cancellationToken);
                            }

                            result.ResultObject = payment;
                            logger.LogInformation(
                                "Dispute resolution already recorded for payment {PaymentId} (Outcome={Outcome}); skipping duplicate update and notification.",
                                payment.Id, normalizedOutcome);
                            return true;
                        }

                        previousDisputeStatus = payment.IsDisputed
                            ? "open"
                            : (string.IsNullOrWhiteSpace(payment.DisputeStatus) ? "open" : payment.DisputeStatus);
                        wasNeverOpened = isLost &&
                                         !payment.IsDisputed &&
                                         (history is { IsEmpty: false } ? !history.WasOpened : string.IsNullOrWhiteSpace(payment.DisputeStatus));
                        payment.IsDisputed = false;
                        payment.DisputeStatus = normalizedOutcome;
                        payment.DateDisputedUtc ??= DateTime.UtcNow;

                        if (chargebackToReverse != null)
                        {
                            ReverseChargeback(chargebackToReverse, owningInvoice, disputeIdNormalized);
                            reversedChargeback = chargebackToReverse;
                        }

                        if (string.Equals(normalizedOutcome, "resolved_unknown", StringComparison.OrdinalIgnoreCase))
                        {
                            logger.LogWarning(
                                "Dispute {DisputeId} on payment {PaymentId} (InvoiceId={InvoiceId}, Provider={Provider}) resolved with an unrecognised outcome; skipping automatic chargeback debit and flagging for manual review.",
                                parameters.DisputeId,
                                payment.Id,
                                payment.InvoiceId,
                                parameters.ProviderAlias);

                            if (owningInvoice != null)
                            {
                                owningInvoice.Notes.Add(new InvoiceNote
                                {
                                    DateCreated = DateTime.UtcNow,
                                    Author = "System",
                                    VisibleToCustomer = false,
                                    Description = $"Payment dispute {disputeIdNormalized ?? payment.Id.ToString("N")} via {parameters.ProviderAlias} closed with an unrecognised outcome. No automatic chargeback debit was recorded; please review in the payment provider dashboard."
                                });
                            }
                        }
                        else if (isLost &&
                            payment.PaymentSuccess &&
                            payment.PaymentType == PaymentType.Payment &&
                            payment.CaptureStatus == PaymentCaptureStatus.Captured)
                        {
                            var invoiceCurrency = !string.IsNullOrWhiteSpace(owningInvoice?.CurrencyCode)
                                ? owningInvoice.CurrencyCode
                                : (!string.IsNullOrWhiteSpace(payment.CurrencyCode) ? payment.CurrencyCode : _settings.StoreCurrencyCode);
                            var storeCurrencyCode = !string.IsNullOrWhiteSpace(owningInvoice?.StoreCurrencyCode)
                                ? owningInvoice.StoreCurrencyCode
                                : _settings.StoreCurrencyCode;

                            var rawIdempotencyKey = $"chargeback:{payment.Id:N}:{(disputeIdNormalized ?? chargebackTxId)}";
                            var chargebackIdempotencyKey = rawIdempotencyKey.Length > 256
                                ? rawIdempotencyKey[..256]
                                : rawIdempotencyKey;
                            if (earlierChargebacks.Count(p => !p.PaymentSuccess) is > 0 and var reversedCount)
                            {
                                // Lost again after it was won
                                chargebackTxId += $"{RepeatedChargebackSeparator}{reversedCount + 1}";
                                chargebackIdempotencyKey += $"{RepeatedChargebackSeparator}{reversedCount + 1}";
                            }

                            var webhookEventId = string.IsNullOrWhiteSpace(parameters.WebhookEventId)
                                ? null
                                : (parameters.WebhookEventId.Trim().Length > 255
                                    ? parameters.WebhookEventId.Trim()[..255]
                                    : parameters.WebhookEventId.Trim());

                            var duplicateChargebackExists = await db.Payments
                                .AsNoTracking()
                                .AnyAsync(
                                    p => p.TransactionId == chargebackTxId ||
                                         p.IdempotencyKey == chargebackIdempotencyKey ||
                                         (webhookEventId != null && p.WebhookEventId == webhookEventId),
                                    cancellationToken);

                            if (!duplicateChargebackExists)
                            {
                                var existingChildReversals = await db.Payments
                                    .AsNoTracking()
                                    .Where(p => p.ParentPaymentId == payment.Id &&
                                                p.PaymentSuccess &&
                                                (p.PaymentType == PaymentType.Refund ||
                                                 p.PaymentType == PaymentType.PartialRefund ||
                                                 p.PaymentType == PaymentType.Chargeback))
                                    .Select(p => p.Amount)
                                    .ToListAsync(cancellationToken);

                                var alreadyReversed = _currencyService.Round(
                                    existingChildReversals.Sum(Math.Abs),
                                    invoiceCurrency);
                                var remainingReversible = Math.Max(
                                    0m,
                                    _currencyService.Round(payment.Amount - alreadyReversed, invoiceCurrency));

                                decimal requestedAmount;
                                if (parameters.Amount is > 0m)
                                {
                                    var disputeCurrency = parameters.CurrencyCode?.Trim();
                                    if (string.IsNullOrWhiteSpace(disputeCurrency) ||
                                        string.Equals(disputeCurrency, invoiceCurrency, StringComparison.OrdinalIgnoreCase))
                                    {
                                        requestedAmount = parameters.Amount.Value;
                                    }
                                    else if (!string.IsNullOrWhiteSpace(payment.SettlementCurrencyCode) &&
                                             string.Equals(disputeCurrency, payment.SettlementCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                                             payment.SettlementAmount is > 0m)
                                    {
                                        requestedAmount = payment.Amount * (parameters.Amount.Value / payment.SettlementAmount.Value);
                                    }
                                    else if (owningInvoice != null &&
                                             !string.IsNullOrWhiteSpace(owningInvoice.StoreCurrencyCode) &&
                                             string.Equals(disputeCurrency, owningInvoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                                             owningInvoice.PricingExchangeRate is > 0m)
                                    {
                                        requestedAmount = Math.Min(
                                            _currencyService.Round(parameters.Amount.Value / owningInvoice.PricingExchangeRate.Value, invoiceCurrency),
                                            remainingReversible);
                                    }
                                    else
                                    {
                                        logger.LogWarning(
                                            "Lost dispute currency {DisputeCurrency} differs from payment currency {PaymentCurrency} for payment {PaymentId} (DisputeId={DisputeId}); defaulting chargeback debit to remaining reversible payment amount {RemainingAmount}.",
                                            disputeCurrency,
                                            invoiceCurrency,
                                            payment.Id,
                                            parameters.DisputeId,
                                            remainingReversible);
                                        requestedAmount = remainingReversible;
                                    }
                                }
                                else
                                {
                                    requestedAmount = remainingReversible;
                                }

                                var chargebackAmount = Math.Min(
                                    _currencyService.Round(requestedAmount, invoiceCurrency),
                                    remainingReversible);

                                if (chargebackAmount > 0m)
                                {
                                    var chargebackPayment = paymentFactory.CreateChargeback(
                                        originalPayment: payment,
                                        chargebackAmount: chargebackAmount,
                                        reason: !string.IsNullOrWhiteSpace(parameters.Reason) ? parameters.Reason : payment.DisputeReason,
                                        transactionId: chargebackTxId,
                                        currencyCode: invoiceCurrency,
                                        storeCurrencyCode: storeCurrencyCode,
                                        pricingExchangeRate: owningInvoice?.PricingExchangeRate,
                                        disputeId: disputeIdNormalized,
                                        webhookEventId: webhookEventId,
                                        idempotencyKey: chargebackIdempotencyKey);

                                    db.Payments.Add(chargebackPayment);
                                    pendingChargebackPayment = chargebackPayment;

                                    logger.LogWarning(
                                        "Recorded lost chargeback ledger debit {ChargebackPaymentId} of {Amount} {Currency} for payment {PaymentId} (InvoiceId={InvoiceId}, DisputeId={DisputeId}).",
                                        chargebackPayment.Id,
                                        chargebackAmount,
                                        invoiceCurrency,
                                        payment.Id,
                                        payment.InvoiceId,
                                        parameters.DisputeId);
                                }
                            }
                        }
                    }
                    else
                    {
                        // Never allow a replayed DisputeOpened webhook to re-open a dispute that is already open or already resolved.
                        if ((payment.IsDisputed &&
                             string.Equals(payment.DisputeStatus, "open", StringComparison.OrdinalIgnoreCase)) ||
                            history is { WasOpened: true } or { WasResolved: true } ||
                            (disputeIdNormalized == null && !payment.IsDisputed && !string.IsNullOrWhiteSpace(payment.DisputeStatus)))
                        {
                            result.ResultObject = payment;
                            logger.LogInformation(
                                "Dispute event already recorded or resolved for payment {PaymentId} (DisputeId={DisputeId}, Status={Status}); skipping duplicate update and notification.",
                                payment.Id, parameters.DisputeId, payment.DisputeStatus);
                            return true;
                        }

                        payment.IsDisputed = true;
                        payment.DisputeStatus = "open";
                        payment.DateDisputedUtc = DateTime.UtcNow;
                    }

                    if (!parameters.IsResolved || wasNeverOpened)
                    {
                        history?.AddOpened();
                    }

                    if (normalizedOutcome != null)
                    {
                        history?.AddOutcome(normalizedOutcome, parameters.OccurredAtUtc);
                    }

                    if (!string.IsNullOrWhiteSpace(parameters.Reason))
                    {
                        var trimmedReason = parameters.Reason.Trim();
                        payment.DisputeReason = trimmedReason.Length > 500 ? trimmedReason[..500] : trimmedReason;
                    }

                    try
                    {
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    catch (DbUpdateException dbEx) when (pendingChargebackPayment != null &&
                                                         !TransientDatabaseRetry.IsTransient(dbEx))
                    {
                        var existingChargeback = await db.Payments
                            .AsNoTracking()
                            .FirstOrDefaultAsync(
                                p => p.IdempotencyKey == pendingChargebackPayment.IdempotencyKey ||
                                     p.TransactionId == pendingChargebackPayment.TransactionId,
                                cancellationToken);
                        if (existingChargeback == null)
                        {
                            throw;
                        }

                        // Another process inserted the same chargeback row concurrently; detach duplicate and save parent state
                        db.Entry(pendingChargebackPayment).State = EntityState.Detached;
                        await db.SaveChangesAsync(cancellationToken);
                        logger.LogInformation(
                            "Concurrent chargeback debit {ChargebackId} already persisted for payment {PaymentId} (DisputeId={DisputeId}); preserved idempotency.",
                            existingChargeback.Id,
                            payment.Id,
                            parameters.DisputeId);
                    }

                    updatedPayment = payment;
                    result.ResultObject = payment;

                    logger.LogWarning(
                        "Dispute {State} for payment {PaymentId} (InvoiceId={InvoiceId}, DisputeId={DisputeId}, Status={Status}, Reason={Reason})",
                        parameters.IsResolved ? "resolved" : "opened",
                        payment.Id,
                        payment.InvoiceId,
                        parameters.DisputeId,
                        payment.DisputeStatus,
                        payment.DisputeReason);
                    return true;
                });
            scope.Complete();
        }, $"Recording a dispute that {parameters.ProviderAlias} reported", cancellationToken), cancellationToken);

        if (updatedPayment != null)
        {
            try
            {
                // Some gateways only tell about a dispute when the money is gone. Orders are then held all the same.
                if (!parameters.IsResolved || wasNeverOpened)
                {
                    await notificationPublisher.PublishAsync(
                        new PaymentDisputeOpenedNotification(
                            updatedPayment,
                            parameters.DisputeId,
                            parameters.Reason,
                            parameters.Amount),
                        CancellationToken.None);
                }

                if (parameters.IsResolved)
                {
                    await notificationPublisher.PublishAsync(
                        new PaymentDisputeResolvedNotification(
                            updatedPayment,
                            parameters.DisputeId,
                            updatedPayment.DisputeStatus,
                            parameters.Amount)
                        {
                            ReversedChargeback = reversedChargeback,
                            PreviousStatus = previousDisputeStatus
                        },
                        CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error publishing dispute notification for payment {PaymentId}. Dispute state remains committed.",
                    updatedPayment.Id);
            }
        }

        return result;
    }

    private static List<string> ReadBoundedStringSet(Dictionary<string, object> extendedData, string key)
    {
        if (!extendedData.TryGetValue(key, out var raw))
        {
            return [];
        }

        var text = raw?.UnwrapJsonElement()?.ToString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(text) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void RecordBoundedStringSetEntry(
        Dictionary<string, object> extendedData,
        string key,
        List<string> existing,
        string entry,
        int maxEntries = 25)
    {
        if (!existing.Contains(entry, StringComparer.Ordinal))
        {
            existing.Add(entry);
            while (existing.Count > maxEntries)
            {
                existing.RemoveAt(0);
            }
        }

        extendedData[key] = JsonSerializer.Serialize(existing);
    }

    /// <inheritdoc />
    public async Task<CrudResult<Payment?>> RecordPaymentFailureAsync(
        RecordPaymentFailureParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Payment?>();
        Payment? voidedAuthorizedPayment = null;
        var wasCapturedBefore = false;
        var isDuplicateFailureWebhook = false;
        Guid? resolvedInvoiceId = parameters.InvoiceId;
        var failureWebhookKey = !string.IsNullOrWhiteSpace(parameters.WebhookEventId)
            ? $"{parameters.ProviderAlias.Trim().ToLowerInvariant()}:{parameters.WebhookEventId.Trim()}"
            : null;

        if (!resolvedInvoiceId.HasValue &&
            (!string.IsNullOrWhiteSpace(parameters.TransactionId) || !string.IsNullOrWhiteSpace(parameters.OriginalTransactionId)))
        {
            using var lookupScope = efCoreScopeProvider.CreateScope();
            var matchedLookup = await lookupScope.ExecuteWithContextAsync(async db =>
            {
                if (!string.IsNullOrWhiteSpace(parameters.TransactionId))
                {
                    var byTx = await db.Payments
                        .AsNoTracking()
                        .Where(p => p.TransactionId == parameters.TransactionId &&
                                    p.PaymentType == PaymentType.Payment &&
                                    (string.IsNullOrWhiteSpace(parameters.ProviderAlias) ||
                                     p.PaymentProviderAlias == parameters.ProviderAlias))
                        .Select(p => (Guid?)p.InvoiceId)
                        .FirstOrDefaultAsync(cancellationToken);
                    if (byTx.HasValue)
                    {
                        return byTx;
                    }
                }

                if (!string.IsNullOrWhiteSpace(parameters.OriginalTransactionId))
                {
                    return await db.Payments
                        .AsNoTracking()
                        .Where(p => p.TransactionId == parameters.OriginalTransactionId &&
                                    p.PaymentType == PaymentType.Payment &&
                                    (string.IsNullOrWhiteSpace(parameters.ProviderAlias) ||
                                     p.PaymentProviderAlias == parameters.ProviderAlias))
                        .Select(p => (Guid?)p.InvoiceId)
                        .FirstOrDefaultAsync(cancellationToken);
                }

                return (Guid?)null;
            });
            lookupScope.Complete();
            resolvedInvoiceId = matchedLookup;
        }

        await InvoicePaymentLocks.ExecuteLockedAsync(resolvedInvoiceId ?? Guid.Empty, () => SaveWithRetryAsync(result, async () =>
        {
            voidedAuthorizedPayment = null;
            wasCapturedBefore = false;
            isDuplicateFailureWebhook = false;
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    if (resolvedInvoiceId is { } lockedInvoiceId)
                    {
                        await OrderRowLock.AcquireInvoiceAsync(db, lockedInvoiceId, cancellationToken);
                    }

                    Payment? matched = null;
                    var matchedViaPendingCapture = false;
                    if (!string.IsNullOrWhiteSpace(parameters.TransactionId))
                    {
                        matched = await db.Payments.FirstOrDefaultAsync(
                            p => p.TransactionId == parameters.TransactionId &&
                                 p.PaymentType == PaymentType.Payment &&
                                 (string.IsNullOrWhiteSpace(parameters.ProviderAlias) ||
                                  p.PaymentProviderAlias == parameters.ProviderAlias),
                            cancellationToken);
                    }

                    if (matched == null && !string.IsNullOrWhiteSpace(parameters.OriginalTransactionId))
                    {
                        matched = await db.Payments.FirstOrDefaultAsync(
                            p => p.TransactionId == parameters.OriginalTransactionId &&
                                 p.PaymentType == PaymentType.Payment &&
                                 (string.IsNullOrWhiteSpace(parameters.ProviderAlias) ||
                                  p.PaymentProviderAlias == parameters.ProviderAlias),
                            cancellationToken);
                    }

                    Invoice? pendingInvoiceForLookup = null;
                    if (resolvedInvoiceId.HasValue && resolvedInvoiceId.Value != Guid.Empty)
                    {
                        pendingInvoiceForLookup = await db.Invoices.FirstOrDefaultAsync(
                            i => i.Id == resolvedInvoiceId.Value && !i.IsDeleted && !i.IsCancelled,
                            cancellationToken);
                    }

                    if (matched == null &&
                        pendingInvoiceForLookup != null &&
                        !string.IsNullOrWhiteSpace(parameters.TransactionId) &&
                        TryResolvePendingCapturePaymentId(pendingInvoiceForLookup.ExtendedData, parameters.TransactionId, out var pendingCapturePayId))
                    {
                        matched = await db.Payments.FirstOrDefaultAsync(
                            p => p.Id == pendingCapturePayId &&
                                 p.InvoiceId == pendingInvoiceForLookup.Id &&
                                 p.PaymentType == PaymentType.Payment &&
                                 (string.IsNullOrWhiteSpace(parameters.ProviderAlias) ||
                                  p.PaymentProviderAlias == parameters.ProviderAlias),
                            cancellationToken);
                        matchedViaPendingCapture = matched != null;
                    }

                    // A cancellation of one charge must never void another charge on the same invoice
                    if (matched == null &&
                        parameters.IsCancelled &&
                        !string.IsNullOrWhiteSpace(parameters.GatewayReference) &&
                        await db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == resolvedInvoiceId, cancellationToken) is { } paidInvoice)
                    {
                        var providerPayments = await db.Payments
                            .Where(p => p.InvoiceId == paidInvoice.Id &&
                                        p.PaymentType == PaymentType.Payment &&
                                        p.PaymentProviderAlias == parameters.ProviderAlias)
                            .ToListAsync(cancellationToken);
                        matched = PaymentGatewayReferences.Find(paidInvoice, providerPayments, parameters.GatewayReference) ??
                            PaymentGatewayReferences.FindWithoutReference(
                                paidInvoice,
                                providerPayments.Where(p => p.CaptureStatus == PaymentCaptureStatus.Authorized),
                                parameters.Amount ?? 0m);
                    }

                    if (matched != null)
                    {
                        resolvedInvoiceId ??= matched.InvoiceId;
                        pendingInvoiceForLookup ??= await db.Invoices.FirstOrDefaultAsync(
                            i => i.Id == matched.InvoiceId && !i.IsDeleted && !i.IsCancelled,
                            cancellationToken);

                        var hasPendingCaptureForPayment = pendingInvoiceForLookup != null &&
                            (matchedViaPendingCapture ||
                             HasPendingCaptureForPayment(pendingInvoiceForLookup.ExtendedData, parameters.TransactionId, matched.Id));

                        if (parameters.IsCancelled && matched.CaptureStatus == PaymentCaptureStatus.Authorized)
                        {
                            matched.AuthorizedAmount ??= matched.Amount;
                            matched.CaptureStatus = PaymentCaptureStatus.Voided;
                            matched.PaymentSuccess = false;
                            if (pendingInvoiceForLookup != null &&
                                RemovePendingCaptureEntry(pendingInvoiceForLookup.ExtendedData, parameters.TransactionId, matched.Id))
                            {
                                pendingInvoiceForLookup.DateUpdated = DateTime.UtcNow;
                            }
                            await db.SaveChangesAsync(cancellationToken);
                            voidedAuthorizedPayment = matched;
                            result.ResultObject = matched;
                            logger.LogInformation(
                                "Authorized payment {PaymentId} ({TransactionId}) marked Voided from {Provider} cancellation webhook.",
                                matched.Id, matched.TransactionId, parameters.ProviderAlias);
                            return true;
                        }

                        // Reconcile capture denial webhooks (e.g., PayPal PAYMENT.CAPTURE.DENIED, Mollie/AmazonPay failed capture)
                        // on pending captures or matching captured rows so denied captures never leave an invoice Paid.
                        if (!parameters.IsCancelled &&
                            ((matched.CaptureStatus == PaymentCaptureStatus.Authorized &&
                              (hasPendingCaptureForPayment || !string.IsNullOrWhiteSpace(parameters.OriginalTransactionId))) ||
                             (matched.CaptureStatus == PaymentCaptureStatus.Captured &&
                              matched.PaymentSuccess &&
                              !string.IsNullOrWhiteSpace(parameters.TransactionId) &&
                              string.Equals(matched.TransactionId, parameters.TransactionId, StringComparison.Ordinal))))
                        {
                            var wasCaptured = matched.CaptureStatus == PaymentCaptureStatus.Captured;
                            matched.AuthorizedAmount ??= matched.Amount;
                            matched.CaptureStatus = PaymentCaptureStatus.Voided;
                            matched.PaymentSuccess = false;

                            if (pendingInvoiceForLookup != null)
                            {
                                var updatedExt = new Dictionary<string, object>(pendingInvoiceForLookup.ExtendedData);
                                RemovePendingCaptureEntry(updatedExt, parameters.TransactionId, matched.Id);
                                pendingInvoiceForLookup.ExtendedData = updatedExt;
                                InFlightPayment.Clear(pendingInvoiceForLookup);
                                pendingInvoiceForLookup.Notes.Add(new InvoiceNote
                                {
                                    DateCreated = DateTime.UtcNow,
                                    Author = "System",
                                    VisibleToCustomer = false,
                                    Description = $"Payment capture denied by {parameters.ProviderAlias} (TransactionId={parameters.TransactionId ?? matched.TransactionId}): {parameters.Reason ?? "Capture denied"}. Payment reversed to Voided; manual review recommended."
                                });
                                pendingInvoiceForLookup.DateUpdated = DateTime.UtcNow;
                            }

                            await db.SaveChangesAsync(cancellationToken);
                            voidedAuthorizedPayment = matched;
                            wasCapturedBefore = wasCaptured;
                            result.ResultObject = matched;
                            logger.LogWarning(
                                "Reconciled denied capture webhook from {Provider} for payment {PaymentId} (WasCaptured={WasCaptured}, Tx={TransactionId}, Reason={Reason}); payment marked Voided.",
                                parameters.ProviderAlias, matched.Id, wasCaptured, parameters.TransactionId ?? matched.TransactionId, parameters.Reason);
                            return true;
                        }

                        result.ResultObject = matched;
                    }

                    // The event about the authorization itself can still be on its way
                    if (matched == null &&
                        parameters.IsCancelled &&
                        !string.IsNullOrWhiteSpace(parameters.ProviderAlias) &&
                        !string.IsNullOrWhiteSpace(parameters.OriginalTransactionId) &&
                        await db.Invoices.FirstOrDefaultAsync(i => i.Id == resolvedInvoiceId, cancellationToken) is { } waitingInvoice)
                    {
                        CancelledAuthorizations.Add(waitingInvoice, parameters.ProviderAlias, parameters.OriginalTransactionId);
                        await db.SaveChangesAsync(cancellationToken);
                    }

                    // Clear pending async payment marker and durably record WebhookEventId on the invoice
                    // so replayed failure/cancellation webhooks across restarts or load-balanced nodes never re-fire notifications.
                    if (resolvedInvoiceId.HasValue && resolvedInvoiceId.Value != Guid.Empty)
                    {
                        var pendingInvoice = pendingInvoiceForLookup ?? await db.Invoices.FirstOrDefaultAsync(
                            i => i.Id == resolvedInvoiceId.Value && !i.IsDeleted && !i.IsCancelled,
                            cancellationToken);
                        if (pendingInvoice != null)
                        {
                            var invoiceModified = false;
                            if (failureWebhookKey != null)
                            {
                                var processedFailures = ReadBoundedStringSet(pendingInvoice.ExtendedData, "Merchello:ProcessedFailureWebhooks");
                                if (processedFailures.Contains(failureWebhookKey))
                                {
                                    isDuplicateFailureWebhook = true;
                                    logger.LogInformation(
                                        "Skipping duplicate payment failure webhook {WebhookEventId} for invoice {InvoiceId}.",
                                        parameters.WebhookEventId, resolvedInvoiceId);
                                    return true;
                                }

                                RecordBoundedStringSetEntry(pendingInvoice.ExtendedData, "Merchello:ProcessedFailureWebhooks", processedFailures, failureWebhookKey);
                                invoiceModified = true;
                            }

                            invoiceModified |= InFlightPayment.RecordFailure(
                                pendingInvoice,
                                parameters.ProviderAlias,
                                string.IsNullOrWhiteSpace(parameters.GatewayReference) ? parameters.TransactionId : parameters.GatewayReference,
                                DateTime.UtcNow,
                                PaymentAttempts.GetKey(parameters.IdempotencyKey),
                                isPaymentEnded: parameters.IsCancelled,
                                failedUtc: parameters.OccurredAtUtc);

                            if (invoiceModified)
                            {
                                pendingInvoice.DateUpdated = DateTime.UtcNow;
                                await db.SaveChangesAsync(cancellationToken);
                            }
                        }
                    }

                    return true;
                });
            scope.Complete();
        }, $"Recording a failed payment that {parameters.ProviderAlias} reported", cancellationToken), cancellationToken);

        if (isDuplicateFailureWebhook)
        {
            return result;
        }

        if (voidedAuthorizedPayment != null)
        {
            try
            {
                await HydratePaymentInvoiceAsync(voidedAuthorizedPayment, CancellationToken.None);
                await notificationPublisher.PublishAsync(
                    new PaymentVoidedNotification(
                        voidedAuthorizedPayment,
                        parameters.Reason ?? $"Cancelled by {parameters.ProviderAlias}") { WasCaptured = wasCapturedBefore },
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error publishing PaymentVoidedNotification for payment {PaymentId}. Void remains committed.",
                    voidedAuthorizedPayment.Id);
            }
        }
        else
        {
            try
            {
                Invoice? failedInvoice = null;
                if (resolvedInvoiceId.HasValue && resolvedInvoiceId.Value != Guid.Empty)
                {
                    failedInvoice = await LoadInvoiceForNotificationAsync(resolvedInvoiceId.Value, CancellationToken.None);
                }

                await notificationPublisher.PublishAsync(
                    new PaymentFailedNotification(
                        resolvedInvoiceId,
                        parameters.ProviderAlias,
                        parameters.TransactionId,
                        parameters.IsCancelled,
                        parameters.Reason,
                        parameters.Amount,
                        parameters.CurrencyCode,
                        failedInvoice),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error publishing PaymentFailedNotification for invoice {InvoiceId}.",
                    resolvedInvoiceId);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public Task MarkInvoicePendingPaymentAsync(
        Guid invoiceId,
        string providerAlias,
        string? transactionId,
        CancellationToken cancellationToken = default) =>
        MarkInvoicePendingPaymentAsync(invoiceId, providerAlias, transactionId, attemptStartedUtc: null, note: null, cancellationToken);

    /// <inheritdoc />
    public Task MarkInvoicePaymentUnconfirmedAsync(
        Guid invoiceId,
        string providerAlias,
        CancellationToken cancellationToken = default) =>
        MarkInvoicePaymentUnconfirmedAsync(invoiceId, providerAlias, attemptStartedUtc: DateTime.UtcNow, cancellationToken);

    /// <inheritdoc />
    public Task MarkInvoicePaymentUnconfirmedAsync(
        Guid invoiceId,
        string providerAlias,
        DateTime attemptStartedUtc,
        CancellationToken cancellationToken = default) =>
        MarkInvoicePaymentUnconfirmedAsync(invoiceId, providerAlias, attemptStartedUtc, gatewayReference: null, cancellationToken);

    /// <inheritdoc />
    public Task MarkInvoicePaymentUnconfirmedAsync(
        Guid invoiceId,
        string providerAlias,
        DateTime attemptStartedUtc,
        string? gatewayReference,
        CancellationToken cancellationToken = default) =>
        MarkInvoicePendingPaymentAsync(
            invoiceId,
            providerAlias,
            transactionId: gatewayReference,
            attemptStartedUtc,
            note: $"A payment attempt via {providerAlias} ended without a confirmed outcome. The customer may have been charged: check {providerAlias} " +
                  (string.IsNullOrWhiteSpace(gatewayReference) ? string.Empty : $"for reference {gatewayReference} ") +
                  "before taking another payment.",
            cancellationToken);

    /// <inheritdoc />
    public async Task<Guid?> FindUnclearAttemptInvoiceAsync(
        Guid basketId,
        string? idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var key = PaymentAttempts.GetKey(idempotencyKey);
        if (string.IsNullOrEmpty(key) || basketId == Guid.Empty)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var invoices = await scope.ExecuteWithContextAsync(async db =>
            await db.Invoices
                .AsNoTracking()
                .Where(i => i.BasketId == basketId && !i.IsDeleted && !i.IsCancelled)
                .OrderByDescending(i => i.DateCreated)
                .ToListAsync(cancellationToken));
        scope.Complete();
        return invoices.FirstOrDefault(i => PaymentAttempts.Find(i, key) is { State: not (PaymentAttemptState.Failed or PaymentAttemptState.Paid) })?.Id;
    }

    /// <inheritdoc />
    public async Task<Guid?> FindCurrentInvoiceAsync(
        Guid gatewayInvoiceId,
        string gatewayReference,
        CancellationToken cancellationToken = default)
    {
        var reference = gatewayReference.Trim();
        var invoices = await GetBasketInvoicesAsync(gatewayInvoiceId, cancellationToken);
        var current = invoices.FirstOrDefault(i => PaymentGatewayReferences.IsKnown(i, reference)) ??
                      invoices.OrderByDescending(i => i.DateCreated).FirstOrDefault(i => PaymentAttempts.HasReference(i, reference));
        return current == null || current.Id == gatewayInvoiceId ? null : current.Id;
    }

    /// <inheritdoc />
    public async Task<Payment?> FindPaymentByGatewayReferenceAsync(
        string providerAlias,
        string gatewayReference,
        Guid? invoiceId = null,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var payment = await scope.ExecuteWithContextAsync(async db =>
        {
            // The text search only narrows the invoices down; the reference is compared below.
            var invoices = invoiceId is { } id
                ? db.Invoices.Where(i => i.Id == id)
                : db.Invoices.FromSqlRaw(
                    "SELECT * FROM merchelloInvoices WHERE ExtendedData LIKE {0}",
                    $"%{PaymentGatewayReferences.ToStoredText(gatewayReference)}%");
            var candidates = await invoices
                .AsNoTracking()
                .Include(i => i.Payments!.Where(p => p.PaymentType == PaymentType.Payment && p.PaymentProviderAlias == providerAlias))
                .ToListAsync(cancellationToken);
            return candidates
                .Select(i => PaymentGatewayReferences.Find(i, i.Payments?.ToList() ?? [], gatewayReference))
                .FirstOrDefault(p => p != null);
        });
        scope.Complete();
        return payment;
    }

    private async Task MarkInvoicePendingPaymentAsync(
        Guid invoiceId,
        string providerAlias,
        string? transactionId,
        DateTime? attemptStartedUtc,
        string? note,
        CancellationToken cancellationToken)
    {
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, cancellationToken);
                var invoice = await db.Invoices.FirstOrDefaultAsync(
                    i => i.Id == invoiceId && !i.IsDeleted && !i.IsCancelled,
                    cancellationToken);
                if (invoice == null)
                {
                    return false;
                }

                var nowUtc = DateTime.UtcNow;
                if (!InFlightPayment.TryMark(invoice, providerAlias, transactionId, attemptStartedUtc, nowUtc))
                {
                    logger.LogInformation(
                        "Not marking invoice {InvoiceId} as awaiting a {Provider} payment: the gateway already reported that it failed.",
                        invoiceId,
                        providerAlias);
                    return false;
                }

                if (note != null && invoice.Notes.All(n => n.Description != note))
                {
                    invoice.Notes.Add(new InvoiceNote
                    {
                        DateCreated = nowUtc,
                        Author = "System",
                        VisibleToCustomer = false,
                        Description = note
                    });
                }

                invoice.DateUpdated = nowUtc;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Failed to persist pending async payment marker on invoice {InvoiceId} for provider {Provider}.",
                invoiceId,
                providerAlias);
        }
    }

    private static async Task<Invoice> SaveGatewayReferenceAsync(
        MerchelloDbContext db,
        Guid invoiceId,
        string gatewayReference,
        Guid paymentId,
        CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.FirstAsync(i => i.Id == invoiceId, cancellationToken);
        PaymentGatewayReferences.Save(invoice, gatewayReference, paymentId);
        return invoice;
    }

    /// <summary>
    /// Whether this charge is for an item the shopper added after they paid. The order total goes up once it is recorded.
    /// </summary>
    private static bool IsChargeForAddedItem(Invoice invoice, string? idempotencyKey, params string?[] references)
    {
        var attempt = (string.IsNullOrEmpty(idempotencyKey) ? null : PaymentAttempts.Find(invoice, idempotencyKey)) ??
                      PaymentAttempts.FindNamed(invoice, references);
        return attempt?.IsServerKey ?? PostPurchaseInvoiceState.ReadPendingCharge(invoice.ExtendedData) is { TransactionId: null };
    }

    /// <summary>
    /// Tells staff when the same order was paid again, so one of the payments can be refunded.
    /// </summary>
    private async Task NoteSecondPaymentAsync(
        MerchelloDbContext db,
        Guid invoiceId,
        Payment payment,
        string? reference,
        CancellationToken cancellationToken)
    {
        var payments = await db.Payments.Where(p => p.InvoiceId == invoiceId && p.PaymentSuccess).ToListAsync(cancellationToken);
        if (LatePaymentHandler.GetHeldGatewayMoney(payments) <= 0m)
        {
            return;
        }

        var invoice = await db.Invoices.FirstAsync(i => i.Id == invoiceId, cancellationToken);
        var alreadyPaid = payments.Sum(p => p.PaymentType == PaymentType.Payment ? p.Amount : -Math.Abs(p.Amount));
        if (alreadyPaid + payment.Amount <= invoice.Total + GetSmallestUnit(invoice.CurrencyCode))
        {
            return;
        }

        invoice.Notes.Add(new InvoiceNote
        {
            DateCreated = DateTime.UtcNow,
            Author = "System",
            VisibleToCustomer = false,
            Description = $"{payment.PaymentProviderAlias} took another payment of {_currencyService.Round(payment.Amount, invoice.CurrencyCode)} {invoice.CurrencyCode} for this order (reference {reference ?? "unknown"}). The customer may have paid twice: check both payments and refund one."
        });
        logger.LogError(
            "Invoice {InvoiceId} was paid twice via {Provider}: reference {GatewayReference} is another charge. Staff must refund one of them.",
            invoice.Id,
            payment.PaymentProviderAlias,
            reference);
    }

    /// <summary>
    /// Tells staff that a payment may be on the order twice, because the gateway did not say which charge its webhook was for.
    /// </summary>
    private async Task NotePossibleDuplicateAsync(
        MerchelloDbContext db,
        Guid invoiceId,
        Payment payment,
        Payment fromWebhook,
        CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.FirstAsync(i => i.Id == invoiceId, cancellationToken);
        invoice.Notes.Add(new InvoiceNote
        {
            DateCreated = DateTime.UtcNow,
            Author = "System",
            VisibleToCustomer = false,
            Description = $"{payment.PaymentProviderAlias} payments {fromWebhook.TransactionId} and {payment.TransactionId} are both {_currencyService.FormatAmount(payment.Amount, invoice.CurrencyCode)}. They can be two charges, or one charge that was reported twice. Look at the payment provider before you send or refund this order."
        });
        logger.LogWarning(
            "Invoice {InvoiceId} has two {Provider} payments of the same amount, {First} and {Second}, that may be one charge.",
            invoiceId,
            payment.PaymentProviderAlias,
            fromWebhook.TransactionId,
            payment.TransactionId);
    }

    private decimal GetSmallestUnit(string currencyCode) =>
        1m / (decimal)Math.Pow(10, _currencyService.GetDecimalPlaces(currencyCode));

    /// <summary>
    /// Whether this is money a gateway took. It is kept even on a cancelled invoice, without the caller having to ask,
    /// because the invoice may be cancelled between the charge and the recording. Only a payment typed in by staff
    /// (manual), a gift card (checkout gives those back itself) and a zero amount are refused there.
    /// </summary>
    private static bool IsGatewayMoney(RecordPaymentParameters parameters) =>
        parameters.Amount > 0m &&
        !IsAlias(parameters.ProviderAlias, Constants.PaymentProviders.Aliases.GiftCard) &&
        (parameters.AllowRecordOnExpiredInvoice ||
         (!IsAlias(parameters.ProviderAlias, Constants.PaymentProviders.Aliases.Manual) &&
          !IsAlias(parameters.MethodAlias, Constants.PaymentProviders.Aliases.Manual)));

    private static bool IsAlias(string? value, string alias) =>
        string.Equals(value, alias, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reserves stock again for an order a late payment reopened. The order stays on hold either way, and staff are
    /// told about anything that could not be reserved.
    /// </summary>
    private async Task ReserveReopenedStockAsync(Guid invoiceId, IReadOnlyList<InvoiceService.StockReleaseItem> neededStock)
    {
        try
        {
            var shortages = new Dictionary<Guid, string>();
            foreach (var line in neededStock.GroupBy(item => item.LineItemId))
            {
                // A bundle that was partly sent asks for its parts. It is recorded as one line, so it gets all or nothing.
                List<InvoiceService.StockReleaseItem> reserved = [];
                foreach (var item in line)
                {
                    if (await TryReserveReopenedStockAsync(item) is { } shortage)
                    {
                        shortages[line.Key] = shortage;
                        break;
                    }

                    reserved.Add(item);
                }

                if (shortages.ContainsKey(line.Key))
                {
                    foreach (var item in reserved)
                    {
                        await inventoryService!.ReleaseReservationAsync(item.ProductId, item.WarehouseId, item.Quantity, CancellationToken.None);
                    }
                }
            }

            IReadOnlySet<Guid> reservedForCancelledOrders = new HashSet<Guid>();
            await TransientDatabaseRetry.ExecuteAsync(
                async () =>
                {
                    using var scope = efCoreScopeProvider.CreateScope();
                    reservedForCancelledOrders = await scope.ExecuteWriteWithContextAsync(db =>
                        LatePaymentHandler.SaveUnclaimedStockAsync(db, invoiceId, shortages, CancellationToken.None));
                    scope.Complete();
                },
                logger,
                $"Saving the reserved stock of reopened invoice {invoiceId}",
                CancellationToken.None);

            foreach (var item in neededStock.Where(i => reservedForCancelledOrders.Contains(i.LineItemId)))
            {
                await inventoryService!.ReleaseReservationAsync(item.ProductId, item.WarehouseId, item.Quantity, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Could not reserve stock for invoice {InvoiceId}, reopened by a late payment. The payment is recorded and the order is on hold.",
                invoiceId);
        }
    }

    /// <returns>Why the stock could not be reserved, or null when it was.</returns>
    private async Task<string?> TryReserveReopenedStockAsync(InvoiceService.StockReleaseItem item)
    {
        const string NotReserved = "Stock could not be reserved";
        try
        {
            var reservation = inventoryService == null
                ? null
                : await inventoryService.ReserveStockDetailedAsync(
                    item.ProductId,
                    item.WarehouseId,
                    item.Quantity,
                    cancellationToken: CancellationToken.None);
            return reservation?.ResultObject?.Reserved == true
                ? null
                : reservation?.Messages.FirstOrDefault()?.Message ?? NotReserved;
        }
        catch (Exception ex)
        {
            // One failed line must not hide what happened to the others
            logger.LogError(ex, "Could not reserve {Quantity} of product {ProductId} for a reopened order.", item.Quantity, item.ProductId);
            return NotReserved;
        }
    }

    /// <param name="forceReload">
    /// Replaces an invoice that the payment already has. Entity Framework links the one that was saved with it, which can lack
    /// the other payments of the invoice, and a receipt would then ask for them again.
    /// </param>
    private async Task HydratePaymentInvoiceAsync(Payment payment, CancellationToken cancellationToken, bool forceReload = false)
    {
        if ((!forceReload && payment.Invoice != null) || payment.InvoiceId == Guid.Empty)
        {
            return;
        }

        var loadedInvoice = await LoadInvoiceForNotificationAsync(payment.InvoiceId, cancellationToken);
        if (loadedInvoice != null)
        {
            payment.Invoice = loadedInvoice;
        }
    }

    private async Task HydratePaymentInvoicesAsync(
        Payment originalPayment,
        Payment refundPayment,
        CancellationToken cancellationToken)
    {
        var invoice = originalPayment.Invoice ?? refundPayment.Invoice;
        if (invoice == null)
        {
            var invoiceId = refundPayment.InvoiceId != Guid.Empty ? refundPayment.InvoiceId : originalPayment.InvoiceId;
            if (invoiceId != Guid.Empty)
            {
                invoice = await LoadInvoiceForNotificationAsync(invoiceId, cancellationToken);
            }
        }

        if (invoice != null)
        {
            originalPayment.Invoice ??= invoice;
            refundPayment.Invoice ??= invoice;
        }
    }

    private async Task<Invoice?> LoadInvoiceForNotificationAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var invoice = await scope.ExecuteWithContextAsync(async db =>
            await db.Invoices
                .AsNoTracking()
                .Include(i => i.Orders!)
                    .ThenInclude(o => o.LineItems)
                .AsSplitQuery()
                .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken));
        scope.Complete();
        return invoice;
    }

    private static async Task<Payment?> FindOriginalPaymentForWebhookAsync(
        MerchelloDbContext db,
        string providerAlias,
        string? originalTransactionId,
        string? fallbackTransactionId,
        Guid? invoiceId,
        CancellationToken cancellationToken,
        bool trackEntity = false,
        IReadOnlyList<string>? alternateOriginalTransactionIds = null)
    {
        IQueryable<Payment> baseQuery = trackEntity ? db.Payments : db.Payments.AsNoTracking();
        baseQuery = baseQuery.Where(p => p.PaymentType == PaymentType.Payment);

        if (!string.IsNullOrWhiteSpace(originalTransactionId))
        {
            var byOriginal = await baseQuery.FirstOrDefaultAsync(
                p => p.TransactionId == originalTransactionId &&
                     (string.IsNullOrWhiteSpace(providerAlias) || p.PaymentProviderAlias == providerAlias),
                cancellationToken);
            if (byOriginal != null)
            {
                return byOriginal;
            }
        }

        if (alternateOriginalTransactionIds is { Count: > 0 })
        {
            foreach (var alternateId in alternateOriginalTransactionIds)
            {
                if (string.IsNullOrWhiteSpace(alternateId) ||
                    string.Equals(alternateId, originalTransactionId, StringComparison.Ordinal))
                {
                    continue;
                }

                var byAlternate = await baseQuery.FirstOrDefaultAsync(
                    p => p.TransactionId == alternateId &&
                         (string.IsNullOrWhiteSpace(providerAlias) || p.PaymentProviderAlias == providerAlias),
                    cancellationToken);
                if (byAlternate != null)
                {
                    return byAlternate;
                }

                if (!string.IsNullOrWhiteSpace(providerAlias))
                {
                    var renewalWebhookKey = $"{providerAlias}:subinv:{alternateId}";
                    var byRenewalWebhookKey = await baseQuery.FirstOrDefaultAsync(
                        p => p.WebhookEventId == renewalWebhookKey && p.PaymentProviderAlias == providerAlias,
                        cancellationToken);
                    if (byRenewalWebhookKey != null)
                    {
                        return byRenewalWebhookKey;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(fallbackTransactionId) &&
            !string.Equals(fallbackTransactionId, originalTransactionId, StringComparison.Ordinal))
        {
            var byFallback = await baseQuery.FirstOrDefaultAsync(
                p => p.TransactionId == fallbackTransactionId &&
                     (string.IsNullOrWhiteSpace(providerAlias) || p.PaymentProviderAlias == providerAlias),
                cancellationToken);
            if (byFallback != null)
            {
                return byFallback;
            }
        }

        if (invoiceId.HasValue)
        {
            var byInvoiceAndProvider = await baseQuery
                .Where(p => p.InvoiceId == invoiceId.Value &&
                            p.PaymentSuccess &&
                            p.PaymentProviderAlias == providerAlias)
                .OrderByDescending(p => p.DateCreated)
                .FirstOrDefaultAsync(cancellationToken);
            if (byInvoiceAndProvider != null)
            {
                return byInvoiceAndProvider;
            }

            return await baseQuery
                .Where(p => p.InvoiceId == invoiceId.Value && p.PaymentSuccess)
                .OrderByDescending(p => p.DateCreated)
                .FirstOrDefaultAsync(cancellationToken);
        }

        return null;
    }

    private static async Task<string> ResolveUniqueWebhookRefundTransactionIdAsync(
        MerchelloDbContext db,
        string? refundTransactionId,
        string? originalTransactionId,
        string? webhookEventId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(refundTransactionId) &&
            !string.Equals(refundTransactionId, originalTransactionId, StringComparison.Ordinal))
        {
            var exists = await db.Payments.AnyAsync(p => p.TransactionId == refundTransactionId, cancellationToken);
            if (!exists)
            {
                return refundTransactionId.Length > 350 ? refundTransactionId[..350] : refundTransactionId;
            }
        }

        if (!string.IsNullOrWhiteSpace(webhookEventId))
        {
            var candidate = RefundTransactionIds.MakeUp(webhookEventId);
            if (candidate.Length > 350)
            {
                candidate = candidate[..350];
            }

            var exists = await db.Payments.AnyAsync(p => p.TransactionId == candidate, cancellationToken);
            if (!exists)
            {
                return candidate;
            }
        }

        return RefundTransactionIds.MakeUp();
    }

    private IReadOnlyList<PaymentRequestLineItem>? BuildPaymentRequestLineItems(Invoice invoice, decimal sessionAmount)
    {
        if (sessionAmount != invoice.Total || invoice.Orders == null || invoice.Orders.Count == 0)
        {
            return null;
        }

        var currency = invoice.CurrencyCode;
        var roundingLimit = Math.Max(0.05m, GetSmallestUnit(currency));
        var items = new List<PaymentRequestLineItem>();
        var runningTotal = 0m;
        var nonShippingTax = 0m;

        var allOrderLineItems = invoice.Orders
            .Where(o => o.LineItems != null)
            .SelectMany(o => o.LineItems!)
            .ToList();
        var productLikeItems = allOrderLineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();
        var shippingOrders = invoice.Orders
            .Where(o => o.ShippingCost > 0m)
            .ToList();
        var shippingDiscounts = new List<LineItem>();

        var totalProductNet = 0m;
        var totalProductTax = 0m;
        decimal? singleProductTaxRate = null;
        var hasMixedProductTaxRates = false;
        decimal? paymentFeeTaxRate = null;

        foreach (var li in allOrderLineItems)
        {
            if (li.LineItemType == LineItemType.Discount)
            {
                if (li.IsShippingDiscount())
                {
                    shippingDiscounts.Add(li);
                }

                continue;
            }

            var qty = Math.Max(1, li.Quantity);
            var rawLine = _currencyService.Round(li.Amount * qty, currency);
            var rate = li.IsTaxable && li.TaxRate > 0m ? li.TaxRate : 0m;

            decimal netLine;
            decimal lineTax;
            decimal grossLine;
            // The tax on a payment fee comes on top of it, also when prices include tax
            if (li.LineItemType != LineItemType.PaymentFee && li.GetPricesIncludeTax(invoice.PricesIncludeTax))
            {
                grossLine = rawLine;
                netLine = rate > 0m
                    ? _currencyService.Round(grossLine / (1m + (rate / 100m)), currency)
                    : grossLine;
                lineTax = _currencyService.Round(grossLine - netLine, currency);
            }
            else
            {
                netLine = rawLine;
                lineTax = rate > 0m
                    ? _currencyService.Round(netLine * (rate / 100m), currency)
                    : 0m;
                grossLine = _currencyService.Round(netLine + lineTax, currency);
            }

            if (li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            {
                totalProductNet += netLine;
                totalProductTax += lineTax;
                if (singleProductTaxRate == null)
                {
                    singleProductTaxRate = rate;
                }
                else if (singleProductTaxRate.Value != rate)
                {
                    hasMixedProductTaxRates = true;
                }
            }
            else if (li.LineItemType == LineItemType.PaymentFee && rate > 0m)
            {
                paymentFeeTaxRate ??= rate;
            }

            var grossUnit = _currencyService.Round(grossLine / qty, currency);
            if (grossUnit * qty != grossLine)
            {
                // Avoid per-unit rounding drift on strict BNPL gateways (Klarna/Kustom/Nets Easy)
                qty = 1;
                grossUnit = grossLine;
            }

            var lineType = li.LineItemType switch
            {
                LineItemType.Shipping => "shipping_fee",
                LineItemType.PaymentFee => "surcharge",
                _ => "physical"
            };

            items.Add(new PaymentRequestLineItem
            {
                Name = string.IsNullOrWhiteSpace(li.Name) ? (li.Sku ?? "Item") : li.Name,
                Sku = li.Sku,
                Quantity = qty,
                UnitPrice = grossUnit,
                TotalAmount = grossLine,
                TaxAmount = lineTax,
                TaxRate = rate,
                Type = lineType
            });
            runningTotal += grossLine;
            nonShippingTax += lineTax;
        }

        // Weighted effective product tax rate for unlinked order-level discounts
        var effectiveProductDiscountRate = 0m;
        if (invoice.Tax > 0m && totalProductNet > 0m && totalProductTax > 0m)
        {
            effectiveProductDiscountRate = !hasMixedProductTaxRates && singleProductTaxRate.HasValue
                ? singleProductTaxRate.Value
                : Math.Round((totalProductTax / totalProductNet) * 100m, 2, MidpointRounding.AwayFromZero);
        }

        // Process non-shipping discounts (product/order/payment-fee) with accurate tax impact
        foreach (var li in allOrderLineItems)
        {
            if (li.LineItemType != LineItemType.Discount || li.IsShippingDiscount())
            {
                continue;
            }

            var rawDiscountAbs = Math.Abs(_currencyService.Round(li.Amount * Math.Max(1, li.Quantity), currency));
            if (rawDiscountAbs == 0m)
            {
                continue;
            }

            decimal discountRate;
            if (li.IsTaxable && li.TaxRate > 0m)
            {
                discountRate = li.TaxRate;
            }
            else if (li.IsPaymentFeeDiscount())
            {
                discountRate = paymentFeeTaxRate ?? 0m;
            }
            else if (invoice.Tax > 0m)
            {
                var linkedProduct = FindLinkedDiscountTarget(li, productLikeItems);
                discountRate = linkedProduct != null
                    ? (linkedProduct.IsTaxable && linkedProduct.TaxRate > 0m ? linkedProduct.TaxRate : 0m)
                    : effectiveProductDiscountRate;
            }
            else
            {
                discountRate = 0m;
            }

            // A discount on the payment fee comes off before the tax on the fee is added
            var isFeeDiscount = li.IsPaymentFeeDiscount();
            var discountIncludesTax = !isFeeDiscount &&
                (FindLinkedDiscountTarget(li, productLikeItems)?.GetPricesIncludeTax(invoice.PricesIncludeTax) ?? invoice.PricesIncludeTax);
            decimal discountGross;
            decimal discountTax;
            if (discountIncludesTax || (!isFeeDiscount && li.NeedsAfterTaxReverseCalculation()))
            {
                discountGross = -rawDiscountAbs;
                var discountNet = discountRate > 0m
                    ? _currencyService.Round(discountGross / (1m + (discountRate / 100m)), currency)
                    : discountGross;
                discountTax = _currencyService.Round(discountGross - discountNet, currency);
            }
            else
            {
                var discountNet = -rawDiscountAbs;
                discountTax = discountRate > 0m
                    ? _currencyService.Round(discountNet * (discountRate / 100m), currency)
                    : 0m;
                discountGross = _currencyService.Round(discountNet + discountTax, currency);
            }

            items.Add(new PaymentRequestLineItem
            {
                Name = string.IsNullOrWhiteSpace(li.Name) ? "Discount" : li.Name,
                Sku = li.Sku,
                Quantity = 1,
                UnitPrice = discountGross,
                TotalAmount = discountGross,
                TaxAmount = discountTax,
                TaxRate = discountRate,
                Type = "discount"
            });
            runningTotal += discountGross;
            nonShippingTax += discountTax;
        }

        // Compute shipping and shipping discount lines with valid shipping TaxRate and TaxAmount
        if (shippingOrders.Count > 0 || shippingDiscounts.Count > 0)
        {
            var totalShippingRaw = shippingOrders.Sum(o => _currencyService.Round(o.ShippingCost, currency));
            var totalShippingDiscountRaw = shippingDiscounts.Sum(d =>
                Math.Abs(_currencyService.Round(d.Amount * Math.Max(1, d.Quantity), currency)));
            var netShippingBase = Math.Max(0m, totalShippingRaw - totalShippingDiscountRaw);
            var remainingTax = _currencyService.Round(Math.Max(0m, invoice.Tax - nonShippingTax), currency);

            // Detect whether order.ShippingCost is already tax-inclusive (gross shipping under PricesIncludeTax)
            var shippingAlreadyGross = invoice.PricesIncludeTax &&
                Math.Abs(_currencyService.Round(sessionAmount - (runningTotal + totalShippingRaw - totalShippingDiscountRaw), currency)) <= roundingLimit;

            var shippingTaxRate = 0m;
            if (remainingTax > 0m && netShippingBase > 0m)
            {
                if (shippingAlreadyGross)
                {
                    var impliedNetShipping = netShippingBase - remainingTax;
                    if (impliedNetShipping > 0m)
                    {
                        shippingTaxRate = Math.Round((remainingTax / impliedNetShipping) * 100m, 2, MidpointRounding.AwayFromZero);
                    }
                }
                else
                {
                    shippingTaxRate = Math.Round((remainingTax / netShippingBase) * 100m, 2, MidpointRounding.AwayFromZero);
                }
            }

            foreach (var order in shippingOrders)
            {
                var rawShipping = _currencyService.Round(order.ShippingCost, currency);
                decimal shippingGross;
                decimal shippingTax;
                if (shippingAlreadyGross)
                {
                    shippingGross = rawShipping;
                    var shippingNet = shippingTaxRate > 0m
                        ? _currencyService.Round(shippingGross / (1m + (shippingTaxRate / 100m)), currency)
                        : shippingGross;
                    shippingTax = _currencyService.Round(shippingGross - shippingNet, currency);
                }
                else
                {
                    shippingTax = shippingTaxRate > 0m
                        ? _currencyService.Round(rawShipping * (shippingTaxRate / 100m), currency)
                        : 0m;
                    shippingGross = _currencyService.Round(rawShipping + shippingTax, currency);
                }

                items.Add(new PaymentRequestLineItem
                {
                    Name = string.IsNullOrWhiteSpace(order.ShippingServiceName) ? "Shipping" : order.ShippingServiceName,
                    Sku = "SHIPPING",
                    Quantity = 1,
                    UnitPrice = shippingGross,
                    TotalAmount = shippingGross,
                    TaxAmount = shippingTax,
                    TaxRate = shippingTaxRate,
                    Type = "shipping_fee"
                });
                runningTotal += shippingGross;
            }

            foreach (var discount in shippingDiscounts)
            {
                var rawDiscountAbs = Math.Abs(_currencyService.Round(discount.Amount * Math.Max(1, discount.Quantity), currency));
                if (rawDiscountAbs == 0m)
                {
                    continue;
                }

                decimal discountGross;
                decimal discountTax;
                if (shippingAlreadyGross)
                {
                    discountGross = -rawDiscountAbs;
                    var discountNet = shippingTaxRate > 0m
                        ? _currencyService.Round(discountGross / (1m + (shippingTaxRate / 100m)), currency)
                        : discountGross;
                    discountTax = _currencyService.Round(discountGross - discountNet, currency);
                }
                else
                {
                    var discountNet = -rawDiscountAbs;
                    discountTax = shippingTaxRate > 0m
                        ? _currencyService.Round(discountNet * (shippingTaxRate / 100m), currency)
                        : 0m;
                    discountGross = _currencyService.Round(discountNet + discountTax, currency);
                }

                items.Add(new PaymentRequestLineItem
                {
                    Name = string.IsNullOrWhiteSpace(discount.Name) ? "Shipping Discount" : discount.Name,
                    Sku = discount.Sku,
                    Quantity = 1,
                    UnitPrice = discountGross,
                    TotalAmount = discountGross,
                    TaxAmount = discountTax,
                    TaxRate = shippingTaxRate,
                    Type = "discount"
                });
                runningTotal += discountGross;
            }
        }

        if (items.Count == 0)
        {
            return null;
        }

        // Only emit itemized lines when their gross sum matches sessionAmount (or adjust a tiny rounding residual
        // as a valid 0%-tax rounding adjustment). Never emit TaxAmount > 0 with TaxRate = 0; fall back to null instead.
        var delta = _currencyService.Round(sessionAmount - runningTotal, currency);
        if (delta != 0m)
        {
            if (Math.Abs(delta) <= roundingLimit)
            {
                items.Add(new PaymentRequestLineItem
                {
                    Name = "Rounding Adjustment",
                    Sku = "ADJUSTMENT",
                    Quantity = 1,
                    UnitPrice = delta,
                    TotalAmount = delta,
                    TaxAmount = 0m,
                    TaxRate = 0m,
                    Type = delta > 0m ? "surcharge" : "discount"
                });
            }
            else
            {
                return null;
            }
        }

        return items;
    }

    private static LineItem? FindLinkedDiscountTarget(LineItem discount, List<LineItem> productItems)
    {
        var parentId = discount.GetParentLineItemId();
        if (parentId.HasValue)
        {
            var byId = productItems.FirstOrDefault(p => p.Id == parentId.Value);
            if (byId != null)
            {
                return byId;
            }
        }

        if (!string.IsNullOrWhiteSpace(discount.DependantLineItemSku))
        {
            return productItems.FirstOrDefault(p =>
                string.Equals(p.Sku, discount.DependantLineItemSku, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    private async Task<(decimal ExistingRefunds, decimal RefundableAmount)> CalculateRefundableCeilingAsync(
        MerchelloDbContext db,
        Payment originalPayment,
        string paymentCurrency,
        CancellationToken cancellationToken,
        params IEnumerable<string?> exceptRefundKeys)
    {
        // A refund without a clear answer counts as made
        var openRefunds = RefundAttempts.GetOpen(originalPayment.Invoice).Where(a => !exceptRefundKeys.Contains(a.Key)).ToList();
        var existingRefunds = _currencyService.Round(
            originalPayment.Refunds?.Where(r => r.PaymentSuccess).Sum(r => Math.Abs(r.Amount)) ?? 0m,
            paymentCurrency);
        var paymentRefundable = _currencyService.Round(
            Math.Max(0m, originalPayment.Amount - existingRefunds - openRefunds.Where(a => a.PaymentId == originalPayment.Id).Sum(a => a.Amount)),
            paymentCurrency);

        if (paymentRefundable <= 0m || originalPayment.InvoiceId == Guid.Empty)
        {
            return (existingRefunds, paymentRefundable);
        }

        var invoiceCurrency = originalPayment.Invoice?.CurrencyCode;
        var sameCurrency = string.IsNullOrWhiteSpace(invoiceCurrency) ||
                           string.Equals(invoiceCurrency, paymentCurrency, StringComparison.OrdinalIgnoreCase);
        if (!sameCurrency)
        {
            return (existingRefunds, paymentRefundable);
        }

        var invoicePayments = await db.Payments
            .AsNoTracking()
            .Where(p => p.InvoiceId == originalPayment.InvoiceId && p.PaymentSuccess)
            .Select(p => new { p.PaymentType, p.CaptureStatus, p.Amount })
            .ToListAsync(cancellationToken);

        var completedStoreCreditAmounts = await db.Returns
            .AsNoTracking()
            .Where(r => r.InvoiceId == originalPayment.InvoiceId &&
                        r.Status == ReturnStatus.Completed &&
                        r.GiftCardId != null &&
                        r.RefundPaymentId == null)
            .Select(r => r.RefundAmount)
            .ToListAsync(cancellationToken);

        var invoiceTotalPaid = _currencyService.Round(
            invoicePayments
                .Where(p => p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Captured)
                .Sum(p => p.Amount),
            paymentCurrency);
        if (invoiceTotalPaid <= 0m)
        {
            return (existingRefunds, paymentRefundable);
        }

        var invoiceTotalReversed = _currencyService.Round(
            invoicePayments
                .Where(p => p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund or PaymentType.Chargeback)
                .Sum(p => Math.Abs(p.Amount)),
            paymentCurrency);
        var priorStoreCreditSettled = _currencyService.Round(
            completedStoreCreditAmounts.Sum(),
            paymentCurrency);
        var invoiceNetRemaining = _currencyService.Round(
            Math.Max(0m, invoiceTotalPaid - invoiceTotalReversed - priorStoreCreditSettled - openRefunds.Sum(a => a.Amount)),
            paymentCurrency);

        return (existingRefunds, Math.Min(paymentRefundable, invoiceNetRemaining));
    }

    internal const string PendingCapturesExtendedDataKey = "Merchello:PendingCaptures";

    private static bool MatchesRefundTransactionId(string? storedTransactionId, string candidateRefundTransactionId)
    {
        if (string.IsNullOrWhiteSpace(storedTransactionId) || string.IsNullOrWhiteSpace(candidateRefundTransactionId))
        {
            return false;
        }

        if (string.Equals(storedTransactionId, candidateRefundTransactionId, StringComparison.Ordinal))
        {
            return true;
        }

        if (!storedTransactionId.Contains(',', StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var token in storedTransactionId.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(token, candidateRefundTransactionId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, string> ReadPendingCapturesMap(Dictionary<string, object>? extendedData)
    {
        if (extendedData == null || !extendedData.TryGetValue(PendingCapturesExtendedDataKey, out var raw))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var json = raw?.UnwrapJsonElement()?.ToString();
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return parsed != null
                ? new Dictionary<string, string>(parsed, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static void RecordPendingCaptureEntry(
        Dictionary<string, object> extendedData,
        string captureTransactionId,
        Guid paymentId)
    {
        var map = ReadPendingCapturesMap(extendedData);
        map[captureTransactionId] = paymentId.ToString("D");
        extendedData[PendingCapturesExtendedDataKey] = JsonSerializer.Serialize(map);
    }

    internal static bool TryResolvePendingCapturePaymentId(
        Dictionary<string, object>? extendedData,
        string? captureTransactionId,
        out Guid paymentId)
    {
        paymentId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(captureTransactionId))
        {
            return false;
        }

        var map = ReadPendingCapturesMap(extendedData);
        return map.TryGetValue(captureTransactionId.Trim(), out var rawId) &&
               Guid.TryParse(rawId, out paymentId) &&
               paymentId != Guid.Empty;
    }

    internal static bool HasPendingCaptureForPayment(
        Dictionary<string, object>? extendedData,
        string? captureTransactionId,
        Guid paymentId)
    {
        var map = ReadPendingCapturesMap(extendedData);
        if (map.Count == 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(captureTransactionId) &&
            map.TryGetValue(captureTransactionId.Trim(), out var mapped) &&
            Guid.TryParse(mapped, out var mappedId) &&
            mappedId == paymentId)
        {
            return true;
        }

        return map.Values.Any(v => MayBePendingFor(v, paymentId));
    }

    // One that cannot be read can be of any payment
    private static bool MayBePendingFor(string storedId, Guid paymentId) => !Guid.TryParse(storedId, out var id) || id == paymentId;

    internal static bool RemovePendingCaptureEntry(
        Dictionary<string, object> extendedData,
        string? captureTransactionId,
        Guid paymentId)
    {
        var map = ReadPendingCapturesMap(extendedData);
        if (map.Count == 0)
        {
            return false;
        }

        var removed = false;
        if (!string.IsNullOrWhiteSpace(captureTransactionId))
        {
            removed |= map.Remove(captureTransactionId.Trim());
        }

        var keysForPayment = map
            .Where(kvp => MayBePendingFor(kvp.Value, paymentId))
            .Select(kvp => kvp.Key)
            .ToList();
        foreach (var key in keysForPayment)
        {
            removed |= map.Remove(key);
        }

        if (!removed)
        {
            return false;
        }

        if (map.Count == 0)
        {
            extendedData.Remove(PendingCapturesExtendedDataKey);
        }
        else
        {
            extendedData[PendingCapturesExtendedDataKey] = JsonSerializer.Serialize(map);
        }

        return true;
    }
}
