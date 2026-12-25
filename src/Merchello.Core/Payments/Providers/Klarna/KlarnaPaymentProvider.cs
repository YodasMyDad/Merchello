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

namespace Merchello.Core.Payments.Providers.Klarna;

/// <summary>
/// Standalone direct Klarna Payments API v1 + Hosted Payment Page (HPP) v1 + Order Management API v1 provider
/// (EU, NA, and OC regional endpoints) supporting Pay Now, Pay Later, Pay in 3, and Financing.
/// </summary>
public partial class KlarnaPaymentProvider(
    ILogger<KlarnaPaymentProvider> logger,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, IDisposable
{
    private const string ProviderAlias = Constants.PaymentProviders.Aliases.Klarna;
    private const string HttpClientName = "Klarna";
    private const string SignatureHeader = "Klarna-Signature";
    private const string SkipValidationHeader = "X-Merchello-Skip-Validation";
    private const string IdempotencyKeyHeader = "Klarna-Idempotency-Key";
    private const string RequestUriHeader = "X-Merchello-Internal-Request-Uri";

    // Clock-skew allowance for the far-future sanity check on an event time inside a signed webhook body.
    private static readonly TimeSpan MaxWebhookTimestampFutureSkew = TimeSpan.FromMinutes(15);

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

    private volatile KlarnaConfig? _config;

    public bool IsTestMode => Configuration?.IsTestMode ?? true;

    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Klarna Payments (Direct)",
        Icon = "icon-klarna",
        IconHtml = ProviderBrandLogoCatalog.Klarna,
        Description = "Direct standalone Klarna Payments API v1 integration (Pay Now, Pay Later, Pay in 3, and Financing) across EU, NA, and Oceania.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsRefundIdempotency = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## Klarna Payments (Direct) Setup Instructions

            1. Sign in to the [Klarna Merchant Portal](https://portal.klarna.com) and generate **Klarna API Credentials** (`Username` & `Password`).
            2. Choose your regional API endpoint (**EU**, **NA**, or **OC**) and configure **Auto Capture** (`PLACE_ORDER` vs `CAPTURE_ORDER`).
            3. Configure webhook notifications to `https://your-site.com/umbraco/merchello/webhooks/payments/klarna` and paste your signing secret (`Klarna-Signature` HMAC-SHA256; comma-separated secrets supported during key rotation).
            4. Uncheck **Test Mode** to switch from `api.playground.klarna.com` to `api.klarna.com`.
            """
    };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "klarna-pay-later",
            DisplayName = "Klarna Pay Later",
            Icon = "icon-klarna",
            IconHtml = ProviderBrandLogoCatalog.Klarna,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Klarna,
            Description = "Buy now, pay in 30 days with Klarna.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = true,
            DefaultSortOrder = 10,
            MethodType = PaymentMethodTypes.BuyNowPayLater
        },
        new PaymentMethodDefinition
        {
            Alias = "klarna-pay-now",
            DisplayName = "Klarna Pay Now",
            Icon = "icon-klarna",
            IconHtml = ProviderBrandLogoCatalog.Klarna,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Klarna,
            Description = "Pay immediately via Klarna.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 11
        },
        new PaymentMethodDefinition
        {
            Alias = "klarna-pay-in-3",
            DisplayName = "Klarna Pay in 3 / 4",
            Icon = "icon-klarna",
            IconHtml = ProviderBrandLogoCatalog.Klarna,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Klarna,
            Description = "Split your purchase into 3 or 4 interest-free installments with Klarna.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 12,
            MethodType = PaymentMethodTypes.BuyNowPayLater
        },
        new PaymentMethodDefinition
        {
            Alias = "klarna-financing",
            DisplayName = "Klarna Financing",
            Icon = "icon-klarna",
            IconHtml = ProviderBrandLogoCatalog.Klarna,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Klarna,
            Description = "Spread the cost over monthly installments with Klarna Financing.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 13,
            MethodType = PaymentMethodTypes.BuyNowPayLater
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
                Description = "Your Klarna API Username (UID) from the Klarna Merchant Portal",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "PK12345_..."
            },
            new()
            {
                Key = "password",
                Label = "API Password",
                Description = "Your Klarna API Password",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Your Klarna API password"
            },
            new()
            {
                Key = "region",
                Label = "API Region",
                Description = "Klarna API region (EU, NA, or OC)",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "EU",
                Options =
                [
                    new SelectOption { Value = "EU", Label = "Europe (EU)" },
                    new SelectOption { Value = "NA", Label = "North America (NA)" },
                    new SelectOption { Value = "OC", Label = "Oceania (OC)" }
                ]
            },
            new()
            {
                Key = "webhookSecret",
                Label = "Webhook Signing Secret",
                Description = "HMAC-SHA256 secret for Klarna-Signature webhook validation (supports comma-separated secrets for key rotation; required in Live mode, defaults to API password in Test mode only)",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = false
            },
            new()
            {
                Key = "autoCapture",
                Label = "Auto Capture",
                Description = "Capture orders immediately upon authorization (CAPTURE_ORDER). Leave unchecked for standard authorize-then-capture on shipment (PLACE_ORDER).",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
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
        var region = configuration?.GetValue("region")?.Trim().ToUpperInvariant() ?? "EU";
        var webhookSecret = configuration?.GetValue("webhookSecret")?.Trim();
        var autoCapture = configuration?.GetBool("autoCapture", defaultValue: false) ?? false;

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            _config = null;
            return;
        }

        var basicAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        var baseUrl = (IsTestMode, region) switch
        {
            (true, "NA") => "https://api-na.playground.klarna.com/",
            (false, "NA") => "https://api-na.klarna.com/",
            (true, "OC") => "https://api-oc.playground.klarna.com/",
            (false, "OC") => "https://api-oc.klarna.com/",
            (true, _) => "https://api.playground.klarna.com/",
            _ => "https://api.klarna.com/"
        };

        _config = new KlarnaConfig(
            BasicAuth: basicAuth,
            WebhookSecret: !string.IsNullOrWhiteSpace(webhookSecret)
                ? webhookSecret
                : (IsTestMode ? password : string.Empty),
            AutoCapture: autoCapture,
            BaseUrl: baseUrl);
    }

    public override async Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentSessionResult.Failed("Klarna is not configured. Please enter your API Username and API Password.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            return PaymentSessionResult.Failed("Return URL is required for Klarna payments.");
        }

        try
        {
            var currency = request.Currency.Trim().ToUpperInvariant();
            var minorAmount = currencyService.ToMinorUnits(request.Amount, currency);
            var (country, locale) = ResolvePurchaseCountryAndLocale(currency, request.BillingCountryCode, request.Locale);
            var invoiceRef = request.InvoiceId.ToString("N");
            var (orderLines, orderTaxMinor) = BuildOrderLinesAndTax(
                request.OrderLines,
                request.TaxAmount,
                request.Description,
                invoiceRef,
                currency,
                minorAmount);
            var baseReturnUrl = BuildReturnUrl(request.ReturnUrl, request.InvoiceId);
            var rawCancelUrl = string.IsNullOrWhiteSpace(request.CancelUrl) ? request.ReturnUrl : request.CancelUrl;
            var cancelUrl = BuildReturnUrl(rawCancelUrl, request.InvoiceId);

            // Step 1: Create Klarna Payments v1 session
            var sessionPayload = new Dictionary<string, object?>
            {
                ["acquiring_channel"] = "ECOMMERCE",
                ["intent"] = "buy",
                ["purchase_country"] = country,
                ["purchase_currency"] = currency,
                ["locale"] = locale,
                ["order_amount"] = minorAmount,
                ["order_tax_amount"] = orderTaxMinor,
                ["merchant_reference1"] = invoiceRef,
                ["order_lines"] = orderLines
            };

            var callbackUrl = string.IsNullOrWhiteSpace(request.WebhookUrl)
                ? null
                : BuildCallbackUrl(request.WebhookUrl, invoiceRef, config);

            // Tells us how Klarna's review of a pending order ended. Klarna rejects the session unless it is HTTPS.
            if (callbackUrl?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true)
            {
                sessionPayload["merchant_urls"] = new { notification = callbackUrl };
            }

            using var sessionResponse = await SendAsync(
                config,
                HttpMethod.Post,
                "payments/v1/sessions",
                sessionPayload,
                idempotencyKey: null,
                cancellationToken);
            var sessionText = await sessionResponse.Content.ReadAsStringAsync(cancellationToken);
            if (!sessionResponse.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Klarna Payments session creation failed ({StatusCode}) for invoice {InvoiceId}: {ResponseBody}",
                    (int)sessionResponse.StatusCode,
                    request.InvoiceId,
                    TruncateForLog(sessionText));
                return PaymentSessionResult.Failed(
                    $"Klarna Payments API error ({(int)sessionResponse.StatusCode}).",
                    ((int)sessionResponse.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            using var sessionDoc = JsonDocument.Parse(sessionText);
            var sessionRoot = sessionDoc.RootElement;
            var sessionId = sessionRoot.TryGetProperty("session_id", out var sid) ? sid.GetString() : null;
            var clientToken = sessionRoot.TryGetProperty("client_token", out var ctEl) ? ctEl.GetString() : null;

            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return PaymentSessionResult.Failed("Klarna did not return a session_id.");
            }

            // Step 2: Chain Klarna Hosted Payment Page (HPP) v1 session to obtain genuine redirect_url
            var hppOptions = new Dictionary<string, object?>
            {
                ["place_order_mode"] = config.AutoCapture ? "CAPTURE_ORDER" : "PLACE_ORDER"
            };

            var methodCategory = MapMethodAliasToCategory(request.MethodAlias);
            if (methodCategory != null && IsCategoryOffered(sessionRoot, methodCategory))
            {
                hppOptions["payment_method_category"] = methodCategory;
            }

            var hppMerchantUrls = new Dictionary<string, object?>
            {
                ["success"] = AppendQueryParam(baseReturnUrl, "order_id", "{{order_id}}", encodeValue: false),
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
                payment_session_url = $"{config.BaseUrl}payments/v1/sessions/{Uri.EscapeDataString(sessionId)}",
                options = hppOptions,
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
                    "Klarna HPP session creation failed ({StatusCode}) for invoice {InvoiceId}, session {SessionId}: {ResponseBody}",
                    (int)hppResponse.StatusCode,
                    request.InvoiceId,
                    sessionId,
                    TruncateForLog(hppText));
                return PaymentSessionResult.Failed(
                    $"Klarna Hosted Payment Page API error ({(int)hppResponse.StatusCode}).",
                    ((int)hppResponse.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            using var hppDoc = JsonDocument.Parse(hppText);
            var redirectUrl = hppDoc.RootElement.TryGetProperty("redirect_url", out var rUrl) ? rUrl.GetString() : null;
            if (string.IsNullOrWhiteSpace(redirectUrl))
            {
                return PaymentSessionResult.Failed("Klarna Hosted Payment Page did not return a redirect_url.");
            }

            return new PaymentSessionResult
            {
                Success = true,
                IntegrationType = PaymentIntegrationType.Redirect,
                SessionId = sessionId,
                ClientToken = clientToken,
                RedirectUrl = redirectUrl,
                ProviderAlias = ProviderAlias,
                MethodAlias = request.MethodAlias
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Klarna payment session for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed("An unexpected error occurred while creating the Klarna payment session.");
        }
    }

    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return string.IsNullOrWhiteSpace(request.AuthorizationToken)
                ? PaymentResult.TransientFailure("Klarna is not configured.")
                : PaymentResult.Failed("Klarna is not configured.");
        }

        var authToken = request.AuthorizationToken;
        if (string.IsNullOrWhiteSpace(authToken) && request.RedirectParams != null)
        {
            request.RedirectParams.TryGetValue("authorization_token", out authToken);
        }

        if (!string.IsNullOrWhiteSpace(authToken))
        {
            // Exchange Klarna authorization token for a real Klarna order
            var currency = (request.CurrencyCode ?? "EUR").Trim().ToUpperInvariant();
            var amount = request.Amount ?? 0m;
            if (amount <= 0m)
            {
                return PaymentResult.Failed("Klarna order amount must be greater than zero.");
            }

            var minorAmount = currencyService.ToMinorUnits(amount, currency);
            var quantizedAmount = currencyService.FromMinorUnits(minorAmount, currency);
            var invoiceRef = request.InvoiceId.ToString("N");
            string? billingCountry = null;
            string? requestedLocale = null;
            string? notificationUrl = null;
            if (request.Metadata != null)
            {
                request.Metadata.TryGetValue("billingCountryCode", out billingCountry);
                request.Metadata.TryGetValue("locale", out requestedLocale);
                request.Metadata.TryGetValue("notificationUrl", out notificationUrl);
                notificationUrl ??= request.Metadata.GetValueOrDefault("webhookUrl");
            }

            var (country, locale) = ResolvePurchaseCountryAndLocale(currency, billingCountry, requestedLocale);

            try
            {
                var merchantUrls = new Dictionary<string, object?>();
                if (!string.IsNullOrWhiteSpace(request.ReturnUrl))
                {
                    merchantUrls["confirmation"] = request.ReturnUrl;
                }

                if (!string.IsNullOrWhiteSpace(notificationUrl))
                {
                    merchantUrls["notification"] = notificationUrl;
                }

                var (orderLines, orderTaxMinor) = BuildOrderLinesAndTax(
                    request.OrderLines,
                    request.TaxAmount,
                    request.Description,
                    invoiceRef,
                    currency,
                    minorAmount);

                var orderPayload = new Dictionary<string, object?>
                {
                    ["purchase_country"] = country,
                    ["purchase_currency"] = currency,
                    ["locale"] = locale,
                    ["order_amount"] = minorAmount,
                    ["order_tax_amount"] = orderTaxMinor,
                    ["merchant_reference1"] = invoiceRef,
                    ["auto_capture"] = config.AutoCapture,
                    ["order_lines"] = orderLines
                };

                if (merchantUrls.Count > 0)
                {
                    orderPayload["merchant_urls"] = merchantUrls;
                }

                using var response = await SendAsync(
                    config,
                    HttpMethod.Post,
                    $"payments/v1/authorizations/{Uri.EscapeDataString(authToken)}/order",
                    orderPayload,
                    idempotencyKey: request.IdempotencyKey,
                    cancellationToken);

                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogWarning(
                        "Klarna order placement failed ({StatusCode}) for invoice {InvoiceId}: {ResponseBody}",
                        (int)response.StatusCode,
                        request.InvoiceId,
                        TruncateForLog(text));
                    var placementError = $"Klarna order placement failed ({(int)response.StatusCode}).";
                    return response.StatusCode == HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500
                        ? PaymentResult.TransientFailure(placementError)
                        : PaymentResult.Failed(placementError);
                }

                using var doc = JsonDocument.Parse(text);
                var orderId = doc.RootElement.TryGetProperty("order_id", out var oid) ? oid.GetString() : null;
                var fraudStatus = doc.RootElement.TryGetProperty("fraud_status", out var fs) ? fs.GetString() : null;

                if (string.IsNullOrWhiteSpace(orderId))
                {
                    return PaymentResult.TransientFailure("Klarna did not return an order_id.");
                }

                if (string.Equals(fraudStatus, "REJECTED", StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Declined("Klarna rejected the order.", "fraud_rejected");
                }

                if (string.Equals(fraudStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Pending(orderId, quantizedAmount);
                }

                if (!string.Equals(fraudStatus, "ACCEPTED", StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.TransientFailure($"Unexpected Klarna fraud_status: {fraudStatus ?? "unknown"}.", "fraud_unknown");
                }

                return config.AutoCapture
                    ? PaymentResult.Completed(orderId, quantizedAmount)
                    : PaymentResult.Authorized(orderId, quantizedAmount);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error placing Klarna order for invoice {InvoiceId}", request.InvoiceId);
                return PaymentResult.TransientFailure("The Klarna order outcome could not be confirmed.");
            }
        }

        string? existingOrderId = null;
        if (request.RedirectParams != null)
        {
            request.RedirectParams.TryGetValue("order_id", out existingOrderId);
            existingOrderId ??= request.RedirectParams.GetValueOrDefault("orderId");
        }

        if (string.IsNullOrWhiteSpace(existingOrderId))
        {
            existingOrderId = request.SessionId;
        }

        if (string.IsNullOrWhiteSpace(existingOrderId))
        {
            return PaymentResult.Failed("Klarna authorization_token or order_id is required.");
        }

        try
        {
            var order = await FetchOrderManagementDetailsAsync(config, existingOrderId, cancellationToken);
            if (!order.Success)
            {
                var lookupError = order.ErrorMessage ?? "Klarna order lookup failed.";
                return order.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound
                    ? PaymentResult.Failed(lookupError, "payment_not_found")
                    : PaymentResult.TransientFailure(lookupError);
            }

            if (request.InvoiceId != Guid.Empty)
            {
                var returnedRef = order.MerchantReference1;
                if (string.IsNullOrWhiteSpace(returnedRef))
                {
                    return PaymentMismatch.CreateWithoutReference(order.Status?.Trim().ToUpperInvariant() is "CANCELLED" or "EXPIRED", existingOrderId);
                }

                if (!string.Equals(returnedRef, request.InvoiceId.ToString("N"), StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(returnedRef, request.InvoiceId.ToString("D"), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Failed("Klarna order merchant_reference1 does not match the requested invoice.", "invoice_mismatch");
                }
            }

            var currency = order.Currency;
            if (!string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                if (string.IsNullOrWhiteSpace(currency) ||
                    !string.Equals(currency, request.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentMismatch.Create(
                        order.Status?.Trim().ToUpperInvariant() is "AUTHORIZED" or "PART_CAPTURED" or "CAPTURED",
                        $"Klarna order currency ({currency ?? "missing"}) does not match expected currency ({request.CurrencyCode}).",
                        "currency_mismatch",
                        existingOrderId);
                }
            }

            currency ??= "EUR";

            var normalizedStatus = (order.Status ?? string.Empty).Trim().ToUpperInvariant();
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
                    return PaymentResult.Declined("Klarna rejected the order.", "fraud_rejected");
                }

                if (string.Equals(order.FraudStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Pending(existingOrderId, currencyService.FromMinorUnits(order.OrderAmount.Value, currency));
                }
            }

            return normalizedStatus switch
            {
                "CAPTURED" or "PART_CAPTURED" when !hasEffectiveAmount || amount <= 0m => PaymentResult.TransientFailure("Klarna captured order did not report a valid captured amount."),
                "CAPTURED" or "PART_CAPTURED" => PaymentResult.Completed(existingOrderId, amount),
                "AUTHORIZED" when !order.OrderAmount.HasValue || order.OrderAmount.Value <= 0L => PaymentResult.TransientFailure("Klarna authorized order did not report a valid amount."),
                "AUTHORIZED" => PaymentResult.Authorized(existingOrderId, currencyService.FromMinorUnits(order.OrderAmount!.Value, currency)),
                "PENDING" => PaymentResult.Pending(existingOrderId, order.OrderAmount.HasValue ? currencyService.FromMinorUnits(order.OrderAmount.Value, currency) : currencyService.Round(request.Amount ?? 0m, currency)),
                "CANCELLED" or "EXPIRED" => PaymentResult.Declined($"Klarna order status: {order.Status}", order.Status),
                _ => PaymentResult.TransientFailure($"Klarna order status: {order.Status}", order.Status)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error fetching Klarna order {OrderId}", existingOrderId);
            return PaymentResult.TransientFailure("The Klarna payment status could not be confirmed.");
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
            return PaymentCaptureResult.Failure("Klarna is not configured.");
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
                    return PaymentCaptureResult.Failure(order.ErrorMessage ?? "Unable to retrieve Klarna order details for capture.");
                }

                resolvedCurrency ??= !string.IsNullOrWhiteSpace(order.Currency)
                    ? order.Currency.Trim().ToUpperInvariant()
                    : "EUR";

                if (!amount.HasValue)
                {
                    var remaining = order.RemainingAuthorizedAmount
                        ?? ((order.OrderAmount ?? 0L) - (order.CapturedAmount ?? 0L));
                    if (remaining <= 0)
                    {
                        return PaymentCaptureResult.Failure("No remaining authorized amount available to capture on Klarna order.");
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
                    "Klarna capture failed ({StatusCode}) for order {OrderId}: {ResponseBody}",
                    (int)response.StatusCode,
                    transactionId,
                    TruncateForLog(responseText));
                return CaptureFailure.FromStatus((int)response.StatusCode, $"Klarna capture failed ({(int)response.StatusCode}).");
            }

            var captureId = response.Headers.TryGetValues("Capture-Id", out var ids)
                ? ids.FirstOrDefault() ?? transactionId
                : transactionId;
            // Klarna refunds always target order_id, so keep original order_id on Payment.TransactionId.
            return PaymentCaptureResult.Successful(captureId, quantizedAmount, replacePaymentTransactionId: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing Klarna order {OrderId}", transactionId);
            return CaptureFailure.FromException(ex, "An unexpected error occurred while capturing the Klarna payment.");
        }
    }

    public override async Task<PaymentVoidResult> VoidPaymentAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentVoidResult.Failure("Klarna is not configured.");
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
                    "Klarna cancel failed ({StatusCode}) for order {OrderId}: {ResponseBody}",
                    (int)response.StatusCode,
                    transactionId,
                    TruncateForLog(responseText));
                return PaymentVoidResult.Failure($"Klarna cancel failed ({(int)response.StatusCode}).");
            }

            return PaymentVoidResult.Successful(transactionId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error cancelling Klarna order {OrderId}", transactionId);
            return PaymentVoidResult.Failure("An unexpected error occurred while cancelling the Klarna authorization.");
        }
    }

    public override async Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return RefundResult.Refused("Klarna is not configured.");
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
                    return RefundResult.Refused(order.ErrorMessage ?? "Unable to retrieve Klarna order details for refund.");
                }

                resolvedCurrency ??= !string.IsNullOrWhiteSpace(order.Currency)
                    ? order.Currency.Trim().ToUpperInvariant()
                    : "EUR";

                if (!rawRefundAmount.HasValue || rawRefundAmount.Value <= 0m)
                {
                    resolvedMinor = (order.CapturedAmount ?? order.OrderAmount ?? 0L) - (order.RefundedAmount ?? 0L);
                }
            }

            var currency = resolvedCurrency ?? "EUR";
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
                    "Klarna refund failed ({StatusCode}) for order {OrderId}: {ResponseBody}",
                    (int)response.StatusCode,
                    request.TransactionId,
                    TruncateForLog(responseText));
                return RefundFailure.FromStatus((int)response.StatusCode, $"Klarna refund failed ({(int)response.StatusCode}).");
            }

            var refundId = response.Headers.TryGetValues("Refund-Id", out var ids)
                ? ids.FirstOrDefault() ?? $"klarna_ref_{Guid.NewGuid():N}"
                : $"klarna_ref_{Guid.NewGuid():N}";
            return RefundResult.Successful(refundId, quantizedAmount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Klarna order {OrderId}", request.TransactionId);
            return RefundFailure.FromException(ex, "An unexpected error occurred while refunding the Klarna payment.", isSent);
        }
    }

    public override Task<bool> ValidateWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        if (IsTestMode &&
            TryGetHeader(headers, SkipValidationHeader, out var skip) &&
            string.Equals(skip, "true", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(true);
        }

        if (!string.IsNullOrWhiteSpace(payload) && GetTrustedCallbackInvoiceId(headers).HasValue)
        {
            return Task.FromResult(true);
        }

        if (_config is not { } config || string.IsNullOrWhiteSpace(config.WebhookSecret) || string.IsNullOrWhiteSpace(payload))
        {
            return Task.FromResult(false);
        }

        if (!TryGetHeader(headers, SignatureHeader, out var signature))
        {
            return Task.FromResult(false);
        }

        var provided = signature.Trim().ToLowerInvariant();
        var secrets = config.WebhookSecret.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Klarna signs the raw request body only (HMAC-SHA256, lowercase hex). No timestamp header is part of that
        // scheme and any such header is unauthenticated, so none is read: it must never decide whether a validly
        // signed webhook is accepted.
        var signatureValid = false;
        foreach (var secret in secrets)
        {
            var expected = ComputeHmacSha256Hex(payload, secret);
            if (FixedTimeEqualsExact(expected, provided))
            {
                signatureValid = true;
                break;
            }
        }

        if (!signatureValid)
        {
            return Task.FromResult(false);
        }

        // Sanity-check any event time embedded inside the HMAC-protected JSON payload (occurred_at, created_at,
        // event_time, or timestamp): it must parse and must not be implausibly far in the future. Klarna retries
        // carry the identical body (attempts up to 12 hours apart), so the event's age is deliberately not limited:
        // replays are stopped by event-id dedupe.
        if (!HasPlausibleSignedPayloadTimestamp(payload))
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    public override async Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;

            // Hosted Payment Page status callbacks nest their fields under "session"
            var isHostedPageCallback = root.TryGetProperty("session", out var sessionEl) && sessionEl.ValueKind == JsonValueKind.Object;
            var details = isHostedPageCallback ? sessionEl : root;
            var trustedInvoiceId = GetTrustedCallbackInvoiceId(headers);
            var orderId = details.TryGetProperty("order_id", out var oid) ? oid.GetString() ?? string.Empty : string.Empty;
            var sessionId = details.TryGetProperty("session_id", out var sid) ? sid.GetString() ?? string.Empty : string.Empty;
            var eventName = root.TryGetProperty("event_type", out var ev) ? ev.GetString() ?? string.Empty : string.Empty;
            var hppStatus = details.TryGetProperty("status", out var st) ? st.GetString() ?? string.Empty : string.Empty;
            var currency = root.TryGetProperty("purchase_currency", out var cur) ? cur.GetString()?.Trim().ToUpperInvariant() : null;
            long? payloadMinor = root.TryGetProperty("order_amount", out var amt) && amt.TryGetInt64(out var parsedMinor)
                ? parsedMinor
                : null;
            Guid? invoiceId = trustedInvoiceId ??
                (root.TryGetProperty("merchant_reference1", out var invRef) && Guid.TryParse(invRef.GetString(), out var inv)
                    ? inv
                    : null);

            var effectiveEvent = !string.IsNullOrWhiteSpace(eventName)
                ? eventName.Trim().ToUpperInvariant()
                : hppStatus.Trim().ToUpperInvariant();

            var eventType = effectiveEvent switch
            {
                "FRAUD_RISK_ACCEPTED" or "ORDER_CAPTURED" or "ORDER_AUTHORIZED" or "COMPLETED" => WebhookEventType.PaymentCompleted,
                "FRAUD_RISK_REJECTED" or "FRAUD_RISK_STOPPED" or "FAILED" => WebhookEventType.PaymentFailed,
                "ORDER_REFUNDED" => WebhookEventType.RefundCompleted,
                "ORDER_CANCELLED" or "CANCELLED" or "EXPIRED" => WebhookEventType.PaymentCancelled,
                _ => WebhookEventType.Unknown
            };

            // The shopper can still retry or pick another method after any other hosted page status. The other unsigned
            // callback only ever reports the outcome of Klarna's review.
            if ((isHostedPageCallback && effectiveEvent != "COMPLETED") ||
                (!isHostedPageCallback && trustedInvoiceId.HasValue && !effectiveEvent.StartsWith("FRAUD_RISK_", StringComparison.Ordinal)))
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

            // Always verify authoritative Klarna order state on PaymentCompleted webhooks (and when enriching missing fields)
            if (eventType == WebhookEventType.PaymentCompleted &&
                _config != null &&
                !isSimulatedTestWebhook &&
                string.IsNullOrWhiteSpace(orderId))
            {
                logger.LogWarning("Failing closed on Klarna {Event} webhook: missing order_id for authoritative verification.", effectiveEvent);
                return WebhookProcessingResult.Failure("Klarna webhook missing order_id for authoritative payment verification.");
            }

            var endsPayment = !isSimulatedTestWebhook && eventType is WebhookEventType.PaymentFailed or WebhookEventType.PaymentCancelled;
            var shouldFetchOrder = !string.IsNullOrWhiteSpace(orderId) &&
                _config != null &&
                (eventType == WebhookEventType.PaymentCompleted ||
                 endsPayment ||
                 trustedInvoiceId.HasValue ||
                 !invoiceId.HasValue ||
                 !payloadMinor.HasValue ||
                 string.IsNullOrWhiteSpace(currency));

            if (shouldFetchOrder)
            {
                var order = await FetchOrderManagementDetailsAsync(_config!, orderId, cancellationToken);
                if (order.Success)
                {
                    authoritativeOrderStatus = order.Status;
                    authoritativeOrderMinor = order.OrderAmount;
                    authoritativeCapturedMinor = order.CapturedAmount;
                    fraudStatus = order.FraudStatus;

                    if (trustedInvoiceId.HasValue &&
                        (!Guid.TryParse(order.MerchantReference1, out var orderInvoiceId) || orderInvoiceId != trustedInvoiceId))
                    {
                        logger.LogWarning("Rejecting Klarna {Event} callback: order {OrderId} belongs to another invoice.", effectiveEvent, orderId);
                        return WebhookProcessingResult.Failure("Klarna order does not match the invoice the callback was issued for.");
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
                         (eventType == WebhookEventType.RefundCompleted && !invoiceId.HasValue && !isSimulatedTestWebhook) ||
                         (trustedInvoiceId.HasValue && eventType != WebhookEventType.Unknown))
                {
                    logger.LogWarning(
                        "Failing closed on Klarna {Event} webhook for order {OrderId}: authoritative order lookup failed ({Error}).",
                        effectiveEvent,
                        orderId,
                        order.ErrorMessage);
                    return WebhookProcessingResult.Failure(
                        $"Failed to verify authoritative Klarna order state: {order.ErrorMessage ?? "API lookup failed."}");
                }
            }

            var resolvedCurrency = currency ?? "EUR";
            var upperOrderStatus = (authoritativeOrderStatus ?? string.Empty).Trim().ToUpperInvariant();

            // "CLOSED" only says that nothing is left to capture
            if (upperOrderStatus == "CLOSED")
            {
                upperOrderStatus = authoritativeCapturedMinor > 0 ? "CAPTURED" : "CANCELLED";
            }

            // Calls can be late, so the order says whether the payment has really ended
            if (endsPayment && upperOrderStatus.Length > 0)
            {
                eventType = upperOrderStatus switch
                {
                    "CAPTURED" or "PART_CAPTURED" => WebhookEventType.PaymentCompleted,
                    "CANCELLED" or "EXPIRED" => WebhookEventType.PaymentCancelled,
                    _ => effectiveEvent.StartsWith("FRAUD_RISK_", StringComparison.Ordinal) ? WebhookEventType.PaymentFailed : eventType
                };
                if (eventType == WebhookEventType.PaymentCompleted)
                {
                    logger.LogWarning(
                        "Klarna sent {Event} for order {OrderId}, which is {Status}. The payment stands; check the order in Klarna's portal.",
                        effectiveEvent,
                        orderId,
                        upperOrderStatus);
                }
            }

            // Fail closed when authoritative order status is blank or contradicts a PaymentCompleted event
            if (eventType == WebhookEventType.PaymentCompleted &&
                (shouldFetchOrder || !string.IsNullOrEmpty(upperOrderStatus)))
            {
                if (string.IsNullOrEmpty(upperOrderStatus))
                {
                    logger.LogWarning(
                        "Failing closed on Klarna {Event} webhook for order {OrderId}: authoritative order status was empty.",
                        effectiveEvent,
                        orderId);
                    return WebhookProcessingResult.Failure("Klarna authoritative order response did not include a payment status.");
                }
                if (upperOrderStatus is "CANCELLED" or "EXPIRED")
                {
                    logger.LogWarning(
                        "Remapping Klarna {Event} webhook for order {OrderId} to PaymentCancelled because authoritative status is {Status}.",
                        effectiveEvent,
                        orderId,
                        upperOrderStatus);
                    eventType = WebhookEventType.PaymentCancelled;
                }
                else if (upperOrderStatus is "REJECTED" or "FAILED" or "STOPPED")
                {
                    logger.LogWarning(
                        "Remapping Klarna {Event} webhook for order {OrderId} to PaymentFailed because authoritative status is {Status}.",
                        effectiveEvent,
                        orderId,
                        upperOrderStatus);
                    eventType = WebhookEventType.PaymentFailed;
                }
                else if (upperOrderStatus is not ("AUTHORIZED" or "PART_CAPTURED" or "CAPTURED" or "CHECKOUT_COMPLETE"))
                {
                    logger.LogWarning(
                        "Rejecting Klarna {Event} webhook for order {OrderId}: authoritative status '{Status}' does not confirm payment.",
                        effectiveEvent,
                        orderId,
                        upperOrderStatus);
                    return WebhookProcessingResult.Failure(
                        $"Klarna order status '{upperOrderStatus}' does not confirm payment completion.");
                }
                else if (upperOrderStatus == "AUTHORIZED" && string.Equals(fraudStatus, "REJECTED", StringComparison.OrdinalIgnoreCase))
                {
                    eventType = WebhookEventType.PaymentFailed;
                }
                else if (upperOrderStatus == "AUTHORIZED" && string.Equals(fraudStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
                {
                    if (effectiveEvent == "FRAUD_RISK_ACCEPTED")
                    {
                        return WebhookProcessingResult.Failure("Klarna order is still under review.");
                    }

                    // Klarna sends FRAUD_RISK_ACCEPTED or FRAUD_RISK_REJECTED once its review ends
                    eventType = WebhookEventType.Unknown;
                }
            }

            var isCaptured = upperOrderStatus is "CAPTURED" or "PART_CAPTURED" ||
                             (string.IsNullOrEmpty(upperOrderStatus) && effectiveEvent == "ORDER_CAPTURED");

            decimal? amount = null;
            var refundId = root.TryGetProperty("refund_id", out var rid) ? rid.GetString() : null;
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

            var txRef = !string.IsNullOrWhiteSpace(orderId) ? orderId : sessionId;
            var isCapturedTotal = eventType == WebhookEventType.PaymentCompleted && isCaptured && authoritativeCapturedMinor > 0;
            var eventId = !string.IsNullOrWhiteSpace(refundId)
                ? $"{txRef}:{effectiveEvent}:{refundId}"
                : isCapturedTotal && effectiveEvent == "ORDER_CAPTURED"
                    ? $"{txRef}:{effectiveEvent}:{authoritativeCapturedMinor}"
                    : $"{txRef}:{effectiveEvent}";
            if (isHostedPageCallback &&
                root.TryGetProperty("event_id", out var eventIdEl) &&
                eventIdEl.GetString() is { Length: > 0 } hostedPageEventId)
            {
                eventId = hostedPageEventId;
            }

            return new WebhookProcessingResult
            {
                Success = true,
                EventType = eventType,
                EventId = eventId,
                TransactionId = eventType == WebhookEventType.RefundCompleted && !string.IsNullOrWhiteSpace(refundId)
                    ? refundId
                    : txRef,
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
            logger.LogWarning(ex, "Invalid Klarna webhook payload.");
            return WebhookProcessingResult.Failure("Invalid Klarna webhook payload.");
        }
    }

    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(
        [
            new WebhookEventTemplate
            {
                EventType = "FRAUD_RISK_ACCEPTED",
                DisplayName = "Fraud Risk Accepted",
                Description = "Klarna accepted the order (authorized or captured based on order status).",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new WebhookEventTemplate
            {
                EventType = "FRAUD_RISK_REJECTED",
                DisplayName = "Fraud Risk Rejected",
                Description = "Klarna rejected the order.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new WebhookEventTemplate
            {
                EventType = "ORDER_CAPTURED",
                DisplayName = "Order Captured",
                Description = "Klarna order funds captured.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            }
        ]);
    }

    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var currency = (string.IsNullOrWhiteSpace(parameters.Currency) ? "EUR" : parameters.Currency).Trim().ToUpperInvariant();
        var minor = currencyService.ToMinorUnits(parameters.Amount, currency);
        var payload = !string.IsNullOrWhiteSpace(parameters.CustomPayload)
            ? parameters.CustomPayload
            : JsonSerializer.Serialize(new
            {
                order_id = parameters.TransactionId ?? Guid.NewGuid().ToString("D"),
                event_type = string.IsNullOrWhiteSpace(parameters.EventType) ? "FRAUD_RISK_ACCEPTED" : parameters.EventType,
                merchant_reference1 = (parameters.InvoiceId ?? Guid.NewGuid()).ToString("N"),
                purchase_currency = currency,
                order_amount = minor
            });

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_config is { WebhookSecret.Length: > 0 } config)
        {
            var primarySecret = config.WebhookSecret
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() ?? config.WebhookSecret;
            headers[SignatureHeader] = ComputeHmacSha256Hex(payload, primarySecret);
        }

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
    }

    public static string ComputeHmacSha256Hex(string payload, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private (object[] OrderLines, long OrderTaxMinor) BuildOrderLinesAndTax(
        IReadOnlyList<PaymentRequestLineItem>? requestOrderLines,
        decimal? requestTaxAmount,
        string? requestDescription,
        string invoiceRef,
        string currency,
        long totalMinorAmount)
    {
        if (requestOrderLines is { Count: > 0 })
        {
            var lines = new List<object>(requestOrderLines.Count);
            long sumAmount = 0;
            long sumTax = 0;

            foreach (var line in requestOrderLines)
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

        var orderTaxMinor = requestTaxAmount.HasValue && requestTaxAmount.Value > 0m
            ? Math.Min(totalMinorAmount, currencyService.ToMinorUnits(requestTaxAmount.Value, currency))
            : 0L;
        var netMinor = totalMinorAmount - orderTaxMinor;
        var effectiveTaxRateBps = orderTaxMinor > 0 && netMinor > 0
            ? (int)Math.Min(10000m, Math.Round((decimal)orderTaxMinor / netMinor * 10000m, MidpointRounding.AwayFromZero))
            : 0;

        // Klarna rejects a line whose tax is more than 1 minor unit away from its rate, which rounding a blended rate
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
                    name = string.IsNullOrWhiteSpace(requestDescription) ? $"Invoice {invoiceRef}" : Truncate(requestDescription.Trim(), 255),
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

    private async Task<KlarnaOrderDetails> FetchOrderManagementDetailsAsync(
        KlarnaConfig config,
        string orderId,
        CancellationToken ct)
    {
        using var response = await SendAsync(
            config,
            HttpMethod.Get,
            $"ordermanagement/v1/orders/{Uri.EscapeDataString(orderId)}",
            payload: null,
            idempotencyKey: null,
            ct);

        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Klarna order lookup failed ({StatusCode}) for order {OrderId}: {ResponseBody}",
                (int)response.StatusCode,
                orderId,
                TruncateForLog(text));
            return new KlarnaOrderDetails(
                Success: false,
                Status: null,
                Currency: null,
                MerchantReference1: null,
                OrderAmount: null,
                CapturedAmount: null,
                RemainingAuthorizedAmount: null,
                RefundedAmount: null,
                ErrorMessage: $"Klarna order lookup failed ({(int)response.StatusCode}).",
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

        return new KlarnaOrderDetails(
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

    private async Task<HttpResponseMessage> SendAsync(
        KlarnaConfig config,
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

    private static string? MapMethodAliasToCategory(string? methodAlias) => methodAlias?.Trim().ToLowerInvariant() switch
    {
        "klarna-pay-later" => "PAY_LATER",
        "klarna-pay-now" => "PAY_NOW",
        "klarna-pay-in-3" => "PAY_OVER_TIME",
        "klarna-financing" => "PAY_OVER_TIME",
        _ => null
    };

    /// <summary>
    /// Whether Klarna offers this category for the session. Only offered categories may be preselected, and many
    /// markets return a single combined "klarna" one. Without a preselection the hosted page shows everything on offer.
    /// </summary>
    private static bool IsCategoryOffered(JsonElement session, string category) =>
        session.TryGetProperty("payment_method_categories", out var categories) &&
        categories.ValueKind == JsonValueKind.Array &&
        categories.EnumerateArray().Any(c =>
            c.ValueKind == JsonValueKind.Object &&
            c.TryGetProperty("identifier", out var identifier) &&
            string.Equals(identifier.GetString(), category, StringComparison.OrdinalIgnoreCase));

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
                "GBP" => "GB",
                "USD" => "US",
                "SEK" => "SE",
                "NOK" => "NO",
                "DKK" => "DK",
                "CHF" => "CH",
                "PLN" => "PL",
                "CAD" => "CA",
                "AUD" => "AU",
                "NZD" => "NZ",
                "CZK" => "CZ",
                "HUF" => "HU",
                "RON" => "RO",
                "MXN" => "MX",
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
            "CZ" => "cs-CZ",
            "HU" => "hu-HU",
            "RO" => "ro-RO",
            "MX" => "es-MX",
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
        "CZK" => country == "CZ",
        "HUF" => country == "HU",
        "RON" => country == "RO",
        "MXN" => country == "MX",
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

    private static string BuildCallbackUrl(string webhookUrl, string invoiceRef, KlarnaConfig config)
    {
        var url = AppendQueryParam(webhookUrl, "invoice", invoiceRef, encodeValue: true);
        return AppendQueryParam(url, "token", ComputeHmacSha256Hex(invoiceRef, config.BasicAuth), encodeValue: true);
    }

    /// <summary>
    /// Returns the invoice a callback URL was issued for, or null when the URL carries no valid token.
    /// Klarna doesn't sign these callbacks, so the token is what proves where they came from.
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

    private static bool HasPlausibleSignedPayloadTimestamp(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            ReadOnlySpan<string> candidateFields = ["occurred_at", "created_at", "event_time", "timestamp"];
            foreach (var field in candidateFields)
            {
                if (!doc.RootElement.TryGetProperty(field, out var prop))
                {
                    continue;
                }

                string? raw = prop.ValueKind switch
                {
                    JsonValueKind.String => prop.GetString(),
                    JsonValueKind.Number => prop.GetRawText(),
                    _ => null
                };

                if (string.IsNullOrWhiteSpace(raw) || !IsParseableTimestampNotInFarFuture(raw))
                {
                    return false;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsParseableTimestampNotInFarFuture(string rawTimestamp)
    {
        var trimmed = rawTimestamp.Trim();
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds))
        {
            return unixSeconds <= DateTimeOffset.UtcNow.Add(MaxWebhookTimestampFutureSkew).ToUnixTimeSeconds();
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed <= DateTimeOffset.UtcNow.Add(MaxWebhookTimestampFutureSkew);
        }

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

    private sealed record KlarnaConfig(
        string BasicAuth,
        string WebhookSecret,
        bool AutoCapture,
        string BaseUrl);

    private sealed record KlarnaOrderDetails(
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
