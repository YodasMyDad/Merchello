using System.Globalization;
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
public class RevolutPaymentProvider(
    ILogger<RevolutPaymentProvider> logger,
    ICurrencyService? currencyService = null,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase
{
    private const string ProviderAlias = "revolut";
    private const string MethodAlias = "revolut";
    private const string ProductionBaseUrl = "https://merchant.revolut.com/api";
    private const string SandboxBaseUrl = "https://sandbox-merchant.revolut.com/api";
    private const string DefaultApiVersion = "2025-12-04";
    private const string DefaultCaptureMode = "automatic";
    private const long WebhookTimestampToleranceMs = 5 * 60 * 1000L;

    private static readonly Lazy<HttpClient> FallbackHttpClient = new(() => new HttpClient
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

            - **Secret API Key**: Your Revolut Merchant Secret API Key (`sk_...`)
            - **Webhook Signing Secret**: Your webhook signing secret (`wsk_...`) for `Revolut-Signature` verification
            - **Capture Mode**: Choose **Automatic** for immediate capture or **Manual** for authorize-then-capture
            - **API Version**: Defaults to `2025-12-04`

            ### 3. Configure Webhooks

            Register a webhook endpoint in the Revolut Merchant portal or via the Merchant Webhooks API:
            ```
            https://your-site.com/umbraco/merchello/webhooks/payments/revolut
            ```
            Subscribe to these events:
            - `ORDER_COMPLETED`
            - `ORDER_AUTHORISED`
            - `ORDER_PAYMENT_DECLINED`
            - `ORDER_PAYMENT_FAILED`
            - `ORDER_CANCELLED`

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
                MerchantOrderExtRef = request.InvoiceId.ToString(),
                Customer = !string.IsNullOrWhiteSpace(request.CustomerEmail)
                    ? new RevolutCustomer { Email = request.CustomerEmail.Trim() }
                    : null,
                RedirectUrl = string.IsNullOrWhiteSpace(redirectUrl) ? null : redirectUrl
            };

            var json = JsonSerializer.Serialize(orderRequest, RevolutJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(config, HttpMethod.Post, "orders", json);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Revolut order creation failed: {StatusCode} - {Response}",
                    response.StatusCode, responseBody);
                var (errorMessage, errorCode) = ParseError(responseBody, $"Revolut order creation failed with status {(int)response.StatusCode}.");
                return PaymentSessionResult.Failed(errorMessage, errorCode);
            }

            var order = JsonSerializer.Deserialize<RevolutOrderResponse>(responseBody, RevolutJsonOptions.Default);
            if (order is null || string.IsNullOrWhiteSpace(order.Id) || string.IsNullOrWhiteSpace(order.CheckoutUrl))
            {
                return PaymentSessionResult.Failed("Revolut did not return a valid checkout URL.");
            }

            return PaymentSessionResult.Redirect(order.CheckoutUrl, order.Id);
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
            return PaymentResult.Failed("Revolut is not configured.");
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
                logger.LogWarning("Revolut order lookup failed for {OrderId}: {StatusCode} - {Response}",
                    orderId, response.StatusCode, responseBody);
                var (errorMessage, errorCode) = ParseError(responseBody, $"Failed to retrieve Revolut order with status {(int)response.StatusCode}.");
                return PaymentResult.Failed(errorMessage, errorCode);
            }

            var order = JsonSerializer.Deserialize<RevolutOrderResponse>(responseBody, RevolutJsonOptions.Default);
            if (order is null)
            {
                return PaymentResult.Failed("Invalid Revolut order response.");
            }

            if (request.InvoiceId != Guid.Empty && !string.IsNullOrWhiteSpace(order.MerchantOrderExtRef))
            {
                if (!Guid.TryParse(order.MerchantOrderExtRef.Trim(), out var orderInvoiceId) ||
                    orderInvoiceId != request.InvoiceId)
                {
                    logger.LogWarning(
                        "Revolut order {OrderId} merchant_order_ext_ref '{MerchantOrderExtRef}' does not match requested invoice {InvoiceId}.",
                        orderId, order.MerchantOrderExtRef, request.InvoiceId);
                    return PaymentResult.Failed("Order does not match the requested invoice.");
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
                return PaymentResult.Failed("Order currency does not match the requested invoice currency.");
            }

            var resolvedAmount = ResolveOrderAmount(order, resolvedCurrency, request.Amount ?? 0m);
            var normalizedState = order.State?.Trim().ToLowerInvariant();

            return normalizedState switch
            {
                "completed" => PaymentResult.Completed(transactionId, resolvedAmount),
                "authorised" or "authorized" => PaymentResult.Authorized(transactionId, resolvedAmount),
                "pending" or "processing" => PaymentResult.Pending(transactionId, resolvedAmount),
                "cancelled" or "canceled" => PaymentResult.Cancelled("Revolut payment was cancelled."),
                "failed" => PaymentResult.Failed("Revolut payment failed.", "payment_failed"),
                _ => PaymentResult.Failed($"Unexpected Revolut order state: {order.State ?? "unknown"}")
            };
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error retrieving Revolut order {OrderId}", orderId);
            return PaymentResult.Failed($"Network error communicating with Revolut: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing Revolut payment for order {OrderId}", orderId);
            return PaymentResult.Failed(ex.Message);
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
    public override async Task<PaymentCaptureResult> CapturePaymentAsync(
        string transactionId,
        decimal? amount,
        string? currencyCode,
        CancellationToken cancellationToken = default)
    {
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
                logger.LogWarning("Revolut capture failed for {TransactionId}: {StatusCode} - {Response}",
                    transactionId, response.StatusCode, responseBody);
                var (errorMessage, errorCode) = ParseError(responseBody, $"Revolut capture failed with status {(int)response.StatusCode}.");
                return PaymentCaptureResult.Failure(errorMessage, errorCode);
            }

            RevolutOrderResponse? order = null;
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                try
                {
                    order = JsonSerializer.Deserialize<RevolutOrderResponse>(responseBody, RevolutJsonOptions.Default);
                }
                catch (JsonException)
                {
                    // Treat empty/non-JSON 2xx response as successful capture
                }
            }

            var capturedId = !string.IsNullOrWhiteSpace(order?.Id) ? order.Id : transactionId;
            var resolvedCurrency = ResolveOrderCurrency(order, normalizedCurrency);
            var capturedAmount = ResolveOrderAmount(order, resolvedCurrency, amount ?? 0m);

            return PaymentCaptureResult.Successful(capturedId, capturedAmount);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error capturing Revolut order {TransactionId}", transactionId);
            return PaymentCaptureResult.Failure($"Network error communicating with Revolut: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing Revolut order {TransactionId}", transactionId);
            return PaymentCaptureResult.Failure(ex.Message);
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
            return RefundResult.Failure("Revolut is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Failure("Transaction ID is required.");
        }

        if (string.IsNullOrWhiteSpace(request.CurrencyCode))
        {
            return RefundResult.Failure("Currency code is required for Revolut refund.");
        }

        var refundAmount = request.Amount ?? request.OriginalAmount;
        if (!refundAmount.HasValue || refundAmount.Value <= 0)
        {
            return RefundResult.Failure("Refund amount must be greater than zero.");
        }

        try
        {
            var currency = request.CurrencyCode.Trim().ToUpperInvariant();
            var refundPayload = new RevolutRefundRequest
            {
                Amount = ToMinorUnits(refundAmount.Value, currency),
                Currency = currency,
                Description = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
                MerchantOrderExtRef = string.IsNullOrWhiteSpace(request.IdempotencyKey)
                    ? null
                    : request.IdempotencyKey.Trim()
            };

            var json = JsonSerializer.Serialize(refundPayload, RevolutJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(
                config,
                HttpMethod.Post,
                $"orders/{Uri.EscapeDataString(request.TransactionId)}/refund",
                json,
                request.IdempotencyKey);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Revolut refund failed for {TransactionId}: {StatusCode} - {Response}",
                    request.TransactionId, response.StatusCode, responseBody);
                var (errorMessage, errorCode) = ParseError(responseBody, $"Revolut refund failed with status {(int)response.StatusCode}.");
                return RefundResult.Failure(errorMessage, errorCode);
            }

            RevolutOrderResponse? refundOrder = null;
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                try
                {
                    refundOrder = JsonSerializer.Deserialize<RevolutOrderResponse>(responseBody, RevolutJsonOptions.Default);
                }
                catch (JsonException)
                {
                    // Fallback to caller-provided refund amount
                }
            }

            var refundTransactionId = !string.IsNullOrWhiteSpace(refundOrder?.Id)
                ? refundOrder.Id
                : $"{request.TransactionId}-refund";
            var refundedAmount = ResolveOrderAmount(refundOrder, currency, refundAmount.Value);

            return RefundResult.Successful(refundTransactionId, refundedAmount);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error refunding Revolut order {TransactionId}", request.TransactionId);
            return RefundResult.Failure($"Network error communicating with Revolut: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Revolut order {TransactionId}", request.TransactionId);
            return RefundResult.Failure(ex.Message);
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
                MerchantOrderExtRef = request.InvoiceId.ToString(),
                Customer = !string.IsNullOrWhiteSpace(request.CustomerEmail)
                    ? new RevolutCustomer { Email = request.CustomerEmail.Trim() }
                    : null
            };

            var json = JsonSerializer.Serialize(orderRequest, RevolutJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(config, HttpMethod.Post, "orders", json);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Revolut payment link creation failed: {StatusCode} - {Response}",
                    response.StatusCode, responseBody);
                var (errorMessage, errorCode) = ParseError(responseBody, $"Revolut payment link creation failed with status {(int)response.StatusCode}.");
                return PaymentLinkResult.Failed(errorMessage, errorCode);
            }

            var order = JsonSerializer.Deserialize<RevolutOrderResponse>(responseBody, RevolutJsonOptions.Default);
            if (order is null || string.IsNullOrWhiteSpace(order.Id) || string.IsNullOrWhiteSpace(order.CheckoutUrl))
            {
                return PaymentLinkResult.Failed("Revolut did not return a valid payment link URL.");
            }

            return PaymentLinkResult.Created(order.CheckoutUrl, order.Id);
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
                logger.LogWarning("Failed to cancel Revolut payment link {OrderId}: {StatusCode}",
                    providerLinkId, response.StatusCode);
                return false;
            }

            return true;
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

        if (webhookEvent is null || string.IsNullOrWhiteSpace(webhookEvent.Event) || string.IsNullOrWhiteSpace(webhookEvent.OrderId))
        {
            return WebhookProcessingResult.Failure("Revolut webhook payload is missing required event or order_id fields.");
        }

        var eventName = webhookEvent.Event.Trim();
        var orderId = webhookEvent.OrderId.Trim();
        var eventId = $"{orderId}:{eventName}";

        Guid? invoiceId = Guid.TryParse(webhookEvent.MerchantOrderExtRef, out var parsedInvoiceId)
            ? parsedInvoiceId
            : null;

        var eventType = eventName.ToUpperInvariant() switch
        {
            "ORDER_COMPLETED" => WebhookEventType.PaymentCompleted,
            "ORDER_AUTHORISED" => WebhookEventType.PaymentCompleted,
            "ORDER_PAYMENT_DECLINED" => WebhookEventType.PaymentFailed,
            "ORDER_PAYMENT_FAILED" => WebhookEventType.PaymentFailed,
            "ORDER_CANCELLED" => WebhookEventType.PaymentCancelled,
            _ => WebhookEventType.Unknown
        };

        decimal? amount = null;
        string? currency = null;

        if (eventType != WebhookEventType.Unknown)
        {
            var isTestSimulation = IsSkipValidation(headers) && config?.IsTestMode == true;

            if (isTestSimulation)
            {
                currency = !string.IsNullOrWhiteSpace(webhookEvent.Currency)
                    ? webhookEvent.Currency.Trim().ToUpperInvariant()
                    : null;

                if (webhookEvent.Amount.HasValue)
                {
                    amount = FromMinorUnits(webhookEvent.Amount.Value, currency);
                }
            }
            else if (config is { IsConfigured: true })
            {
                var orderDetails = await FetchOrderAsync(config, orderId, "webhook processing", cancellationToken);
                if (orderDetails is not null)
                {
                    currency = ResolveOrderCurrency(orderDetails, null);
                    var rawMinorAmount = orderDetails.Amount ?? orderDetails.OrderAmount?.Value;
                    if (rawMinorAmount.HasValue)
                    {
                        amount = FromMinorUnits(rawMinorAmount.Value, currency);
                    }

                    if (!invoiceId.HasValue && Guid.TryParse(orderDetails.MerchantOrderExtRef, out var fetchedInvoiceId))
                    {
                        invoiceId = fetchedInvoiceId;
                    }
                }
                else if (eventType == WebhookEventType.PaymentCompleted)
                {
                    return WebhookProcessingResult.Failure(
                        $"Failed to retrieve authoritative Revolut order details for order '{orderId}'.");
                }
            }
        }

        return WebhookProcessingResult.Successful(
            eventType: eventType,
            transactionId: orderId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: eventId,
            currencyCode: currency,
            isAuthorizedOnly: string.Equals(eventName, "ORDER_AUTHORISED", StringComparison.OrdinalIgnoreCase));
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

            var testEvent = new RevolutWebhookEvent
            {
                Event = parameters.EventType,
                OrderId = orderId,
                MerchantOrderExtRef = invoiceId,
                Timestamp = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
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
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey.Trim());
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
                logger.LogWarning("Failed to fetch Revolut order {OrderId} during {Context}: {StatusCode} - {Response}",
                    orderId, context, response.StatusCode, responseBody);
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

    private long ToMinorUnits(decimal amount, string? currencyCode)
    {
        if (currencyService is not null && !string.IsNullOrWhiteSpace(currencyCode))
        {
            return currencyService.ToMinorUnits(amount, currencyCode);
        }

        return (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);
    }

    private decimal FromMinorUnits(long minorUnits, string? currencyCode)
    {
        if (currencyService is not null && !string.IsNullOrWhiteSpace(currencyCode))
        {
            return currencyService.FromMinorUnits(minorUnits, currencyCode);
        }

        return minorUnits / 100m;
    }

    private static string? ResolveOrderCurrency(RevolutOrderResponse? order, string? fallbackCurrency)
    {
        var raw = order?.Currency ?? order?.OrderAmount?.Currency ?? fallbackCurrency;
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim().ToUpperInvariant();
    }

    private decimal ResolveOrderAmount(RevolutOrderResponse? order, string? currencyCode, decimal fallbackAmount)
    {
        var minorAmount = order?.Amount ?? order?.OrderAmount?.Value;
        return minorAmount.HasValue
            ? FromMinorUnits(minorAmount.Value, currencyCode)
            : fallbackAmount;
    }

    private static string BuildRedirectUrl(string? returnUrl, Guid invoiceId)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
        {
            return string.Empty;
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
