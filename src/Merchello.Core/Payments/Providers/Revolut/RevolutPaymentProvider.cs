using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Revolut.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Providers.Revolut;

/// <summary>
/// Revolut payment provider using the Revolut Merchant API (Hosted Checkout).
/// Supports Revolut Pay, credit/debit cards, Apple Pay, Google Pay, auth-and-capture,
/// refunds, payment links, and signed webhook notifications.
/// </summary>
public partial class RevolutPaymentProvider(
    ILogger<RevolutPaymentProvider> logger,
    ICurrencyService? currencyService = null,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase
{
    private const string ProviderAlias = "revolut";
    private const string MethodAlias = "revolut";
    private const string ProductionBaseUrl = "https://merchant.revolut.com/api";
    private const string SandboxBaseUrl = "https://sandbox-merchant.revolut.com/api";
    private const string DefaultApiVersion = "2026-10-06";
    private const string DefaultCaptureMode = "automatic";
    private const long WebhookTimestampToleranceMs = 5 * 60 * 1000L;
    private const int MaxIdempotencyKeyLength = 50;

    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "ISK", "JPY", "KMF", "KRW", "MGA", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
    };

    private static readonly HashSet<string> ThreeDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BHD", "IQD", "JOD", "KWD", "LYD", "OMR", "TND"
    };

    private static readonly Lazy<HttpClient> FallbackHttpClient = new(() => new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        UseProxy = false,
        Proxy = null,
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    });

    private sealed record RevolutConfig(
        string? SecretKey,
        string? WebhookSigningSecret,
        string CaptureMode,
        string ApiVersion,
        string BaseUrl,
        bool IsTestMode)
    {
        public bool IsConfigured => !string.IsNullOrWhiteSpace(SecretKey);
    }

    private volatile RevolutConfig? _config;

    /// <summary>
    /// Whether the provider is configured in test/sandbox mode.
    /// </summary>
    public bool IsTestMode => _config?.IsTestMode ?? true;

    /// <inheritdoc />
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Revolut",
        Icon = "icon-credit-card",
        IconHtml = ProviderBrandLogoCatalog.Revolut,
        Description = "Accept payments via Revolut Checkout, including Revolut Pay, credit/debit cards, Apple Pay, and Google Pay.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = true,
        SupportsVaultedPayments = false,
        SetupInstructions = """
            ## Revolut Setup Instructions

            ### 1. Create a Revolut Merchant Account

            1. Sign in to [Revolut Business](https://business.revolut.com) (or [Sandbox](https://sandbox-business.revolut.com) for testing)
            2. Navigate to **Merchant → APIs**
            3. Copy your **Secret API Key**

            ### 2. Configure API Credentials

            - **Secret API Key**: Your Revolut Merchant Secret API Key (`sk_sandbox_...` for Sandbox or `sk_...` for Production)
            - **Webhook Signing Secret**: Your webhook signing secret (`wsk_...`) for `Revolut-Signature` verification
            - **Capture Mode**: Choose **Automatic** for immediate capture or **Manual** for authorize-then-capture
            - **API Version**: Defaults to `2026-10-06`

            ### 3. Configure Webhooks

            Register a webhook endpoint in the Revolut Merchant portal or via the Merchant Webhooks API:
            ```
            https://your-site.com/umbraco/merchello/webhooks/payments/revolut
            ```
            For **Multi-Store** setups with per-store Revolut credentials, use the store-scoped webhook URL:
            ```
            https://your-site.com/umbraco/merchello/webhooks/payments/revolut/{storeKey}
            ```
            Subscribe to these events:
            - `ORDER_COMPLETED`
            - `ORDER_AUTHORISED`
            - `ORDER_PAYMENT_DECLINED`
            - `ORDER_PAYMENT_FAILED`
            - `ORDER_CANCELLED`
            - `ORDER_FAILED` (also reports refunds that fail after Revolut accepted them)
            - `DISPUTE_ACTION_REQUIRED`
            - `DISPUTE_UNDER_REVIEW`
            - `DISPUTE_WON`
            - `DISPUTE_LOST`

            ### 4. Going Live

            1. Replace sandbox keys with production keys from Revolut Business
            2. Register your production webhook endpoint and copy its signing secret
            3. Uncheck **Test Mode** in provider settings
            """
    };

    /// <inheritdoc />
    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = MethodAlias,
            DisplayName = "Revolut Checkout",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Revolut,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Revolut,
            Description = "Pay with Revolut Pay, credit/debit card, Apple Pay, or Google Pay.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = true,
            DefaultSortOrder = 10,
            MethodType = null
        }
    ];

    /// <inheritdoc />
    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new()
            {
                Key = "secretKey",
                Label = "Secret API Key",
                Description = "Your Revolut Merchant Secret API Key",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "sk_..."
            },
            new()
            {
                Key = "webhookSigningSecret",
                Label = "Webhook Signing Secret",
                Description = "Signing secret (wsk_...) used to verify Revolut-Signature webhook headers",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = false,
                Placeholder = "wsk_..."
            },
            new()
            {
                Key = "captureMode",
                Label = "Capture Mode",
                Description = "Choose whether payments are captured automatically or authorized for manual capture",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = DefaultCaptureMode,
                Options =
                [
                    new SelectOption { Value = "automatic", Label = "Automatic" },
                    new SelectOption { Value = "manual", Label = "Manual" }
                ]
            },
            new()
            {
                Key = "apiVersion",
                Label = "API Version",
                Description = "Revolut Merchant API version sent in the Revolut-Api-Version header",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = DefaultApiVersion,
                Placeholder = DefaultApiVersion
            }
        ]);
    }

    /// <inheritdoc />
    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        if (configuration is null)
        {
            _config = null;
            return;
        }

        var isTestMode = configuration.IsTestMode;
        var configuredVersion = configuration.GetValue("apiVersion");

        _config = new RevolutConfig(
            SecretKey: configuration.GetValue("secretKey")?.Trim(),
            WebhookSigningSecret: configuration.GetValue("webhookSigningSecret")?.Trim(),
            CaptureMode: NormalizeCaptureMode(configuration.GetValue("captureMode")),
            ApiVersion: string.IsNullOrWhiteSpace(configuredVersion)
                ? DefaultApiVersion
                : configuredVersion.Trim(),
            BaseUrl: isTestMode ? SandboxBaseUrl : ProductionBaseUrl,
            IsTestMode: isTestMode);
    }

    // =====================================================
    // Payment Flow
    // =====================================================

    /// <inheritdoc />
    public override async Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            return PaymentSessionResult.Failed("Revolut is not configured. Please add your Merchant Secret API Key.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return PaymentSessionResult.Failed("Currency code is required for Revolut payment.");
        }

        try
        {
            var currency = request.Currency.Trim().ToUpperInvariant();
            var amountMinorUnits = ToMinorUnits(request.Amount, currency);
            var redirectUrl = BuildRedirectUrl(request.ReturnUrl, request.InvoiceId);

            var orderRequest = new RevolutOrderRequest
            {
                Amount = amountMinorUnits,
                Currency = currency,
                CaptureMode = config.CaptureMode,
                Description = string.IsNullOrWhiteSpace(request.Description)
                    ? $"Order #{request.InvoiceId}"
                    : request.Description,
                MerchantOrderData = new RevolutMerchantOrderData { Reference = request.InvoiceId.ToString() },
                Customer = !string.IsNullOrWhiteSpace(request.CustomerEmail)
                    ? new RevolutCustomer { Email = request.CustomerEmail.Trim() }
                    : null,
                RedirectUrl = string.IsNullOrWhiteSpace(redirectUrl) ? null : redirectUrl,
                Metadata = request.Metadata is { Count: > 0 }
                    ? new Dictionary<string, string>(request.Metadata)
                    : null
            };

            var json = JsonSerializer.Serialize(orderRequest, RevolutJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(config, HttpMethod.Post, "orders", json);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseError(responseBody, $"Revolut order creation failed with status {(int)response.StatusCode}.");
                logger.LogWarning("Revolut order creation failed: {StatusCode} ({ErrorCode}) - {Error}",
                    response.StatusCode, errorCode, errorMessage);
                return PaymentSessionResult.Failed(errorMessage, errorCode);
            }

            var order = JsonSerializer.Deserialize<RevolutOrderResponse>(responseBody, RevolutJsonOptions.Default);
            if (order is null || string.IsNullOrWhiteSpace(order.Id) || string.IsNullOrWhiteSpace(order.CheckoutUrl))
            {
                return PaymentSessionResult.Failed("Revolut did not return a valid checkout URL.");
            }

            return PaymentSessionResult.Redirect(order.CheckoutUrl, order.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error creating Revolut payment session for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed($"Network error communicating with Revolut: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Revolut payment session for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            return PaymentResult.TransientFailure("Revolut is not configured.");
        }

        var orderId = request.SessionId;
        if (string.IsNullOrWhiteSpace(orderId))
        {
            orderId = request.RedirectParams?.GetValueOrDefault("order_id")
                ?? request.RedirectParams?.GetValueOrDefault("sessionId");
        }

        if (string.IsNullOrWhiteSpace(orderId))
        {
            return PaymentResult.Failed("Revolut order ID is required.");
        }

        try
        {
            using var httpRequest = CreateHttpRequest(config, HttpMethod.Get, $"orders/{Uri.EscapeDataString(orderId)}");
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseError(responseBody, $"Failed to retrieve Revolut order with status {(int)response.StatusCode}.");
                logger.LogWarning("Revolut order lookup failed for {OrderId}: {StatusCode} ({ErrorCode}) - {Error}",
                    orderId, response.StatusCode, errorCode, errorMessage);
                return response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest
                    ? PaymentResult.Failed(errorMessage, "payment_not_found")
                    : PaymentResult.TransientFailure(errorMessage, errorCode);
            }

            var order = JsonSerializer.Deserialize<RevolutOrderResponse>(responseBody, RevolutJsonOptions.Default);
            if (order is null)
            {
                return PaymentResult.TransientFailure("Invalid Revolut order response.");
            }

            var merchantReference = ResolveMerchantReference(order);
            if (request.InvoiceId != Guid.Empty)
            {
                if (string.IsNullOrWhiteSpace(merchantReference) ||
                    !Guid.TryParse(merchantReference.Trim(), out var orderInvoiceId) ||
                    orderInvoiceId != request.InvoiceId)
                {
                    logger.LogWarning(
                        "Revolut order {OrderId} merchant reference '{MerchantReference}' is missing or does not match requested invoice {InvoiceId}.",
                        orderId, merchantReference, request.InvoiceId);
                    return string.IsNullOrWhiteSpace(merchantReference)
                        ? PaymentMismatch.CreateWithoutReference(
                            order.State?.Trim().ToLowerInvariant() is "cancelled" or "canceled" or "failed",
                            order.Id ?? orderId)
                        : PaymentResult.Failed("Order does not match the requested invoice.", "invoice_mismatch");
                }
            }

            var transactionId = !string.IsNullOrWhiteSpace(order.Id) ? order.Id : orderId;
            var resolvedCurrency = ResolveOrderCurrency(order, request.CurrencyCode);

            if (!string.IsNullOrWhiteSpace(request.CurrencyCode) &&
                !string.IsNullOrWhiteSpace(resolvedCurrency) &&
                !string.Equals(request.CurrencyCode.Trim(), resolvedCurrency, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Revolut order {OrderId} currency '{OrderCurrency}' does not match requested invoice currency '{RequestedCurrency}'.",
                    orderId, resolvedCurrency, request.CurrencyCode);
                return PaymentMismatch.Create(
                    order.State?.Trim().ToLowerInvariant() is "completed" or "authorised" or "authorized" or "processing",
                    "Order currency does not match the requested invoice currency.",
                    "currency_mismatch",
                    transactionId);
            }

            var resolvedAmount = ResolveOrderAmount(order, resolvedCurrency, request.Amount ?? 0m);
            var normalizedState = order.State?.Trim().ToLowerInvariant();

            return normalizedState switch
            {
                "completed" => PaymentResult.Completed(
                    transactionId,
                    ResolveCapturedMinorAmount(order) is { } captured && !string.IsNullOrWhiteSpace(resolvedCurrency)
                        ? FromMinorUnits(captured, resolvedCurrency)
                        : resolvedAmount),
                "authorised" or "authorized" => PaymentResult.Authorized(transactionId, resolvedAmount),
                "pending" or "processing" => PaymentResult.Pending(transactionId, resolvedAmount),
                "cancelled" or "canceled" => PaymentResult.Cancelled("Revolut payment was cancelled."),
                "failed" => PaymentResult.Declined("Revolut payment failed.", "payment_failed"),
                _ => PaymentResult.TransientFailure($"Unexpected Revolut order state: {order.State ?? "unknown"}")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error retrieving Revolut order {OrderId}", orderId);
            return PaymentResult.TransientFailure($"Network error communicating with Revolut: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing Revolut payment for order {OrderId}", orderId);
            return PaymentResult.TransientFailure(ex.Message);
        }
    }

    // =====================================================
    // Capture
    // =====================================================

    /// <inheritdoc />
    public override Task<PaymentCaptureResult> CapturePaymentAsync(
        string transactionId,
        decimal? amount = null,
        CancellationToken cancellationToken = default)
        => CapturePaymentAsync(transactionId, amount, currencyCode: null, cancellationToken);

    /// <inheritdoc />
    public override Task<PaymentCaptureResult> CapturePaymentAsync(
        string transactionId,
        decimal? amount,
        string? currencyCode,
        CancellationToken cancellationToken = default)
        => CapturePaymentAsync(
            new PaymentCaptureRequest { TransactionId = transactionId, Amount = amount, CurrencyCode = currencyCode },
            cancellationToken);

    /// <inheritdoc />
    public async Task<PaymentCaptureResult> CapturePaymentAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        var (transactionId, amount, currencyCode) = (request.TransactionId, request.Amount, request.CurrencyCode);
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            return PaymentCaptureResult.Failure("Revolut is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentCaptureResult.Failure("Transaction ID is required.");
        }

        if (amount.HasValue && amount.Value <= 0)
        {
            return PaymentCaptureResult.Failure("Capture amount must be greater than zero.");
        }

        try
        {
            var normalizedCurrency = !string.IsNullOrWhiteSpace(currencyCode)
                ? currencyCode.Trim().ToUpperInvariant()
                : null;

            string jsonBody;
            if (amount.HasValue)
            {
                if (string.IsNullOrWhiteSpace(normalizedCurrency))
                {
                    var existingOrder = await FetchOrderAsync(
                        config,
                        transactionId,
                        "partial capture currency resolution",
                        cancellationToken);
                    normalizedCurrency = ResolveOrderCurrency(existingOrder, fallbackCurrency: null);
                    if (string.IsNullOrWhiteSpace(normalizedCurrency))
                    {
                        return PaymentCaptureResult.Failure("Unable to determine order currency for partial capture.");
                    }
                }

                var minorUnits = ToMinorUnits(amount.Value, normalizedCurrency);
                jsonBody = JsonSerializer.Serialize(new { amount = minorUnits }, RevolutJsonOptions.Default);
            }
            else
            {
                jsonBody = "{}";
            }

            using var httpRequest = CreateHttpRequest(
                config,
                HttpMethod.Post,
                $"orders/{Uri.EscapeDataString(transactionId)}/capture",
                jsonBody);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseError(responseBody, $"Revolut capture failed with status {(int)response.StatusCode}.");
                logger.LogWarning("Revolut capture failed for {TransactionId}: {StatusCode} ({ErrorCode}) - {Error}",
                    transactionId, response.StatusCode, errorCode, errorMessage);
                return CaptureFailure.FromStatus((int)response.StatusCode, errorMessage, errorCode);
            }

            if (string.IsNullOrWhiteSpace(responseBody))
            {
                logger.LogError(
                    "Revolut capture for order {TransactionId} returned HTTP {StatusCode} with an empty body; failing closed.",
                    transactionId,
                    (int)response.StatusCode);
                return PaymentCaptureResult.Failure("Revolut returned an empty response body for capture.", PaymentCaptureErrorCodes.OutcomeUnknown);
            }

            RevolutOrderResponse? order;
            try
            {
                order = JsonSerializer.Deserialize<RevolutOrderResponse>(responseBody, RevolutJsonOptions.Default);
            }
            catch (JsonException ex)
            {
                logger.LogError(
                    ex,
                    "Revolut capture for order {TransactionId} returned HTTP {StatusCode} with unreadable JSON; failing closed.",
                    transactionId,
                    (int)response.StatusCode);
                return PaymentCaptureResult.Failure("Revolut returned an unreadable response body for capture.", PaymentCaptureErrorCodes.OutcomeUnknown);
            }

            if (order is null)
            {
                logger.LogError(
                    "Revolut capture for order {TransactionId} deserialized to null; failing closed.",
                    transactionId);
                return PaymentCaptureResult.Failure("Revolut returned an empty order payload for capture.", PaymentCaptureErrorCodes.OutcomeUnknown);
            }

            var captureState = order?.State?.Trim().ToLowerInvariant();
            if (captureState is "failed" or "cancelled" or "canceled")
            {
                logger.LogWarning(
                    "Revolut capture for order {TransactionId} returned terminal state '{State}'",
                    transactionId, order?.State);
                return PaymentCaptureResult.Failure($"Revolut capture {captureState}.", captureState);
            }

            if (captureState != "completed")
            {
                logger.LogWarning("Revolut capture for order {TransactionId} returned state '{State}'", transactionId, order?.State);
                return CaptureFailure.Unclear($"Revolut has not completed the capture yet (state: {order?.State}).");
            }

            var capturedId = !string.IsNullOrWhiteSpace(order?.Id) ? order.Id : transactionId;
            var resolvedCurrency = ResolveOrderCurrency(order, normalizedCurrency);
            var capturedMinor = ResolveCapturedMinorAmount(order);
            var capturedAmount = capturedMinor.HasValue && !string.IsNullOrWhiteSpace(resolvedCurrency)
                ? FromMinorUnits(capturedMinor.Value, resolvedCurrency)
                : amount ?? ResolveOrderAmount(order, resolvedCurrency, 0m);

            return PaymentCaptureResult.Successful(capturedId, capturedAmount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error capturing Revolut order {TransactionId}", transactionId);
            return CaptureFailure.FromException(ex, $"Network error communicating with Revolut: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing Revolut order {TransactionId}", transactionId);
            return CaptureFailure.FromException(ex, ex.Message);
        }
    }

    // =====================================================
    // Void / Cancel Authorization
    // =====================================================

    /// <inheritdoc />
    public override async Task<PaymentVoidResult> VoidPaymentAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            return PaymentVoidResult.Failure("Revolut is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentVoidResult.Failure("Transaction ID is required.");
        }

        try
        {
            using var httpRequest = CreateHttpRequest(
                config,
                HttpMethod.Post,
                $"orders/{Uri.EscapeDataString(transactionId)}/cancel",
                "{}");
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseError(responseBody, $"Revolut order cancel failed with status {(int)response.StatusCode}.");
                logger.LogWarning("Revolut void/cancel failed for {TransactionId}: {StatusCode} ({ErrorCode}) - {Error}",
                    transactionId, response.StatusCode, errorCode, errorMessage);
                return PaymentVoidResult.Failure(errorMessage, errorCode);
            }

            RevolutOrderResponse? order = null;
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                try
                {
                    order = JsonSerializer.Deserialize<RevolutOrderResponse>(responseBody, RevolutJsonOptions.Default);
                }
                catch (JsonException ex)
                {
                    logger.LogError(
                        ex,
                        "Revolut cancel/void for order {TransactionId} returned HTTP {StatusCode} with unreadable JSON; failing closed.",
                        transactionId,
                        (int)response.StatusCode);
                    return PaymentVoidResult.Failure("Revolut returned an unreadable response body for cancel.", "invalid_response");
                }

                if (order is null)
                {
                    logger.LogError(
                        "Revolut cancel/void for order {TransactionId} deserialized to null; failing closed.",
                        transactionId);
                    return PaymentVoidResult.Failure("Revolut returned an empty order payload for cancel.", "invalid_response");
                }
            }
            else if (response.StatusCode != System.Net.HttpStatusCode.NoContent)
            {
                logger.LogError(
                    "Revolut cancel/void for order {TransactionId} returned HTTP {StatusCode} with an empty body; failing closed.",
                    transactionId,
                    (int)response.StatusCode);
                return PaymentVoidResult.Failure("Revolut returned an empty response body for cancel.", "invalid_response");
            }

            if (string.Equals(order?.State?.Trim(), "failed", StringComparison.OrdinalIgnoreCase))
            {
                return PaymentVoidResult.Failure("Revolut order cancel failed.", "failed");
            }

            var cancelledId = !string.IsNullOrWhiteSpace(order?.Id) ? order.Id : transactionId;
            return PaymentVoidResult.Successful(cancelledId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error cancelling Revolut order {TransactionId}", transactionId);
            return PaymentVoidResult.Failure($"Network error communicating with Revolut: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error cancelling Revolut order {TransactionId}", transactionId);
            return PaymentVoidResult.Failure(ex.Message);
        }
    }

    // =====================================================
    // Refunds
    // =====================================================

    /// <inheritdoc />
    public override async Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            return RefundResult.Refused("Revolut is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Refused("Transaction ID is required.");
        }

        if (request.Amount.HasValue && request.Amount.Value <= 0m)
        {
            return RefundResult.Refused("Refund amount must be greater than zero.");
        }

        var isSent = false;
        try
        {
            var currency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
                ? request.CurrencyCode.Trim().ToUpperInvariant()
                : null;
            var refundAmount = request.Amount;

            // When currency or amount is omitted, fetch the Revolut order to resolve currency and full refundable amount
            if (string.IsNullOrWhiteSpace(currency) || !refundAmount.HasValue)
            {
                var existingOrder = await FetchOrderAsync(
                    config,
                    request.TransactionId,
                    "refund amount and currency resolution",
                    cancellationToken);

                if (existingOrder is not null)
                {
                    currency ??= ResolveOrderCurrency(existingOrder, fallbackCurrency: null);
                    if (!refundAmount.HasValue && !string.IsNullOrWhiteSpace(currency))
                    {
                        var orderMinorAmount = ResolveCapturedMinorAmount(existingOrder)
                            ?? existingOrder.Amount
                            ?? existingOrder.OrderAmount?.Value;
                        if (orderMinorAmount is > 0)
                        {
                            refundAmount = FromMinorUnits(orderMinorAmount.Value, currency);
                        }
                    }
                }

                refundAmount ??= request.OriginalAmount;
            }

            if (string.IsNullOrWhiteSpace(currency))
            {
                return RefundResult.Refused("Currency code is required for Revolut refund.");
            }

            if (!refundAmount.HasValue || refundAmount.Value <= 0m)
            {
                return RefundResult.Refused("Refund amount must be greater than zero.");
            }

            var refundPayload = new RevolutRefundRequest
            {
                Amount = ToMinorUnits(refundAmount.Value, currency),
                Currency = currency,
                Description = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
                MerchantOrderData = string.IsNullOrWhiteSpace(request.IdempotencyKey)
                    ? null
                    : new RevolutMerchantOrderData { Reference = request.IdempotencyKey.Trim() }
            };

            var json = JsonSerializer.Serialize(refundPayload, RevolutJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(
                config,
                HttpMethod.Post,
                $"orders/{Uri.EscapeDataString(request.TransactionId)}/refund",
                json,
                request.IdempotencyKey);
            isSent = true;
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseError(responseBody, $"Revolut refund failed with status {(int)response.StatusCode}.");
                logger.LogWarning("Revolut refund failed for {TransactionId}: {StatusCode} ({ErrorCode}) - {Error}",
                    request.TransactionId, response.StatusCode, errorCode, errorMessage);
                return RefundFailure.FromStatus((int)response.StatusCode, errorMessage, errorCode);
            }

            if (string.IsNullOrWhiteSpace(responseBody))
            {
                logger.LogError(
                    "Revolut refund for order {TransactionId} returned HTTP {StatusCode} with an empty body; failing closed.",
                    request.TransactionId,
                    (int)response.StatusCode);
                return RefundResult.Failure("Revolut returned an empty response body for refund; refund status could not be verified.", "invalid_response");
            }

            RevolutOrderResponse? refundOrder;
            try
            {
                refundOrder = JsonSerializer.Deserialize<RevolutOrderResponse>(responseBody, RevolutJsonOptions.Default);
            }
            catch (JsonException ex)
            {
                logger.LogError(
                    ex,
                    "Revolut refund for order {TransactionId} returned HTTP {StatusCode} with unreadable JSON; failing closed.",
                    request.TransactionId,
                    (int)response.StatusCode);
                return RefundResult.Failure("Revolut returned an unreadable response body for refund; refund status could not be verified.", "invalid_response");
            }

            if (refundOrder is null)
            {
                logger.LogError(
                    "Revolut refund for order {TransactionId} deserialized to null; failing closed.",
                    request.TransactionId);
                return RefundResult.Failure("Revolut returned an empty order payload for refund; refund status could not be verified.", "invalid_response");
            }

            var refundState = refundOrder.State?.Trim().ToLowerInvariant();
            if (refundState is "failed" or "cancelled" or "canceled")
            {
                var declineReason = refundOrder.Payments?
                    .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.DeclineReason))
                    ?.DeclineReason?.Trim();
                var message = !string.IsNullOrWhiteSpace(declineReason)
                    ? $"Revolut refund {refundState}: {declineReason}"
                    : $"Revolut refund {refundState}.";
                logger.LogWarning(
                    "Revolut refund for {TransactionId} returned terminal state '{State}' (DeclineReason={DeclineReason})",
                    request.TransactionId, refundOrder.State, declineReason);
                return RefundResult.Refused(message, declineReason ?? refundState);
            }

            // Revolut Merchant API 2026-09-22+ may return HTTP 200 for declined Revolut Pay refunds
            // with decline_reason or failed/declined state on payments[].
            var declinedPayment = refundOrder.Payments?.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.DeclineReason) ||
                string.Equals(p.State?.Trim(), "failed", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.State?.Trim(), "declined", StringComparison.OrdinalIgnoreCase));

            if (declinedPayment is not null)
            {
                var reason = !string.IsNullOrWhiteSpace(declinedPayment.DeclineReason)
                    ? declinedPayment.DeclineReason.Trim()
                    : declinedPayment.State?.Trim() ?? "declined";
                logger.LogWarning(
                    "Revolut refund for {TransactionId} was declined on payment {PaymentId} (State={State}, DeclineReason={DeclineReason})",
                    request.TransactionId, declinedPayment.Id, declinedPayment.State, declinedPayment.DeclineReason);
                return RefundResult.Refused($"Revolut refund was declined: {reason}", reason);
            }

            var trimmedIdempotencyKey = request.IdempotencyKey?.Trim();
            var refundSuffix = !string.IsNullOrEmpty(trimmedIdempotencyKey)
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trimmedIdempotencyKey)))[..12].ToLowerInvariant()
                : Guid.NewGuid().ToString("N")[..12];
            var refundTransactionId = !string.IsNullOrWhiteSpace(refundOrder.Id)
                ? refundOrder.Id
                : $"{request.TransactionId}-refund-{refundSuffix}";
            var refundedAmount = ResolveOrderAmount(refundOrder, currency, refundAmount.Value);

            return RefundResult.Successful(refundTransactionId, refundedAmount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error refunding Revolut order {TransactionId}", request.TransactionId);
            return RefundFailure.FromException(ex, $"Network error communicating with Revolut: {ex.Message}", isSent);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Revolut order {TransactionId}", request.TransactionId);
            return RefundFailure.FromException(ex, ex.Message, isSent);
        }
    }

    // =====================================================
    // Payment Links
    // =====================================================

    /// <inheritdoc />
    public override async Task<PaymentLinkResult> CreatePaymentLinkAsync(
        PaymentLinkRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            return PaymentLinkResult.Failed("Revolut is not configured.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentLinkResult.Failed("Payment link amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return PaymentLinkResult.Failed("Currency code is required for Revolut payment link.");
        }

        try
        {
            var currency = request.Currency.Trim().ToUpperInvariant();
            var orderRequest = new RevolutOrderRequest
            {
                Amount = ToMinorUnits(request.Amount, currency),
                Currency = currency,
                CaptureMode = config.CaptureMode,
                Description = string.IsNullOrWhiteSpace(request.Description)
                    ? $"Payment link for Invoice #{request.InvoiceId}"
                    : request.Description,
                MerchantOrderData = new RevolutMerchantOrderData { Reference = request.InvoiceId.ToString() },
                Customer = !string.IsNullOrWhiteSpace(request.CustomerEmail)
                    ? new RevolutCustomer { Email = request.CustomerEmail.Trim() }
                    : null,
                RedirectUrl = !string.IsNullOrWhiteSpace(request.ReturnUrl) ? request.ReturnUrl.Trim() : null,
                Metadata = request.Metadata is { Count: > 0 }
                    ? new Dictionary<string, string>(request.Metadata)
                    : null
            };

            var json = JsonSerializer.Serialize(orderRequest, RevolutJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(config, HttpMethod.Post, "orders", json);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseError(responseBody, $"Revolut payment link creation failed with status {(int)response.StatusCode}.");
                logger.LogWarning("Revolut payment link creation failed: {StatusCode} ({ErrorCode}) - {Error}",
                    response.StatusCode, errorCode, errorMessage);
                return PaymentLinkResult.Failed(errorMessage, errorCode);
            }

            var order = JsonSerializer.Deserialize<RevolutOrderResponse>(responseBody, RevolutJsonOptions.Default);
            if (order is null || string.IsNullOrWhiteSpace(order.Id) || string.IsNullOrWhiteSpace(order.CheckoutUrl))
            {
                return PaymentLinkResult.Failed("Revolut did not return a valid payment link URL.");
            }

            return PaymentLinkResult.Created(order.CheckoutUrl, order.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error creating Revolut payment link for invoice {InvoiceId}", request.InvoiceId);
            return PaymentLinkResult.Failed($"Network error communicating with Revolut: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Revolut payment link for invoice {InvoiceId}", request.InvoiceId);
            return PaymentLinkResult.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    public override async Task<bool> DeactivatePaymentLinkAsync(
        string providerLinkId,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is not { IsConfigured: true } || string.IsNullOrWhiteSpace(providerLinkId))
        {
            return false;
        }

        try
        {
            using var httpRequest = CreateHttpRequest(
                config,
                HttpMethod.Post,
                $"orders/{Uri.EscapeDataString(providerLinkId)}/cancel",
                "{}");
            using var response = await SendAsync(httpRequest, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                var (errorMessage, errorCode) = ParseError(responseBody, $"Revolut order cancel failed with status {(int)response.StatusCode}.");
                logger.LogWarning("Failed to cancel Revolut payment link {OrderId}: {StatusCode} ({ErrorCode}) - {Error}",
                    providerLinkId, response.StatusCode, errorCode, errorMessage);

                // An order that is paid or cancelled cannot be paid again
                var order = await FetchOrderAsync(config, providerLinkId, "payment link cancellation", cancellationToken);
                return order?.State?.ToLowerInvariant() is "completed" or "cancelled" or "authorised" or "authorized";
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error deactivating Revolut payment link {OrderId}", providerLinkId);
            return false;
        }
    }

    // =====================================================
    // Webhooks
    // =====================================================

    /// <inheritdoc />
    public override Task<bool> ValidateWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (IsSkipValidation(headers) && config?.IsTestMode == true)
        {
            return Task.FromResult(true);
        }

        var webhookSigningSecret = config?.WebhookSigningSecret;
        if (string.IsNullOrWhiteSpace(webhookSigningSecret) || string.IsNullOrEmpty(payload))
        {
            logger.LogWarning("Revolut webhook validation failed: signing secret not configured or empty payload.");
            return Task.FromResult(false);
        }

        if (!TryGetHeader(headers, "Revolut-Signature", out var signatureHeader) ||
            !TryGetHeader(headers, "Revolut-Request-Timestamp", out var timestampHeader))
        {
            logger.LogWarning("Revolut webhook validation failed: missing Revolut-Signature or Revolut-Request-Timestamp header.");
            return Task.FromResult(false);
        }

        var trimmedTimestamp = timestampHeader.Trim();
        if (!TryParseTimestampMilliseconds(trimmedTimestamp, out var timestampMs))
        {
            logger.LogWarning("Revolut webhook validation failed: invalid Revolut-Request-Timestamp header.");
            return Task.FromResult(false);
        }

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (Math.Abs(nowMs - timestampMs) > WebhookTimestampToleranceMs)
        {
            logger.LogWarning("Revolut webhook validation failed: timestamp outside 5-minute tolerance window.");
            return Task.FromResult(false);
        }

        var expectedSignature = ComputeSignature(webhookSigningSecret, trimmedTimestamp, payload);
        var candidates = signatureHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var candidate in candidates)
        {
            if (FixedTimeEqualsUtf8(candidate, expectedSignature))
            {
                return Task.FromResult(true);
            }
        }

        logger.LogWarning("Revolut webhook validation failed: signature mismatch.");
        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public override async Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (string.IsNullOrWhiteSpace(payload))
        {
            return WebhookProcessingResult.Failure("Webhook payload is empty.");
        }

        RevolutWebhookEvent? webhookEvent;
        try
        {
            webhookEvent = JsonSerializer.Deserialize<RevolutWebhookEvent>(payload, RevolutJsonOptions.Default);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid JSON in Revolut webhook payload.");
            return WebhookProcessingResult.Failure("Invalid JSON in Revolut webhook payload.");
        }

        if (webhookEvent is null || string.IsNullOrWhiteSpace(webhookEvent.Event))
        {
            return WebhookProcessingResult.Failure("Revolut webhook payload is missing required event field.");
        }

        var eventName = webhookEvent.Event.Trim();
        var upperEvent = eventName.ToUpperInvariant();
        var isTestSimulation = IsSkipValidation(headers) && config?.IsTestMode == true;

        // Acknowledge recognized non-order events with 200 OK instead of 400 Failure
        if (upperEvent is "PAYOUT_INITIATED" or "ORDER_PAYMENT_AUTHENTICATED")
        {
            var nonOrderTxId = !string.IsNullOrWhiteSpace(webhookEvent.OrderId)
                ? webhookEvent.OrderId.Trim()
                : !string.IsNullOrWhiteSpace(webhookEvent.PayoutId)
                    ? webhookEvent.PayoutId.Trim()
                    : !string.IsNullOrWhiteSpace(webhookEvent.Timestamp)
                        ? webhookEvent.Timestamp.Trim()
                        : upperEvent;
            var nonOrderEventId = !string.IsNullOrWhiteSpace(webhookEvent.Timestamp)
                ? $"{nonOrderTxId}:{eventName}:{webhookEvent.Timestamp.Trim()}"
                : $"{nonOrderTxId}:{eventName}";

            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.Unknown,
                transactionId: nonOrderTxId,
                eventId: nonOrderEventId);
        }

        var rawWebhookRef = webhookEvent.MerchantOrderData?.Reference ?? webhookEvent.MerchantOrderExtRef;
        Guid? invoiceId = Guid.TryParse(rawWebhookRef?.Trim(), out var parsedInvoiceId)
            ? parsedInvoiceId
            : null;

        // Handle dispute lifecycle events
        if (upperEvent is "DISPUTE_ACTION_REQUIRED" or "DISPUTE_UNDER_REVIEW" or "DISPUTE_WON" or "DISPUTE_LOST")
        {
            var disputeId = string.IsNullOrWhiteSpace(webhookEvent.DisputeId) ? null : webhookEvent.DisputeId.Trim();
            var disputeOrderId = string.IsNullOrWhiteSpace(webhookEvent.OrderId) ? null : webhookEvent.OrderId.Trim();
            var disputeTxId = disputeId ?? disputeOrderId;

            if (string.IsNullOrWhiteSpace(disputeTxId))
            {
                return WebhookProcessingResult.Failure("Revolut dispute webhook payload is missing dispute_id and order_id.");
            }

            var disputeEventType = upperEvent is "DISPUTE_WON" or "DISPUTE_LOST"
                ? WebhookEventType.DisputeResolved
                : WebhookEventType.DisputeOpened;
            var disputeOutcome = upperEvent switch
            {
                "DISPUTE_WON" => "won",
                "DISPUTE_LOST" => "lost",
                _ => null
            };

            decimal? disputeAmount = null;
            string? disputeCurrency = null;

            if (isTestSimulation)
            {
                disputeCurrency = !string.IsNullOrWhiteSpace(webhookEvent.Currency)
                    ? webhookEvent.Currency.Trim().ToUpperInvariant()
                    : null;

                if (webhookEvent.Amount.HasValue && !string.IsNullOrWhiteSpace(disputeCurrency))
                {
                    disputeAmount = FromMinorUnits(webhookEvent.Amount.Value, disputeCurrency);
                }
            }
            else if (config is { IsConfigured: true } && !string.IsNullOrWhiteSpace(disputeOrderId))
            {
                var disputeOrder = await FetchOrderAsync(config, disputeOrderId, "dispute webhook processing", cancellationToken);
                if (disputeOrder is not null)
                {
                    disputeCurrency = ResolveOrderCurrency(disputeOrder, null);
                    var rawMinor = disputeOrder.Amount ?? disputeOrder.OrderAmount?.Value;
                    if (rawMinor.HasValue && !string.IsNullOrWhiteSpace(disputeCurrency))
                    {
                        disputeAmount = FromMinorUnits(rawMinor.Value, disputeCurrency);
                    }

                    var fetchedRef = ResolveMerchantReference(disputeOrder);
                    if (!invoiceId.HasValue && Guid.TryParse(fetchedRef?.Trim(), out var fetchedDisputeInvoiceId))
                    {
                        invoiceId = fetchedDisputeInvoiceId;
                    }
                }
            }

            var disputeResult = WebhookProcessingResult.Successful(
                eventType: disputeEventType,
                transactionId: disputeTxId,
                invoiceId: invoiceId,
                amount: disputeAmount,
                eventId: $"{disputeTxId}:{eventName}",
                currencyCode: disputeCurrency,
                originalTransactionId: disputeOrderId,
                reason: string.IsNullOrWhiteSpace(webhookEvent.Reason) ? null : webhookEvent.Reason.Trim(),
                disputeOutcome: disputeOutcome);
            disputeResult.OccurredAtUtc =
                DateTime.TryParse(webhookEvent.Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var occurredAtUtc)
                    ? occurredAtUtc
                    : null;
            return disputeResult;
        }

        if (string.IsNullOrWhiteSpace(webhookEvent.OrderId))
        {
            return WebhookProcessingResult.Failure("Revolut webhook payload is missing required event or order_id fields.");
        }

        var orderId = webhookEvent.OrderId.Trim();
        var eventId = upperEvent is "ORDER_PAYMENT_DECLINED" or "ORDER_PAYMENT_FAILED" &&
                      !string.IsNullOrWhiteSpace(webhookEvent.Timestamp)
            ? $"{orderId}:{eventName}:{webhookEvent.Timestamp.Trim()}"
            : $"{orderId}:{eventName}";

        var eventType = upperEvent switch
        {
            "ORDER_COMPLETED" => WebhookEventType.PaymentCompleted,
            "ORDER_AUTHORISED" => WebhookEventType.PaymentCompleted,
            "ORDER_PAYMENT_DECLINED" => WebhookEventType.PaymentFailed,
            "ORDER_PAYMENT_FAILED" => WebhookEventType.PaymentFailed,
            "ORDER_FAILED" => WebhookEventType.PaymentFailed,
            "ORDER_CANCELLED" => WebhookEventType.PaymentCancelled,
            _ => WebhookEventType.Unknown
        };

        decimal? amount = null;
        string? currency = null;
        var isAuthorizedOnly = upperEvent == "ORDER_AUTHORISED";
        var isCapturedTotal = false;
        var isCapturedAmountUnknown = false;
        var hasEnded = false;

        if (eventType != WebhookEventType.Unknown)
        {
            if (isTestSimulation)
            {
                currency = !string.IsNullOrWhiteSpace(webhookEvent.Currency)
                    ? webhookEvent.Currency.Trim().ToUpperInvariant()
                    : null;

                if (webhookEvent.Amount.HasValue && !string.IsNullOrWhiteSpace(currency))
                {
                    amount = FromMinorUnits(webhookEvent.Amount.Value, currency);
                }
            }
            else if (config is { IsConfigured: true })
            {
                var orderDetails = await FetchOrderAsync(config, orderId, "webhook processing", cancellationToken);
                if (orderDetails is not null)
                {
                    // Verify authoritative order state aligns with ORDER_COMPLETED / ORDER_AUTHORISED webhook event
                    var normalizedOrderState = orderDetails.State?.Trim().ToLowerInvariant();
                    if (upperEvent == "ORDER_COMPLETED" && normalizedOrderState != "completed")
                    {
                        logger.LogWarning(
                            "Revolut ORDER_COMPLETED webhook for order {OrderId} does not align with authoritative order state '{State}'.",
                            orderId, orderDetails.State);
                        return WebhookProcessingResult.Failure(
                            $"Revolut order '{orderId}' state '{orderDetails.State ?? "unknown"}' does not match ORDER_COMPLETED event.");
                    }

                    // Refunds are separate Revolut orders that raise the same ORDER_* events as payments
                    if (string.Equals(orderDetails.Type?.Trim(), "refund", StringComparison.OrdinalIgnoreCase))
                    {
                        return await MapRefundOrderEventAsync(config, orderDetails, orderId, eventType, normalizedOrderState, eventId, cancellationToken);
                    }

                    if (!IsPaymentOrder(orderDetails))
                    {
                        logger.LogWarning(
                            "Ignoring Revolut {EventName} webhook: order {OrderId} is a {OrderType}, not a payment.",
                            eventName, orderId, orderDetails.Type);
                        return WebhookProcessingResult.Successful(WebhookEventType.Unknown, orderId, eventId: eventId);
                    }

                    if (upperEvent == "ORDER_AUTHORISED")
                    {
                        if (normalizedOrderState is not ("authorised" or "authorized" or "completed" or "cancelled" or "canceled" or "failed"))
                        {
                            logger.LogWarning(
                                "Revolut ORDER_AUTHORISED webhook for order {OrderId} does not align with authoritative order state '{State}'.",
                                orderId, orderDetails.State);
                            return WebhookProcessingResult.Failure(
                                $"Revolut order '{orderId}' state '{orderDetails.State ?? "unknown"}' does not match ORDER_AUTHORISED event.");
                        }
                    }

                    (eventType, isAuthorizedOnly) = ReadPaymentState(normalizedOrderState, eventType);
                    hasEnded = normalizedOrderState is "failed" or "cancelled" or "canceled";

                    currency = ResolveOrderCurrency(orderDetails, null);
                    var capturedMinorAmount = eventType == WebhookEventType.PaymentCompleted && !isAuthorizedOnly
                        ? ResolveCapturedMinorAmount(orderDetails)
                        : null;
                    isCapturedTotal = capturedMinorAmount.HasValue;
                    isCapturedAmountUnknown = !isCapturedTotal && eventType == WebhookEventType.PaymentCompleted && !isAuthorizedOnly;
                    var rawMinorAmount = capturedMinorAmount ?? orderDetails.Amount ?? orderDetails.OrderAmount?.Value;
                    if (rawMinorAmount.HasValue && !string.IsNullOrWhiteSpace(currency))
                    {
                        amount = FromMinorUnits(rawMinorAmount.Value, currency);
                    }

                    var fetchedMerchantRef = ResolveMerchantReference(orderDetails);
                    if (!invoiceId.HasValue && Guid.TryParse(fetchedMerchantRef?.Trim(), out var fetchedInvoiceId))
                    {
                        invoiceId = fetchedInvoiceId;
                    }
                }
                else
                {
                    // Without the order we cannot tell a payment from a refund; failing makes Revolut deliver it again
                    return WebhookProcessingResult.Failure(
                        $"Failed to retrieve authoritative Revolut order details for order '{orderId}'.");
                }
            }
        }

        return new WebhookProcessingResult
        {
            Success = true,
            EventType = eventType,
            TransactionId = orderId,
            // Ends an authorization that is on record. A declined attempt leaves the order open.
            OriginalTransactionId = hasEnded ? orderId : null,
            InvoiceId = invoiceId,
            Amount = amount,
            EventId = eventId,
            CurrencyCode = currency,
            IsAuthorizedOnly = isAuthorizedOnly,
            IsCapturedTotal = isCapturedTotal,
            IsCapturedAmountUnknown = isCapturedAmountUnknown
        };
    }

    private async Task<WebhookProcessingResult> MapRefundOrderEventAsync(
        RevolutConfig config,
        RevolutOrderResponse refundOrder,
        string refundOrderId,
        WebhookEventType orderEventType,
        string? orderState,
        string eventId,
        CancellationToken cancellationToken)
    {
        var refundEventType = orderState == "completed"
            ? WebhookEventType.RefundCompleted
            : orderEventType is WebhookEventType.PaymentFailed or WebhookEventType.PaymentCancelled
                ? WebhookEventType.RefundFailed
                : WebhookEventType.Unknown;

        var currency = ResolveOrderCurrency(refundOrder, null);
        var minorAmount = refundOrder.Amount ?? refundOrder.OrderAmount?.Value;
        var relatedOrderId = refundOrder.RelatedOrderId?.Trim();
        var reference = ResolveMerchantReference(refundOrder);
        if (refundEventType != WebhookEventType.Unknown && string.IsNullOrWhiteSpace(reference) && !string.IsNullOrWhiteSpace(relatedOrderId))
        {
            // Events are not sent in order, so the payment may not be on record yet. Its invoice tells whether it is ours.
            if (await FetchOrderAsync(config, relatedOrderId, "refund webhook processing", cancellationToken) is not { } paidOrder)
            {
                return WebhookProcessingResult.Failure($"Failed to retrieve Revolut order '{relatedOrderId}' for refund '{refundOrderId}'.");
            }

            reference = ResolveMerchantReference(paidOrder);
        }

        return WebhookProcessingResult.Successful(
            eventType: refundEventType,
            transactionId: refundOrderId,
            invoiceId: Guid.TryParse(reference?.Trim(), out var invoiceId) ? invoiceId : null,
            amount: minorAmount.HasValue && !string.IsNullOrWhiteSpace(currency)
                ? FromMinorUnits(minorAmount.Value, currency)
                : null,
            eventId: eventId,
            currencyCode: currency,
            originalTransactionId: relatedOrderId,
            reason: refundEventType == WebhookEventType.RefundFailed
                ? refundOrder.Payments?.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.DeclineReason))?.DeclineReason?.Trim()
                    ?? orderState
                : null);
    }

    // =====================================================
    // Webhook Testing
    // =====================================================

    /// <inheritdoc />
    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<WebhookEventTemplate> templates =
        [
            new()
            {
                EventType = "ORDER_COMPLETED",
                DisplayName = "Order Completed",
                Description = "Fired when a Revolut order payment has been captured and completed.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "ORDER_AUTHORISED",
                DisplayName = "Order Authorised",
                Description = "Fired when a Revolut order payment has been authorized.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "ORDER_PAYMENT_DECLINED",
                DisplayName = "Order Payment Declined",
                Description = "Fired when a payment attempt for a Revolut order is declined.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "ORDER_PAYMENT_FAILED",
                DisplayName = "Order Payment Failed",
                Description = "Fired when a payment attempt for a Revolut order fails.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "ORDER_CANCELLED",
                DisplayName = "Order Cancelled",
                Description = "Fired when a Revolut order is cancelled.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCancelled
            },
            new()
            {
                EventType = "DISPUTE_ACTION_REQUIRED",
                DisplayName = "Dispute Action Required",
                Description = "Fired when a Revolut payment dispute is opened and requires merchant evidence.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeOpened
            },
            new()
            {
                EventType = "DISPUTE_UNDER_REVIEW",
                DisplayName = "Dispute Under Review",
                Description = "Fired when a Revolut payment dispute is under review.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeOpened
            },
            new()
            {
                EventType = "DISPUTE_WON",
                DisplayName = "Dispute Won",
                Description = "Fired when a Revolut payment dispute is resolved in the merchant's favor.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeResolved
            },
            new()
            {
                EventType = "DISPUTE_LOST",
                DisplayName = "Dispute Lost",
                Description = "Fired when a Revolut payment dispute is resolved in the cardholder's favor.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeResolved
            }
        ];

        return ValueTask.FromResult(templates);
    }

    /// <inheritdoc />
    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

        string payload;
        if (!string.IsNullOrWhiteSpace(parameters.CustomPayload))
        {
            payload = parameters.CustomPayload;
        }
        else
        {
            var orderId = string.IsNullOrWhiteSpace(parameters.TransactionId)
                ? $"rev_ord_{Guid.NewGuid():N}"
                : parameters.TransactionId;
            var invoiceId = (parameters.InvoiceId ?? Guid.NewGuid()).ToString();
            var currency = string.IsNullOrWhiteSpace(parameters.Currency)
                ? "GBP"
                : parameters.Currency.Trim().ToUpperInvariant();
            var isDispute = parameters.EventType.Trim().StartsWith("DISPUTE_", StringComparison.OrdinalIgnoreCase);

            var testEvent = new RevolutWebhookEvent
            {
                Event = parameters.EventType,
                OrderId = orderId,
                MerchantOrderExtRef = invoiceId,
                Timestamp = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                DisputeId = isDispute ? $"rev_disp_{Guid.NewGuid():N}"[..20] : null,
                Reason = isDispute ? "fraudulent" : null,
                DueBy = isDispute ? DateTime.UtcNow.AddDays(7).ToString("O", CultureInfo.InvariantCulture) : null,
                Amount = ToMinorUnits(parameters.Amount, currency),
                Currency = currency
            };

            payload = JsonSerializer.Serialize(testEvent, RevolutJsonOptions.Default);
        }

        var webhookSigningSecret = config?.WebhookSigningSecret;
        var signature = !string.IsNullOrWhiteSpace(webhookSigningSecret)
            ? ComputeSignature(webhookSigningSecret, timestamp, payload)
            : "v1=test_signature";

        IDictionary<string, string> headers = new Dictionary<string, string>
        {
            ["Content-Type"] = "application/json",
            ["Revolut-Request-Timestamp"] = timestamp,
            ["Revolut-Signature"] = signature
        };

        return ValueTask.FromResult((payload, headers));
    }

    // =====================================================
    // Helpers
    // =====================================================

    private HttpClient GetHttpClient() =>
        httpClientFactory?.CreateClient("Revolut") ?? FallbackHttpClient.Value;

    private static HttpRequestMessage CreateHttpRequest(
        RevolutConfig config,
        HttpMethod method,
        string relativePath,
        string? jsonBody = null,
        string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(method, $"{config.BaseUrl}/{relativePath.TrimStart('/')}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.SecretKey);
        request.Headers.Add("Revolut-Api-Version", config.ApiVersion);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var key = idempotencyKey.Trim();
            request.Headers.TryAddWithoutValidation(
                "Idempotency-Key",
                key.Length <= MaxIdempotencyKeyLength
                    ? key
                    : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..MaxIdempotencyKeyLength]);
        }

        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        GetHttpClient().SendAsync(request, cancellationToken);

    private async Task<RevolutOrderResponse?> FetchOrderAsync(
        RevolutConfig config,
        string orderId,
        string context,
        CancellationToken cancellationToken)
    {
        try
        {
            using var httpRequest = CreateHttpRequest(config, HttpMethod.Get, $"orders/{Uri.EscapeDataString(orderId)}");
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseError(responseBody, $"Failed to fetch Revolut order with status {(int)response.StatusCode}.");
                logger.LogWarning("Failed to fetch Revolut order {OrderId} during {Context}: {StatusCode} ({ErrorCode}) - {Error}",
                    orderId, context, response.StatusCode, errorCode, errorMessage);
                return null;
            }

            return JsonSerializer.Deserialize<RevolutOrderResponse>(responseBody, RevolutJsonOptions.Default);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error fetching Revolut order {OrderId} during {Context}", orderId, context);
            return null;
        }
    }

    private long ToMinorUnits(decimal amount, string currencyCode)
    {
        var normalized = currencyCode.Trim().ToUpperInvariant();
        if (currencyService is not null)
        {
            return currencyService.ToMinorUnits(amount, normalized);
        }

        var factor = GetFallbackMinorUnitFactor(normalized);
        return (long)Math.Round(amount * factor, 0, MidpointRounding.AwayFromZero);
    }

    private decimal FromMinorUnits(long minorUnits, string currencyCode)
    {
        var normalized = currencyCode.Trim().ToUpperInvariant();
        if (currencyService is not null)
        {
            return currencyService.FromMinorUnits(minorUnits, normalized);
        }

        var factor = GetFallbackMinorUnitFactor(normalized);
        return minorUnits / factor;
    }

    private static decimal GetFallbackMinorUnitFactor(string normalizedCurrency)
    {
        if (ZeroDecimalCurrencies.Contains(normalizedCurrency))
        {
            return 1m;
        }

        if (ThreeDecimalCurrencies.Contains(normalizedCurrency))
        {
            return 1000m;
        }

        return 100m;
    }

    private static string? ResolveMerchantReference(RevolutOrderResponse? order) =>
        !string.IsNullOrWhiteSpace(order?.MerchantOrderData?.Reference)
            ? order.MerchantOrderData.Reference
            : order?.MerchantOrderExtRef;

    private static string? ResolveOrderCurrency(RevolutOrderResponse? order, string? fallbackCurrency)
    {
        var raw = order?.Currency ?? order?.OrderAmount?.Currency ?? fallbackCurrency;
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim().ToUpperInvariant();
    }

    private static long? ResolveCapturedMinorAmount(RevolutOrderResponse? order)
    {
        if (order is null)
        {
            return null;
        }

        if (order.CapturedAmount is > 0)
        {
            return order.CapturedAmount.Value;
        }

        if (order.Payments is { Count: > 0 })
        {
            var summedCaptured = order.Payments
                .Where(p => p.CapturedAmount is > 0)
                .Sum(p => p.CapturedAmount!.Value);
            if (summedCaptured > 0)
            {
                return summedCaptured;
            }
        }

        return null;
    }

    private decimal ResolveOrderAmount(RevolutOrderResponse? order, string? currencyCode, decimal fallbackAmount)
    {
        var minorAmount = order?.Amount ?? order?.OrderAmount?.Value;
        return minorAmount.HasValue && !string.IsNullOrWhiteSpace(currencyCode)
            ? FromMinorUnits(minorAmount.Value, currencyCode)
            : fallbackAmount;
    }

    private static string BuildRedirectUrl(string? returnUrl, Guid invoiceId)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
        {
            return string.Empty;
        }

        var hashIndex = returnUrl.IndexOf('#');
        if (hashIndex >= 0)
        {
            var basePart = returnUrl[..hashIndex];
            var fragment = returnUrl[hashIndex..];
            var baseSeparator = basePart.Contains('?') ? "&" : "?";
            return $"{basePart}{baseSeparator}invoiceId={Uri.EscapeDataString(invoiceId.ToString())}&provider={ProviderAlias}{fragment}";
        }

        var separator = returnUrl.Contains('?') ? "&" : "?";
        return $"{returnUrl}{separator}invoiceId={Uri.EscapeDataString(invoiceId.ToString())}&provider={ProviderAlias}";
    }

    private static string NormalizeCaptureMode(string? captureMode) =>
        string.Equals(captureMode?.Trim(), "manual", StringComparison.OrdinalIgnoreCase)
            ? "manual"
            : DefaultCaptureMode;

    private static (string Message, string? Code) ParseError(string responseBody, string fallbackMessage)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return (fallbackMessage, null);
        }

        try
        {
            var error = JsonSerializer.Deserialize<RevolutErrorResponse>(responseBody, RevolutJsonOptions.Default);
            if (error is null)
            {
                return (fallbackMessage, null);
            }

            string? code = error.Code switch
            {
                { ValueKind: JsonValueKind.String } c => c.GetString(),
                { ValueKind: JsonValueKind.Number } c => c.GetRawText(),
                _ => null
            };

            return (string.IsNullOrWhiteSpace(error.Message) ? fallbackMessage : error.Message, code);
        }
        catch (JsonException)
        {
            return (fallbackMessage, null);
        }
    }

    private static string ComputeSignature(string secret, string timestamp, string payload)
    {
        var signedPayload = $"v1.{timestamp}.{payload}";
        var hash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(signedPayload));
        return $"v1={Convert.ToHexStringLower(hash)}";
    }

    private static bool TryParseTimestampMilliseconds(string value, out long timestampMs)
    {
        timestampMs = 0;
        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
        {
            return false;
        }

        // Support both Unix seconds (10 digits or fewer) and Unix milliseconds (13 digits).
        timestampMs = parsed < 10_000_000_000L ? parsed * 1000L : parsed;
        return true;
    }

    private static bool IsSkipValidation(IDictionary<string, string> headers) =>
        TryGetHeader(headers, "X-Merchello-Skip-Validation", out var skipValue) &&
        string.Equals(skipValue.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetHeader(IDictionary<string, string> headers, string key, out string value)
    {
        foreach (var kvp in headers)
        {
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(kvp.Value))
            {
                value = kvp.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool FixedTimeEqualsUtf8(string a, string b)
    {
        var aBytes = Encoding.UTF8.GetBytes(a);
        var bBytes = Encoding.UTF8.GetBytes(b);
        return aBytes.Length == bBytes.Length && CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }
}
