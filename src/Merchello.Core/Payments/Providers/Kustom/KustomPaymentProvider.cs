using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Providers.Kustom;

/// <summary>
/// Kustom (formerly Klarna Checkout) payment provider using the Kustom Checkout API v3,
/// Hosted Payment Page (HPP) API v1, Order Management API v1, and Standard Webhooks verification.
/// </summary>
public partial class KustomPaymentProvider(
    ILogger<KustomPaymentProvider> logger,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, IDisposable
{
    private const string ProviderAlias = Constants.PaymentProviders.Aliases.Kustom;
    private const string HttpClientName = "Kustom";
    private const string LiveBaseUrl = "https://api.kustom.co/";
    private const string PlaygroundBaseUrl = "https://api.playground.kustom.co/";
    private const string SkipValidationHeader = "X-Merchello-Skip-Validation";
    private const string IdempotencyKeyHeader = "Kustom-Idempotency-Key"; // https://docs.kustom.co/order-management/idempotency-and-retries/
    private const string RequestUriHeader = "X-Merchello-Internal-Request-Uri";
    private const string OrderStatusCallback = "ORDER_STATUS_CALLBACK";

    // Kustom sends a webhook again for up to 3 days, and does not say that it signs it again. An old one can do no harm,
    // because the order at Kustom decides: https://docs.kustom.co/contents/api/api-basics/webhooks
    private const int MaxWebhookAgeSeconds = 4 * 24 * 60 * 60;

    private static readonly Lazy<HttpClient> FallbackHttpClient = new(() => new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        UseProxy = false,
        Proxy = null,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    });

    private static readonly HashSet<string> EurozoneCountries = new(StringComparer.OrdinalIgnoreCase)
    {
        "AT", "BE", "CY", "DE", "EE", "ES", "FI", "FR", "GR", "HR",
        "IE", "IT", "LT", "LU", "LV", "MT", "NL", "PT", "SI", "SK"
    };

    private volatile KustomConfig? _config;

    public bool IsTestMode => Configuration?.IsTestMode ?? true;

    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Kustom (Klarna Checkout)",
        Icon = "icon-wallet",
        IconHtml = ProviderBrandLogoCatalog.Kustom,
        Description = "Accept Nordic and European payments via Kustom Checkout (formerly Klarna Checkout). Shoppers choose card, bank, pay later or financing on the Kustom page.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsRefundIdempotency = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## Kustom (formerly Klarna Checkout) Setup Instructions

            1. Sign in to the **Kustom Merchant Portal** and generate API credentials (**API Username** & **API Password**).
            2. Enter your store **Terms URL** and **Webhook Signing Secret** (`whsec_...` for Standard Webhooks `webhook-id`, `webhook-timestamp`, and `webhook-signature` headers).
            3. Configure webhook notifications to `https://your-site.com/umbraco/merchello/webhooks/payments/kustom`.
            4. Uncheck **Test Mode** to switch from `api.playground.kustom.co` to `api.kustom.co`.
            """
    };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "kustom-checkout",
            DisplayName = "Kustom Checkout",
            Icon = "icon-wallet",
            IconHtml = ProviderBrandLogoCatalog.Kustom,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Kustom,
            Description = "Pay smoothly with Kustom Checkout (Cards, Bank, Pay Later, Financing).",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = true,
            DefaultSortOrder = 10,
            ReplacesAliases = ["pay-now", "pay-later", "slice-it"]
        }
    ];

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new()
            {
                Key = "username",
                Label = "API Username",
                Description = "Your Kustom Merchant Portal API username (UID)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "PK12345_..."
            },
            new()
            {
                Key = "password",
                Label = "API Password",
                Description = "Your Kustom Merchant Portal API password",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Your Kustom API password"
            },
            new()
            {
                Key = "webhookSecret",
                Label = "Webhook Signing Secret",
                Description = "Standard Webhooks HMAC-SHA256 signing secret (supports whsec_ base64 prefix; required in Live mode, falls back to API password in Test mode only)",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = false,
                Placeholder = "whsec_..."
            },
            new()
            {
                Key = "termsUrl",
                Label = "Terms URL",
                Description = "Public HTTPS URL of your Terms & Conditions page",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "https://your-site.com/terms"
            }
        ]);
    }

    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        var username = configuration?.GetValue("username")?.Trim();
        var password = configuration?.GetValue("password")?.Trim();
        var webhookSecret = configuration?.GetValue("webhookSecret")?.Trim();
        var termsUrl = configuration?.GetValue("termsUrl")?.Trim();

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            _config = null;
            return;
        }

        var basicAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));

        _config = new KustomConfig(
            BasicAuth: basicAuth,
            WebhookSecret: !string.IsNullOrWhiteSpace(webhookSecret)
                ? webhookSecret
                : (IsTestMode ? password : string.Empty),
            TermsUrl: termsUrl,
            BaseUrl: IsTestMode ? PlaygroundBaseUrl : LiveBaseUrl);
    }

    public override async Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentSessionResult.Failed("Kustom is not configured. Please enter your API Username and API Password.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            return PaymentSessionResult.Failed("Return URL is required for Kustom payments.");
        }

        try
        {
            var currency = request.Currency.Trim().ToUpperInvariant();
            var minorAmount = currencyService.ToMinorUnits(request.Amount, currency);
            var (country, locale) = ResolvePurchaseCountryAndLocale(currency, request.BillingCountryCode, request.Locale);
            var invoiceRef = request.InvoiceId.ToString("N");
            var (orderLines, orderTaxMinor) = BuildOrderLinesAndTax(request, invoiceRef, currency, minorAmount);
            var baseReturnUrl = BuildReturnUrl(request.ReturnUrl, request.InvoiceId);
            var rawCancelUrl = string.IsNullOrWhiteSpace(request.CancelUrl) ? request.ReturnUrl : request.CancelUrl;
            var cancelUrl = BuildReturnUrl(rawCancelUrl, request.InvoiceId);

            var confirmationUrl = AppendQueryParam(baseReturnUrl, "kustom_order_id", "{checkout.order.id}", encodeValue: false);
            var callbackUrl = string.IsNullOrWhiteSpace(request.WebhookUrl)
                ? null
                : BuildCallbackUrl(request.WebhookUrl, invoiceRef, config);

            // Kustom's push and notification callbacks identify the order only through this placeholder
            var orderCallbackUrl = callbackUrl != null
                ? AppendQueryParam(callbackUrl, "kustom_order_id", "{checkout.order.id}", encodeValue: false)
                : null;

            var orderMerchantUrls = new Dictionary<string, object?>
            {
                ["terms"] = string.IsNullOrWhiteSpace(config.TermsUrl) ? request.ReturnUrl : config.TermsUrl,
                ["checkout"] = baseReturnUrl,
                ["confirmation"] = confirmationUrl,
                ["push"] = orderCallbackUrl ?? baseReturnUrl
            };

            if (orderCallbackUrl != null)
            {
                orderMerchantUrls["notification"] = orderCallbackUrl;
            }

            // Step 1: Create Kustom Checkout v3 order
            var orderPayload = new
            {
                purchase_country = country,
                purchase_currency = currency,
                locale,
                order_amount = minorAmount,
                order_tax_amount = orderTaxMinor,
                merchant_reference1 = invoiceRef,
                order_lines = orderLines,
                merchant_urls = orderMerchantUrls
            };

            using var orderResponse = await SendAsync(
                config,
                HttpMethod.Post,
                "checkout/v3/orders",
                orderPayload,
                idempotencyKey: null,
                cancellationToken);
            var orderText = await orderResponse.Content.ReadAsStringAsync(cancellationToken);
            if (!orderResponse.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Kustom Checkout v3 order creation failed ({StatusCode}) for invoice {InvoiceId}: {ResponseBody}",
                    (int)orderResponse.StatusCode,
                    request.InvoiceId,
                    TruncateForLog(orderText));
                return PaymentSessionResult.Failed(
                    $"Kustom Checkout API error ({(int)orderResponse.StatusCode}).",
                    ((int)orderResponse.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            using var orderDoc = JsonDocument.Parse(orderText);
            var orderId = orderDoc.RootElement.TryGetProperty("order_id", out var oid) ? oid.GetString() : null;
            if (string.IsNullOrWhiteSpace(orderId))
            {
                return PaymentSessionResult.Failed("Kustom did not return an order_id.");
            }

            // Step 2: Chain Kustom HPP session to obtain a genuine hosted redirect_url
            var hppMerchantUrls = new Dictionary<string, object?>
            {
                ["success"] = AppendQueryParam(baseReturnUrl, "kustomOrderId", orderId, encodeValue: true),
                ["cancel"] = cancelUrl,
                ["back"] = cancelUrl,
                ["failure"] = cancelUrl,
                ["error"] = cancelUrl
            };

            if (callbackUrl != null)
            {
                hppMerchantUrls["status_update"] = callbackUrl;
            }

            var hppPayload = new
            {
                payment_session_url = $"{config.BaseUrl}checkout/v3/orders/{Uri.EscapeDataString(orderId)}",
                merchant_urls = hppMerchantUrls
            };

            using var hppResponse = await SendAsync(
                config,
                HttpMethod.Post,
                "hpp/v1/sessions",
                hppPayload,
                idempotencyKey: null,
                cancellationToken);
            var hppText = await hppResponse.Content.ReadAsStringAsync(cancellationToken);
            if (!hppResponse.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Kustom HPP session creation failed ({StatusCode}) for invoice {InvoiceId}, order {OrderId}: {ResponseBody}",
                    (int)hppResponse.StatusCode,
                    request.InvoiceId,
                    orderId,
                    TruncateForLog(hppText));
                return PaymentSessionResult.Failed(
                    $"Kustom Hosted Payment Page API error ({(int)hppResponse.StatusCode}).",
                    ((int)hppResponse.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            using var hppDoc = JsonDocument.Parse(hppText);
            var redirectUrl = hppDoc.RootElement.TryGetProperty("redirect_url", out var rUrl) ? rUrl.GetString() : null;
            if (string.IsNullOrWhiteSpace(redirectUrl))
            {
                return PaymentSessionResult.Failed("Kustom Hosted Payment Page did not return a redirect_url.");
            }

            return PaymentSessionResult.Redirect(redirectUrl, orderId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Kustom Checkout session for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed("An unexpected error occurred while creating the Kustom payment session.");
        }
    }

    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentResult.TransientFailure("Kustom is not configured.");
        }

        var orderId = request.SessionId;
        if (string.IsNullOrWhiteSpace(orderId) && request.RedirectParams != null)
        {
            request.RedirectParams.TryGetValue("kustomOrderId", out orderId);
            orderId ??= request.RedirectParams.GetValueOrDefault("kustom_order_id");
            orderId ??= request.RedirectParams.GetValueOrDefault("order_id");
        }

        if (string.IsNullOrWhiteSpace(orderId))
        {
            return PaymentResult.Failed("Kustom order_id is required.");
        }

        try
        {
            var order = await FetchPlacedOrderAsync(config, orderId, cancellationToken);
            if (!order.Success)
            {
                var lookupError = order.ErrorMessage ?? "Kustom order lookup failed.";
                return order.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound
                    ? PaymentResult.Failed(lookupError, "payment_not_found")
                    : PaymentResult.TransientFailure(lookupError);
            }

            if (request.InvoiceId != Guid.Empty)
            {
                var returnedRef = order.MerchantReference1;
                if (string.IsNullOrWhiteSpace(returnedRef))
                {
                    return PaymentMismatch.CreateWithoutReference(order.Status?.Trim().ToUpperInvariant() is "CANCELLED" or "EXPIRED" or "CHECKOUT_INCOMPLETE", orderId);
                }

                if (!string.Equals(returnedRef, request.InvoiceId.ToString("N"), StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(returnedRef, request.InvoiceId.ToString("D"), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Failed("Kustom order merchant_reference1 does not match the requested invoice.", "invoice_mismatch");
                }
            }

            var currency = order.Currency;
            if (!string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                if (string.IsNullOrWhiteSpace(currency) ||
                    !string.Equals(currency, request.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentMismatch.Create(
                        order.Status?.Trim().ToUpperInvariant() is "AUTHORIZED" or "CHECKOUT_COMPLETE" or "PART_CAPTURED" or "CAPTURED",
                        $"Kustom order currency ({currency ?? "missing"}) does not match expected currency ({request.CurrencyCode}).",
                        "currency_mismatch",
                        orderId);
                }
            }

            currency ??= "SEK";

            var normalizedStatus = (order.Status ?? string.Empty).Trim().ToUpperInvariant();
            if (normalizedStatus == "CLOSED")
            {
                normalizedStatus = order.CapturedAmount > 0 ? "CAPTURED" : "CANCELLED";
            }

            var effectiveMinor = normalizedStatus == "PART_CAPTURED"
                ? (order.CapturedAmount ?? 0L)
                : (normalizedStatus == "CAPTURED" && order.CapturedAmount.HasValue
                    ? order.CapturedAmount.Value
                    : (order.OrderAmount ?? 0L));
            var hasEffectiveAmount = normalizedStatus == "PART_CAPTURED"
                ? order.CapturedAmount.HasValue
                : (order.CapturedAmount.HasValue || order.OrderAmount.HasValue);
            var amount = hasEffectiveAmount ? currencyService.FromMinorUnits(effectiveMinor, currency) : 0m;

            if (normalizedStatus == "AUTHORIZED" && order.OrderAmount is > 0L)
            {
                if (string.Equals(order.FraudStatus, "REJECTED", StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Declined("Kustom rejected the order.", "fraud_rejected");
                }

                if (string.Equals(order.FraudStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Pending(orderId, currencyService.FromMinorUnits(order.OrderAmount.Value, currency));
                }
            }

            return normalizedStatus switch
            {
                "CAPTURED" or "PART_CAPTURED" when !hasEffectiveAmount || amount <= 0m => PaymentResult.TransientFailure("Kustom captured order did not report a valid captured amount."),
                "CAPTURED" or "PART_CAPTURED" => PaymentResult.Completed(orderId, amount),
                "AUTHORIZED" or "CHECKOUT_COMPLETE" when !order.OrderAmount.HasValue || order.OrderAmount.Value <= 0L => PaymentResult.TransientFailure("Kustom authorized order did not report a valid amount."),
                "AUTHORIZED" or "CHECKOUT_COMPLETE" => PaymentResult.Authorized(orderId, currencyService.FromMinorUnits(order.OrderAmount!.Value, currency)),
                "CANCELLED" or "EXPIRED" => PaymentResult.Cancelled($"Kustom order status: {order.Status}"),
                "CHECKOUT_INCOMPLETE" => PaymentResult.Failed("The Kustom checkout was not completed.", order.Status),
                _ => PaymentResult.TransientFailure($"Kustom order status: {order.Status}", order.Status)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error checking Kustom order {OrderId}", orderId);
            return PaymentResult.TransientFailure("The Kustom payment status could not be confirmed.");
        }
    }

    public override Task<PaymentCaptureResult> CapturePaymentAsync(
        string transactionId,
        decimal? amount = null,
        CancellationToken cancellationToken = default) =>
        CapturePaymentAsync(transactionId, amount, currencyCode: null, cancellationToken);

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
        if (_config is not { } config)
        {
            return PaymentCaptureResult.Failure("Kustom is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentCaptureResult.Failure("Transaction ID is required.");
        }

        if (amount.HasValue && amount.Value <= 0m)
        {
            return PaymentCaptureResult.Failure("Capture amount must be greater than zero.");
        }

        try
        {
            var resolvedCurrency = string.IsNullOrWhiteSpace(currencyCode)
                ? null
                : currencyCode.Trim().ToUpperInvariant();
            long minor;

            if (!amount.HasValue || string.IsNullOrWhiteSpace(resolvedCurrency))
            {
                var order = await FetchOrderManagementDetailsAsync(config, transactionId, cancellationToken);
                if (!order.Success)
                {
                    return PaymentCaptureResult.Failure(order.ErrorMessage ?? "Unable to retrieve Kustom order details for capture.");
                }

                resolvedCurrency ??= !string.IsNullOrWhiteSpace(order.Currency)
                    ? order.Currency.Trim().ToUpperInvariant()
                    : "SEK";

                if (!amount.HasValue)
                {
                    var remaining = order.RemainingAuthorizedAmount
                        ?? ((order.OrderAmount ?? 0L) - (order.CapturedAmount ?? 0L));
                    if (remaining <= 0)
                    {
                        return PaymentCaptureResult.Failure("No remaining authorized amount available to capture on Kustom order.");
                    }

                    minor = remaining;
                }
                else
                {
                    minor = currencyService.ToMinorUnits(amount.Value, resolvedCurrency);
                }
            }
            else
            {
                minor = currencyService.ToMinorUnits(amount.Value, resolvedCurrency);
            }

            if (minor <= 0)
            {
                return PaymentCaptureResult.Failure("Capture amount must be greater than zero.");
            }

            var quantizedAmount = currencyService.FromMinorUnits(minor, resolvedCurrency!);
            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                $"ordermanagement/v1/orders/{Uri.EscapeDataString(transactionId)}/captures",
                new { captured_amount = minor },
                idempotencyKey: request.IdempotencyKey ?? Guid.NewGuid().ToString("N"),
                cancellationToken);

            var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Kustom capture failed ({StatusCode}) for order {OrderId}: {ResponseBody}",
                    (int)response.StatusCode,
                    transactionId,
                    TruncateForLog(responseText));
                return CaptureFailure.FromStatus((int)response.StatusCode, $"Kustom capture failed ({(int)response.StatusCode}).");
            }

            var captureId = response.Headers.TryGetValues("Capture-Id", out var ids)
                ? ids.FirstOrDefault() ?? transactionId
                : transactionId;
            // Kustom refunds always target order_id, so keep original order_id on Payment.TransactionId.
            return PaymentCaptureResult.Successful(captureId, quantizedAmount, replacePaymentTransactionId: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing Kustom order {OrderId}", transactionId);
            return CaptureFailure.FromException(ex, "An unexpected error occurred while capturing the Kustom payment.");
        }
    }

    public override async Task<PaymentVoidResult> VoidPaymentAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentVoidResult.Failure("Kustom is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentVoidResult.Failure("Transaction ID is required.");
        }

        try
        {
            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                $"ordermanagement/v1/orders/{Uri.EscapeDataString(transactionId)}/cancel",
                payload: null,
                idempotencyKey: Guid.NewGuid().ToString("N"),
                cancellationToken);

            var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Kustom cancel failed ({StatusCode}) for order {OrderId}: {ResponseBody}",
                    (int)response.StatusCode,
                    transactionId,
                    TruncateForLog(responseText));
                return PaymentVoidResult.Failure($"Kustom cancel failed ({(int)response.StatusCode}).");
            }

            return PaymentVoidResult.Successful(transactionId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error cancelling Kustom order {OrderId}", transactionId);
            return PaymentVoidResult.Failure("An unexpected error occurred while cancelling the Kustom authorization.");
        }
    }

    public override async Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return RefundResult.Refused("Kustom is not configured.");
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
            var resolvedCurrency = string.IsNullOrWhiteSpace(request.CurrencyCode)
                ? null
                : request.CurrencyCode.Trim().ToUpperInvariant();
            decimal? rawRefundAmount = request.Amount ?? request.OriginalAmount;
            long? resolvedMinor = null;

            if (string.IsNullOrWhiteSpace(resolvedCurrency) || !rawRefundAmount.HasValue || rawRefundAmount.Value <= 0m)
            {
                var order = await FetchOrderManagementDetailsAsync(config, request.TransactionId, cancellationToken);
                if (!order.Success)
                {
                    return RefundResult.Refused(order.ErrorMessage ?? "Unable to retrieve Kustom order details for refund.");
                }

                resolvedCurrency ??= !string.IsNullOrWhiteSpace(order.Currency)
                    ? order.Currency.Trim().ToUpperInvariant()
                    : "SEK";

                if (!rawRefundAmount.HasValue || rawRefundAmount.Value <= 0m)
                {
                    resolvedMinor = (order.CapturedAmount ?? order.OrderAmount ?? 0L) - (order.RefundedAmount ?? 0L);
                }
            }

            var currency = resolvedCurrency ?? "SEK";
            var minor = resolvedMinor ?? currencyService.ToMinorUnits(rawRefundAmount ?? 0m, currency);
            if (minor <= 0)
            {
                return RefundResult.Refused("Refund amount must be greater than zero.");
            }

            var quantizedAmount = currencyService.FromMinorUnits(minor, currency);
            var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
                ? request.IdempotencyKey.Trim()
                : Guid.NewGuid().ToString("N");

            isSent = true;
            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                $"ordermanagement/v1/orders/{Uri.EscapeDataString(request.TransactionId)}/refunds",
                new { refunded_amount = minor, description = Truncate(request.Reason ?? "Merchello refund", 255) },
                idempotencyKey,
                cancellationToken);

            var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Kustom refund failed ({StatusCode}) for order {OrderId}: {ResponseBody}",
                    (int)response.StatusCode,
                    request.TransactionId,
                    TruncateForLog(responseText));
                return RefundFailure.FromStatus((int)response.StatusCode, $"Kustom refund failed ({(int)response.StatusCode}).");
            }

            var refundId = response.Headers.TryGetValues("Refund-Id", out var ids)
                ? ids.FirstOrDefault() ?? $"kustom_ref_{Guid.NewGuid():N}"
                : $"kustom_ref_{Guid.NewGuid():N}";
            return RefundResult.Successful(refundId, quantizedAmount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Kustom order {OrderId}", request.TransactionId);
            return RefundFailure.FromException(ex, "An unexpected error occurred while refunding the Kustom payment.", isSent);
        }
    }

    public override async Task<bool> ValidateWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        if (IsTestMode &&
            TryGetHeader(headers, SkipValidationHeader, out var skip) &&
            string.Equals(skip, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if ((await FindTrustedInvoiceIdAsync(headers, cancellationToken)).HasValue)
        {
            return true;
        }

        if (_config is not { } config || string.IsNullOrWhiteSpace(config.WebhookSecret) || string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        // Enforce Standard Webhooks signature verification:
        // headers: webhook-id, webhook-timestamp, webhook-signature ("v1,<base64> ...")
        if (!TryGetHeader(headers, "webhook-id", out var webhookId) ||
            !TryGetHeader(headers, "webhook-timestamp", out var webhookTimestamp) ||
            !TryGetHeader(headers, "webhook-signature", out var signatureHeader))
        {
            return false;
        }

        if (!long.TryParse(webhookTimestamp.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds) ||
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unixSeconds is < -300 or > MaxWebhookAgeSeconds)
        {
            return false;
        }

        if (!TryComputeStandardWebhookSignature(webhookId.Trim(), webhookTimestamp.Trim(), payload, config.WebhookSecret, out var expectedBase64))
        {
            return false;
        }

        var entries = signatureHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in entries)
        {
            var commaIndex = entry.IndexOf(',');
            if (commaIndex <= 0 || commaIndex == entry.Length - 1)
            {
                continue;
            }

            var version = entry[..commaIndex];
            var providedBase64 = entry[(commaIndex + 1)..];
            if (string.Equals(version, "v1", StringComparison.Ordinal) &&
                FixedTimeEqualsExact(expectedBase64, providedBase64))
            {
                return true;
            }
        }

        return false;
    }

    public override async Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var trustedInvoiceId = await FindTrustedInvoiceIdAsync(headers, cancellationToken);
            using var doc = ParseCallbackBody(payload, trustedInvoiceId.HasValue);
            var root = doc.RootElement;

            // Hosted Payment Page callbacks nest their fields under "session", portal webhooks under "data"
            var isHostedPageCallback = root.TryGetProperty("session", out var sessionEl) && sessionEl.ValueKind == JsonValueKind.Object;
            var details = isHostedPageCallback
                ? sessionEl
                : root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object ? dataEl : root;
            var orderId = details.TryGetProperty("order_id", out var oid) ? oid.GetString() ?? string.Empty : string.Empty;
            if (trustedInvoiceId.HasValue && string.IsNullOrWhiteSpace(orderId))
            {
                orderId = GetCallbackQueryValue(headers, "kustom_order_id") ?? string.Empty;
            }

            var eventName = root.TryGetProperty("event_type", out var ev) || root.TryGetProperty("type", out ev)
                ? ev.GetString() ?? string.Empty
                : string.Empty;
            var hppStatus = details.TryGetProperty("status", out var st) ? st.GetString() ?? string.Empty : string.Empty;
            var currency = root.TryGetProperty("purchase_currency", out var cur) ? cur.GetString()?.Trim().ToUpperInvariant() : null;
            long? payloadMinor = root.TryGetProperty("order_amount", out var amt) && amt.TryGetInt64(out var parsedMinor)
                ? parsedMinor
                : null;
            Guid? invoiceId = trustedInvoiceId ??
                (root.TryGetProperty("merchant_reference1", out var invRef) && Guid.TryParse(invRef.GetString(), out var inv)
                    ? inv
                    : null);

            var effectiveEvent = !string.IsNullOrWhiteSpace(eventName) ? eventName.Trim().ToUpperInvariant() : hppStatus.Trim().ToUpperInvariant();
            if (trustedInvoiceId.HasValue && !isHostedPageCallback)
            {
                // These callbacks only say that the order changed, so its current status decides the outcome below
                effectiveEvent = OrderStatusCallback;
            }

            var eventType = effectiveEvent switch
            {
                "ORDER_CAPTURED" or "CHECKOUT_COMPLETE" or "ORDER_AUTHORIZED" or "COMPLETED" or
                    "ORDER.CREATED" or "CAPTURE.CREATED" or OrderStatusCallback => WebhookEventType.PaymentCompleted,
                "ORDER_REFUNDED" or "REFUND.CREATED" => WebhookEventType.RefundCompleted,
                "ORDER_CANCELLED" or "CANCELLED" or "EXPIRED" => WebhookEventType.PaymentCancelled,
                "FRAUD_RISK_REJECTED" or "FRAUD_RISK_STOPPED" or "FAILED" => WebhookEventType.PaymentFailed,
                _ => WebhookEventType.Unknown
            };

            // The shopper can still retry or pick another method after any other hosted page status
            if (isHostedPageCallback && effectiveEvent != "COMPLETED")
            {
                eventType = WebhookEventType.Unknown;
            }

            string? authoritativeOrderStatus = null;
            string? fraudStatus = null;
            long? authoritativeOrderMinor = null;
            long? authoritativeCapturedMinor = null;

            var isSimulatedTestWebhook = IsTestMode &&
                headers.TryGetValue("X-Merchello-Skip-Validation", out var skipVal) &&
                string.Equals(skipVal, "true", StringComparison.OrdinalIgnoreCase);

            if (eventType == WebhookEventType.PaymentCompleted &&
                _config != null &&
                !isSimulatedTestWebhook &&
                string.IsNullOrWhiteSpace(orderId))
            {
                logger.LogWarning("Failing closed on Kustom {Event} webhook: missing order_id for authoritative verification.", effectiveEvent);
                return WebhookProcessingResult.Failure("Kustom webhook missing order_id for authoritative payment verification.");
            }

            var endsPayment = !isSimulatedTestWebhook && eventType is WebhookEventType.PaymentFailed or WebhookEventType.PaymentCancelled;
            var fetchedOrder = false;
            if (_config is { } config && !string.IsNullOrWhiteSpace(orderId))
            {
                fetchedOrder = true;
                var order = await FetchPlacedOrderAsync(config, orderId, cancellationToken);
                if (order.Success)
                {
                    authoritativeOrderStatus = order.Status;
                    authoritativeOrderMinor = order.OrderAmount;
                    authoritativeCapturedMinor = order.CapturedAmount;
                    fraudStatus = order.FraudStatus;

                    if (trustedInvoiceId.HasValue &&
                        (!Guid.TryParse(order.MerchantReference1, out var orderInvoiceId) || orderInvoiceId != trustedInvoiceId))
                    {
                        logger.LogWarning("Rejecting Kustom {Event} callback: order {OrderId} belongs to another invoice.", effectiveEvent, orderId);
                        return WebhookProcessingResult.Failure("Kustom order does not match the invoice the callback was issued for.");
                    }

                    if (!string.IsNullOrWhiteSpace(order.Currency))
                    {
                        currency = order.Currency.Trim().ToUpperInvariant();
                    }

                    if (!invoiceId.HasValue &&
                        !string.IsNullOrWhiteSpace(order.MerchantReference1) &&
                        Guid.TryParse(order.MerchantReference1, out var fetchedInv))
                    {
                        invoiceId = fetchedInv;
                    }
                }
                // Without the invoice, a refund that comes before its payment is on record would be lost
                else if (eventType == WebhookEventType.PaymentCompleted ||
                         endsPayment ||
                         (eventType == WebhookEventType.RefundCompleted && !invoiceId.HasValue && !isSimulatedTestWebhook))
                {
                    logger.LogWarning(
                        "Failing closed on Kustom {Event} webhook for order {OrderId}: authoritative order lookup failed ({Error}).",
                        effectiveEvent,
                        orderId,
                        order.ErrorMessage);
                    return WebhookProcessingResult.Failure(
                        $"Failed to verify authoritative Kustom order state: {order.ErrorMessage ?? "API lookup failed."}");
                }
            }

            var resolvedCurrency = currency ?? "SEK";
            var upperOrderStatus = (authoritativeOrderStatus ?? string.Empty).Trim().ToUpperInvariant();

            // "Nothing is left to capture or refund": https://docs.kustom.co/basics/order-lifecycle.md
            if (upperOrderStatus == "CLOSED")
            {
                upperOrderStatus = authoritativeCapturedMinor > 0 ? "CAPTURED" : "CANCELLED";
            }

            // Webhooks can be late, so the order says whether the payment has really ended
            if (endsPayment && upperOrderStatus.Length > 0)
            {
                eventType = upperOrderStatus switch
                {
                    "CAPTURED" or "PART_CAPTURED" => WebhookEventType.PaymentCompleted,
                    "CANCELLED" or "EXPIRED" => WebhookEventType.PaymentCancelled,
                    _ => effectiveEvent.StartsWith("FRAUD_RISK_", StringComparison.Ordinal) ? WebhookEventType.PaymentFailed : eventType
                };
            }

            // Fail closed when authoritative order status is blank or contradicts a PaymentCompleted event
            if (eventType == WebhookEventType.PaymentCompleted &&
                (fetchedOrder || !string.IsNullOrEmpty(upperOrderStatus)))
            {
                if (string.IsNullOrEmpty(upperOrderStatus))
                {
                    logger.LogWarning(
                        "Failing closed on Kustom {Event} webhook for order {OrderId}: authoritative order status was empty.",
                        effectiveEvent,
                        orderId);
                    return WebhookProcessingResult.Failure("Kustom authoritative order response did not include a payment status.");
                }
                if (upperOrderStatus is "CANCELLED" or "EXPIRED")
                {
                    logger.LogWarning(
                        "Remapping Kustom {Event} webhook for order {OrderId} to PaymentCancelled because authoritative status is {Status}.",
                        effectiveEvent,
                        orderId,
                        upperOrderStatus);
                    eventType = WebhookEventType.PaymentCancelled;
                }
                else if (upperOrderStatus is "REJECTED" or "FAILED" or "STOPPED")
                {
                    logger.LogWarning(
                        "Remapping Kustom {Event} webhook for order {OrderId} to PaymentFailed because authoritative status is {Status}.",
                        effectiveEvent,
                        orderId,
                        upperOrderStatus);
                    eventType = WebhookEventType.PaymentFailed;
                }
                else if (upperOrderStatus is not ("AUTHORIZED" or "PART_CAPTURED" or "CAPTURED" or "CHECKOUT_COMPLETE"))
                {
                    logger.LogWarning(
                        "Rejecting Kustom {Event} webhook for order {OrderId}: authoritative status '{Status}' does not confirm payment.",
                        effectiveEvent,
                        orderId,
                        upperOrderStatus);
                    return WebhookProcessingResult.Failure(
                        $"Kustom order status '{upperOrderStatus}' does not confirm payment completion.");
                }
                else if (upperOrderStatus == "AUTHORIZED" && string.Equals(fraudStatus, "REJECTED", StringComparison.OrdinalIgnoreCase))
                {
                    eventType = WebhookEventType.PaymentFailed;
                }
                else if (upperOrderStatus == "AUTHORIZED" && string.Equals(fraudStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
                {
                    // Kustom calls the notification URL once its review ends
                    eventType = WebhookEventType.Unknown;
                }
            }

            var isCaptured = upperOrderStatus is "CAPTURED" or "PART_CAPTURED" ||
                             (string.IsNullOrEmpty(upperOrderStatus) && effectiveEvent == "ORDER_CAPTURED");

            decimal? amount = null;
            var refundId = details.TryGetProperty("refund_id", out var rid) ? rid.GetString() : null;
            if (eventType == WebhookEventType.RefundCompleted)
            {
                if (root.TryGetProperty("refunded_amount", out var refAmtEl) && refAmtEl.TryGetInt64(out var refMinor))
                {
                    amount = currencyService.FromMinorUnits(refMinor, resolvedCurrency);
                }
                else if (root.TryGetProperty("refund", out var refObj) &&
                         refObj.ValueKind == JsonValueKind.Object &&
                         refObj.TryGetProperty("refunded_amount", out var nestedRefEl) &&
                         nestedRefEl.TryGetInt64(out var nestedRefMinor))
                {
                    amount = currencyService.FromMinorUnits(nestedRefMinor, resolvedCurrency);
                }
                else if (effectiveEvent == "REFUND.CREATED" && !isSimulatedTestWebhook)
                {
                    // Portal webhooks only carry identifiers, so the amount has to be fetched
                    var fetchedRefundMinor = currency != null && _config is { } refundConfig && !string.IsNullOrWhiteSpace(refundId)
                        ? await FetchRefundedAmountAsync(refundConfig, orderId, refundId, cancellationToken)
                        : null;
                    if (fetchedRefundMinor is not > 0L)
                    {
                        return WebhookProcessingResult.Failure("Kustom refund amount could not be retrieved.");
                    }

                    amount = currencyService.FromMinorUnits(fetchedRefundMinor.Value, resolvedCurrency);
                }
            }
            else
            {
                var chosenMinor = isCaptured && authoritativeCapturedMinor.HasValue && authoritativeCapturedMinor.Value > 0
                    ? authoritativeCapturedMinor.Value
                    : authoritativeOrderMinor ?? payloadMinor;
                if (chosenMinor.HasValue)
                {
                    amount = currencyService.FromMinorUnits(chosenMinor.Value, resolvedCurrency);
                }
            }

            var isCapturedTotal = eventType == WebhookEventType.PaymentCompleted && isCaptured && authoritativeCapturedMinor > 0;
            var hostedPageEventId = isHostedPageCallback && root.TryGetProperty("event_id", out var eventIdEl)
                ? eventIdEl.GetString()
                : null;
            var eventId = TryGetHeader(headers, "webhook-id", out var whId)
                ? whId.Trim()
                : hostedPageEventId ??
                  (effectiveEvent == OrderStatusCallback
                    ? $"{orderId}:{effectiveEvent}:{upperOrderStatus}:{fraudStatus}{(isCapturedTotal ? $":{authoritativeCapturedMinor}" : null)}"
                    : !string.IsNullOrWhiteSpace(refundId)
                    ? $"{orderId}:{effectiveEvent}:{refundId}"
                    : $"{orderId}:{effectiveEvent}");

            return new WebhookProcessingResult
            {
                Success = true,
                EventType = eventType,
                EventId = eventId,
                TransactionId = eventType == WebhookEventType.RefundCompleted && !string.IsNullOrWhiteSpace(refundId)
                    ? refundId
                    : orderId,
                // Also ends an authorization that is on record, unless only an attempt failed
                OriginalTransactionId = eventType == WebhookEventType.RefundCompleted ||
                                        (eventType is WebhookEventType.PaymentFailed or WebhookEventType.PaymentCancelled && upperOrderStatus.Length > 0)
                    ? orderId
                    : null,
                InvoiceId = invoiceId,
                Amount = amount,
                CurrencyCode = resolvedCurrency,
                IsAuthorizedOnly = eventType == WebhookEventType.PaymentCompleted && !isCaptured,
                IsCapturedTotal = isCapturedTotal
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Invalid Kustom webhook payload.");
            return WebhookProcessingResult.Failure("Invalid Kustom webhook payload.");
        }
    }

    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(
        [
            new WebhookEventTemplate
            {
                EventType = "CHECKOUT_COMPLETE",
                DisplayName = "Checkout Complete",
                Description = "Kustom Checkout order authorized and awaiting capture.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new WebhookEventTemplate
            {
                EventType = "ORDER_CAPTURED",
                DisplayName = "Order Captured",
                Description = "Kustom order funds captured.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new WebhookEventTemplate
            {
                EventType = "ORDER_REFUNDED",
                DisplayName = "Order Refunded",
                Description = "Kustom order refund processed.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            }
        ]);
    }

    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var currency = (string.IsNullOrWhiteSpace(parameters.Currency) ? "SEK" : parameters.Currency).Trim().ToUpperInvariant();
        var minor = currencyService.ToMinorUnits(parameters.Amount, currency);
        var payload = !string.IsNullOrWhiteSpace(parameters.CustomPayload)
            ? parameters.CustomPayload
            : JsonSerializer.Serialize(new
            {
                order_id = parameters.TransactionId ?? Guid.NewGuid().ToString("D"),
                event_type = string.IsNullOrWhiteSpace(parameters.EventType) ? "CHECKOUT_COMPLETE" : parameters.EventType,
                merchant_reference1 = (parameters.InvoiceId ?? Guid.NewGuid()).ToString("N"),
                purchase_currency = currency,
                order_amount = minor
            });

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_config is { WebhookSecret.Length: > 0 } config)
        {
            var webhookId = $"msg_{Guid.NewGuid():N}";
            var webhookTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            if (TryComputeStandardWebhookSignature(webhookId, webhookTimestamp, payload, config.WebhookSecret, out var sig))
            {
                headers["webhook-id"] = webhookId;
                headers["webhook-timestamp"] = webhookTimestamp;
                headers["webhook-signature"] = $"v1,{sig}";
            }
        }

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
    }

    public static string ComputeHmacSha256Hex(string payload, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    public static bool TryComputeStandardWebhookSignature(
        string webhookId,
        string webhookTimestamp,
        string payload,
        string webhookSecret,
        out string signatureBase64)
    {
        signatureBase64 = string.Empty;
        if (string.IsNullOrWhiteSpace(webhookSecret))
        {
            return false;
        }

        byte[] keyBytes;
        var trimmedSecret = webhookSecret.Trim();
        if (trimmedSecret.StartsWith("whsec_", StringComparison.Ordinal))
        {
            var rawKey = trimmedSecret[6..];
            if (!TryDecodeBase64(rawKey, out keyBytes))
            {
                return false;
            }
        }
        else if (!TryDecodeBase64(trimmedSecret, out keyBytes))
        {
            keyBytes = Encoding.UTF8.GetBytes(trimmedSecret);
        }

        var signedContent = $"{webhookId}.{webhookTimestamp}.{payload}";
        using var hmac = new HMACSHA256(keyBytes);
        signatureBase64 = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(signedContent)));
        return true;
    }

    private (object[] OrderLines, long OrderTaxMinor) BuildOrderLinesAndTax(
        PaymentRequest request,
        string invoiceRef,
        string currency,
        long totalMinorAmount)
    {
        if (request.OrderLines is { Count: > 0 })
        {
            var lines = new List<object>(request.OrderLines.Count);
            long sumAmount = 0;
            long sumTax = 0;

            foreach (var line in request.OrderLines)
            {
                var qty = Math.Max(1, line.Quantity);
                var lineTotal = currencyService.ToMinorUnits(line.TotalAmount, currency);
                var lineTax = currencyService.ToMinorUnits(line.TaxAmount, currency);
                var taxRateBps = (int)Math.Round(line.TaxRate * 100m, MidpointRounding.AwayFromZero);

                int effectiveQty;
                long unitPrice;
                var name = string.IsNullOrWhiteSpace(line.Name) ? "Item" : line.Name.Trim();
                if (lineTotal % qty == 0)
                {
                    effectiveQty = qty;
                    unitPrice = lineTotal / qty;
                }
                else
                {
                    effectiveQty = 1;
                    unitPrice = lineTotal;
                    name = $"{name} (x{qty})";
                }

                sumAmount += lineTotal;
                sumTax += lineTax;

                lines.Add(new
                {
                    type = NormalizeOrderLineType(line.Type),
                    reference = string.IsNullOrWhiteSpace(line.Sku) ? invoiceRef : Truncate(line.Sku.Trim(), 255),
                    name = Truncate(name, 255),
                    quantity = effectiveQty,
                    unit_price = unitPrice,
                    tax_rate = taxRateBps,
                    total_amount = lineTotal,
                    total_tax_amount = lineTax
                });
            }

            if (sumAmount == totalMinorAmount && lines.Count > 0)
            {
                return ([.. lines], sumTax);
            }
        }

        var orderTaxMinor = request.TaxAmount.HasValue && request.TaxAmount.Value > 0m
            ? Math.Min(totalMinorAmount, currencyService.ToMinorUnits(request.TaxAmount.Value, currency))
            : 0L;
        var netMinor = totalMinorAmount - orderTaxMinor;
        var effectiveTaxRateBps = orderTaxMinor > 0 && netMinor > 0
            ? (int)Math.Min(10000m, Math.Round((decimal)orderTaxMinor / netMinor * 10000m, MidpointRounding.AwayFromZero))
            : 0;

        // Kustom rejects a line whose tax is more than 1 minor unit away from its rate, which rounding a blended rate
        // to two decimals can cause on large totals.
        var taxAtRate = (long)Math.Round(
            totalMinorAmount - (totalMinorAmount * 10000m / (10000m + effectiveTaxRateBps)),
            MidpointRounding.AwayFromZero);
        if (Math.Abs(taxAtRate - orderTaxMinor) > 1)
        {
            orderTaxMinor = taxAtRate;
        }

        return
        (
            [
                new
                {
                    type = "physical",
                    reference = invoiceRef,
                    name = Truncate(request.Description ?? $"Invoice {invoiceRef}", 255),
                    quantity = 1,
                    unit_price = totalMinorAmount,
                    tax_rate = effectiveTaxRateBps,
                    total_amount = totalMinorAmount,
                    total_tax_amount = orderTaxMinor
                }
            ],
            orderTaxMinor
        );
    }

    private Task<KustomOrderDetails> FetchOrderManagementDetailsAsync(
        KustomConfig config,
        string orderId,
        CancellationToken ct) =>
        FetchOrderDetailsAsync(config, "ordermanagement/v1/orders", orderId, ct);

    /// <summary>
    /// Fetches an order the shopper may have placed moments ago. Kustom queues completed orders into Order Management,
    /// so a 404 there can also mean "not copied yet": the Checkout order says which it is.
    /// </summary>
    private async Task<KustomOrderDetails> FetchPlacedOrderAsync(
        KustomConfig config,
        string orderId,
        CancellationToken ct)
    {
        var order = await FetchOrderManagementDetailsAsync(config, orderId, ct);
        return order.StatusCode == HttpStatusCode.NotFound
            ? await FetchOrderDetailsAsync(config, "checkout/v3/orders", orderId, ct)
            : order;
    }

    private async Task<long?> FetchRefundedAmountAsync(
        KustomConfig config,
        string orderId,
        string refundId,
        CancellationToken ct)
    {
        using var response = await SendAsync(
            config,
            HttpMethod.Get,
            $"ordermanagement/v1/orders/{Uri.EscapeDataString(orderId)}/refunds/{Uri.EscapeDataString(refundId)}",
            payload: null,
            idempotencyKey: null,
            ct);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("refunded_amount", out var amountEl) && amountEl.TryGetInt64(out var minor)
            ? minor
            : null;
    }

    private async Task<KustomOrderDetails> FetchOrderDetailsAsync(
        KustomConfig config,
        string resourcePath,
        string orderId,
        CancellationToken ct)
    {
        using var response = await SendAsync(
            config,
            HttpMethod.Get,
            $"{resourcePath}/{Uri.EscapeDataString(orderId)}",
            payload: null,
            idempotencyKey: null,
            ct);

        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Kustom order lookup failed ({StatusCode}) for order {OrderId}: {ResponseBody}",
                (int)response.StatusCode,
                orderId,
                TruncateForLog(text));
            return new KustomOrderDetails(
                Success: false,
                Status: null,
                Currency: null,
                MerchantReference1: null,
                OrderAmount: null,
                CapturedAmount: null,
                RemainingAuthorizedAmount: null,
                RefundedAmount: null,
                ErrorMessage: $"Kustom order lookup failed ({(int)response.StatusCode}).",
                StatusCode: response.StatusCode);
        }

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var status = root.TryGetProperty("status", out var s) ? s.GetString()?.Trim() : null;
        var currency = root.TryGetProperty("purchase_currency", out var cur) ? cur.GetString()?.Trim() : null;
        var merchantRef = root.TryGetProperty("merchant_reference1", out var refEl) ? refEl.GetString()?.Trim() : null;
        var fraudStatus = root.TryGetProperty("fraud_status", out var fraudEl) ? fraudEl.GetString()?.Trim() : null;

        long? orderAmount = root.TryGetProperty("order_amount", out var oa) && oa.TryGetInt64(out var oaVal) ? oaVal : null;
        long? capturedAmount = root.TryGetProperty("captured_amount", out var ca) && ca.TryGetInt64(out var caVal) ? caVal : null;
        long? remainingAuth = root.TryGetProperty("remaining_authorized_amount", out var ra) && ra.TryGetInt64(out var raVal) ? raVal : null;
        long? refundedAmount = root.TryGetProperty("refunded_amount", out var rf) && rf.TryGetInt64(out var rfVal) ? rfVal : null;

        return new KustomOrderDetails(
            Success: true,
            Status: status,
            Currency: currency,
            MerchantReference1: merchantRef,
            OrderAmount: orderAmount,
            CapturedAmount: capturedAmount,
            RemainingAuthorizedAmount: remainingAuth,
            RefundedAmount: refundedAmount,
            ErrorMessage: null,
            FraudStatus: fraudStatus);
    }

    private async Task AcknowledgeOrderAsync(
        KustomConfig config,
        string orderId,
        CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                $"ordermanagement/v1/orders/{Uri.EscapeDataString(orderId)}/acknowledge",
                payload: null,
                idempotencyKey: null,
                ct);

            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Forbidden)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                logger.LogWarning(
                    "Kustom order acknowledge returned ({StatusCode}) for order {OrderId}: {ResponseBody}",
                    (int)response.StatusCode,
                    orderId,
                    TruncateForLog(body));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to acknowledge Kustom order {OrderId}", orderId);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        KustomConfig config,
        HttpMethod method,
        string relativePath,
        object? payload,
        string? idempotencyKey,
        CancellationToken ct)
    {
        var client = httpClientFactory?.CreateClient(HttpClientName) ?? FallbackHttpClient.Value;
        using var request = new HttpRequestMessage(method, new Uri(new Uri(config.BaseUrl), relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", config.BasicAuth);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation(IdempotencyKeyHeader, idempotencyKey);
        }

        if (payload != null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request, ct);
    }

    private static (string Country, string Locale) ResolvePurchaseCountryAndLocale(
        string currency,
        string? billingCountryCode,
        string? requestedLocale)
    {
        var candidateCountry = billingCountryCode?.Trim().ToUpperInvariant();
        string country;
        if (!string.IsNullOrWhiteSpace(candidateCountry) &&
            candidateCountry.Length == 2 &&
            IsCountryCompatibleWithCurrency(candidateCountry, currency))
        {
            country = candidateCountry;
        }
        else
        {
            country = currency switch
            {
                "SEK" => "SE",
                "NOK" => "NO",
                "DKK" => "DK",
                "GBP" => "GB",
                "USD" => "US",
                "CHF" => "CH",
                "PLN" => "PL",
                "CAD" => "CA",
                "AUD" => "AU",
                "NZD" => "NZ",
                _ => "DE"
            };
        }

        var normalizedLocale = requestedLocale?.Trim().Replace('_', '-');
        if (!string.IsNullOrWhiteSpace(normalizedLocale) &&
            normalizedLocale.EndsWith($"-{country}", StringComparison.OrdinalIgnoreCase))
        {
            var dashIndex = normalizedLocale.IndexOf('-');
            if (dashIndex > 0)
            {
                var langPart = normalizedLocale[..dashIndex].ToLowerInvariant();
                return (country, $"{langPart}-{country}");
            }
        }

        var defaultLocale = country switch
        {
            "SE" => "sv-SE",
            "NO" => "nb-NO",
            "DK" => "da-DK",
            "FI" => "fi-FI",
            "DE" => "de-DE",
            "AT" => "de-AT",
            "CH" => "de-CH",
            "NL" => "nl-NL",
            "BE" => "nl-BE",
            "FR" => "fr-FR",
            "IT" => "it-IT",
            "ES" => "es-ES",
            "PT" => "pt-PT",
            "PL" => "pl-PL",
            "IE" => "en-IE",
            "GB" => "en-GB",
            "US" => "en-US",
            "CA" => "en-CA",
            "AU" => "en-AU",
            "NZ" => "en-NZ",
            _ => $"en-{country}"
        };

        return (country, defaultLocale);
    }

    private static bool IsCountryCompatibleWithCurrency(string country, string currency) => currency switch
    {
        "EUR" => EurozoneCountries.Contains(country),
        "SEK" => country == "SE",
        "NOK" => country == "NO",
        "DKK" => country == "DK",
        "GBP" => country == "GB",
        "USD" => country == "US",
        "CHF" => country == "CH",
        "PLN" => country == "PL",
        "CAD" => country == "CA",
        "AUD" => country == "AU",
        "NZD" => country == "NZ",
        _ => false
    };

    private static string NormalizeOrderLineType(string? lineType) => lineType?.Trim().ToLowerInvariant() switch
    {
        "digital" => "digital",
        "shipping_fee" => "shipping_fee",
        "discount" => "discount",
        "surcharge" => "surcharge",
        _ => "physical"
    };

    private static string BuildCallbackUrl(string webhookUrl, string invoiceRef, KustomConfig config)
    {
        var url = AppendQueryParam(webhookUrl, "invoice", invoiceRef, encodeValue: true);
        return AppendQueryParam(url, "token", ComputeHmacSha256Hex(invoiceRef, config.BasicAuth), encodeValue: true);
    }

    /// <summary>
    /// Returns the invoice a callback URL was issued for, or null when the URL carries no valid token.
    /// Kustom doesn't sign these callbacks, so the token is what proves where they came from.
    /// </summary>
    private Guid? GetTrustedCallbackInvoiceId(IDictionary<string, string> headers)
    {
        if (_config is not { } config ||
            GetCallbackQueryValue(headers, "invoice") is not { } invoiceRef ||
            GetCallbackQueryValue(headers, "token") is not { } token ||
            !FixedTimeEqualsExact(ComputeHmacSha256Hex(invoiceRef, config.BasicAuth), token))
        {
            return null;
        }

        return Guid.TryParse(invoiceRef, out var invoiceId) ? invoiceId : null;
    }

    private static string? GetCallbackQueryValue(IDictionary<string, string> headers, string name)
    {
        if (!TryGetHeader(headers, RequestUriHeader, out var requestUri))
        {
            return null;
        }

        var queryIndex = requestUri.IndexOf('?');
        if (queryIndex < 0)
        {
            return null;
        }

        foreach (var pair in requestUri[(queryIndex + 1)..].Split('&'))
        {
            var separator = pair.IndexOf('=');
            if (separator > 0 && string.Equals(pair[..separator], name, StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(pair[(separator + 1)..]);
            }
        }

        return null;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private string BuildReturnUrl(string url, Guid invoiceId)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        var fragment = string.Empty;
        var basePart = url;
        var hashIndex = url.IndexOf('#');
        if (hashIndex >= 0 && url.IndexOf('?', hashIndex) < 0)
        {
            basePart = url[..hashIndex];
            fragment = url[hashIndex..];
        }

        var queryParts = new List<string>(2);
        if (!basePart.Contains("invoiceId=", StringComparison.OrdinalIgnoreCase))
        {
            queryParts.Add($"invoiceId={invoiceId}");
        }

        if (!basePart.Contains("provider=", StringComparison.OrdinalIgnoreCase))
        {
            queryParts.Add($"provider={Uri.EscapeDataString(Metadata.Alias)}");
        }

        if (queryParts.Count == 0)
        {
            return url;
        }

        var separator = basePart.Contains('?') ? "&" : "?";
        return $"{basePart}{separator}{string.Join("&", queryParts)}{fragment}";
    }

    private static string AppendQueryParam(string url, string key, string value, bool encodeValue)
    {
        var sep = url.Contains('?') ? '&' : '?';
        var encodedVal = encodeValue ? Uri.EscapeDataString(value) : value;
        return $"{url}{sep}{key}={encodedVal}";
    }

    private static bool TryDecodeBase64(string input, out byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length % 4 != 0)
        {
            bytes = [];
            return false;
        }

        var buffer = new byte[(input.Length * 3) / 4];
        if (Convert.TryFromBase64String(input, buffer, out var written) && written > 0)
        {
            bytes = buffer[..written];
            return true;
        }

        bytes = [];
        return false;
    }

    private static bool FixedTimeEqualsExact(string expected, string provided)
    {
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(provided);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static bool TryGetHeader(IDictionary<string, string> headers, string name, out string value)
    {
        foreach (var kvp in headers)
        {
            if (string.Equals(kvp.Key, name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kvp.Value))
            {
                value = kvp.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static string TruncateForLog(string? content, int maxLength = 500)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var normalized = content.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        return normalized.Length <= maxLength ? normalized : normalized[..maxLength] + "...";
    }

    public void Dispose()
    {
        // Shared static FallbackHttpClient is managed for the lifetime of the process to avoid use-after-dispose races.
    }

    private sealed record KustomConfig(
        string BasicAuth,
        string WebhookSecret,
        string? TermsUrl,
        string BaseUrl);

    private sealed record KustomOrderDetails(
        bool Success,
        string? Status,
        string? Currency,
        string? MerchantReference1,
        long? OrderAmount,
        long? CapturedAmount,
        long? RemainingAuthorizedAmount,
        long? RefundedAmount,
        string? ErrorMessage,
        string? FraudStatus = null,
        HttpStatusCode? StatusCode = null);
}
