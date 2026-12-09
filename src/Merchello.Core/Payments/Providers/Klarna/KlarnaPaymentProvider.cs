using System.Globalization;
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
/// Standalone direct Klarna Payments API v1 + Order Management API v1 provider
/// (EU, NA, and OC regional endpoints) supporting Pay Now, Pay Later, Pay in 3, and Financing.
/// </summary>
public class KlarnaPaymentProvider(
    ILogger<KlarnaPaymentProvider> logger,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, IDisposable
{
    private const string ProviderAlias = Constants.PaymentProviders.Aliases.Klarna;
    private const string HttpClientName = "Klarna";
    private const string SignatureHeader = "X-Klarna-Signature";
    private const string SkipValidationHeader = "X-Merchello-Skip-Validation";

    private readonly Lazy<HttpClient> _fallbackHttpClient = new(() => new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(30)
    });

    private volatile KlarnaConfig? _config;
    private int _disposed;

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
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## Klarna Payments (Direct) Setup Instructions

            1. Sign in to the [Klarna Merchant Portal](https://portal.klarna.com) and generate **Klarna API Credentials** (`Username` & `Password`).
            2. Choose your regional API endpoint (**EU**, **NA**, or **OC**).
            3. Configure webhook notifications to `https://your-site.com/umbraco/merchello/webhooks/payments/klarna`.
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
                Description = "HMAC-SHA256 secret for X-Klarna-Signature webhook validation (required in Live mode; defaults to API password in Test mode only)",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = false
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

            var payload = new
            {
                acquiring_channel = "ECOMMERCE",
                intent = "buy",
                purchase_country = ResolveCountryFromCurrency(currency),
                purchase_currency = currency,
                locale = "en-GB",
                order_amount = minorAmount,
                order_tax_amount = 0,
                merchant_reference1 = request.InvoiceId.ToString("N"),
                order_lines = new[]
                {
                    new
                    {
                        name = request.Description ?? $"Invoice {request.InvoiceId:N}",
                        quantity = 1,
                        unit_price = minorAmount,
                        tax_rate = 0,
                        total_amount = minorAmount,
                        total_tax_amount = 0
                    }
                },
                merchant_urls = new
                {
                    confirmation = request.ReturnUrl,
                    notification = request.WebhookUrl
                }
            };

            using var response = await SendAsync(config, HttpMethod.Post, "payments/v1/sessions", payload, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return PaymentSessionResult.Failed($"Klarna Payments API error ({(int)response.StatusCode}).", ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var sessionId = root.TryGetProperty("session_id", out var sid) ? sid.GetString() : null;
            var clientToken = root.TryGetProperty("client_token", out var ctEl) ? ctEl.GetString() : null;
            var redirectUrl = root.TryGetProperty("redirect_url", out var rUrl) ? rUrl.GetString() : null;

            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return PaymentSessionResult.Failed("Klarna did not return a session_id.");
            }

            var targetUrl = !string.IsNullOrWhiteSpace(redirectUrl)
                ? redirectUrl
                : $"{request.ReturnUrl}{(request.ReturnUrl.Contains('?') ? '&' : '?')}klarnaSessionId={Uri.EscapeDataString(sessionId)}";

            return new PaymentSessionResult
            {
                Success = true,
                IntegrationType = PaymentIntegrationType.Redirect,
                SessionId = sessionId,
                ClientToken = clientToken,
                RedirectUrl = targetUrl,
                ProviderAlias = ProviderAlias,
                MethodAlias = request.MethodAlias
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Klarna payment session for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed(ex.Message);
        }
    }

    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentResult.Failed("Klarna is not configured.");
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

            try
            {
                var orderPayload = new
                {
                    purchase_country = ResolveCountryFromCurrency(currency),
                    purchase_currency = currency,
                    order_amount = minorAmount,
                    merchant_reference1 = request.InvoiceId.ToString("N"),
                    order_lines = new[]
                    {
                        new
                        {
                            name = $"Invoice {request.InvoiceId:N}",
                            quantity = 1,
                            unit_price = minorAmount,
                            total_amount = minorAmount
                        }
                    }
                };

                using var response = await SendAsync(
                    config,
                    HttpMethod.Post,
                    $"payments/v1/authorizations/{Uri.EscapeDataString(authToken)}/order",
                    orderPayload,
                    cancellationToken);

                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    return PaymentResult.Failed($"Klarna order placement failed ({(int)response.StatusCode}).");
                }

                using var doc = JsonDocument.Parse(text);
                var orderId = doc.RootElement.TryGetProperty("order_id", out var oid) ? oid.GetString() : null;
                var fraudStatus = doc.RootElement.TryGetProperty("fraud_status", out var fs) ? fs.GetString() : null;

                if (string.IsNullOrWhiteSpace(orderId))
                {
                    return PaymentResult.Failed("Klarna did not return an order_id.");
                }

                if (string.Equals(fraudStatus, "REJECTED", StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Failed("Klarna rejected the order.", "fraud_rejected");
                }

                if (string.Equals(fraudStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Pending(orderId, amount);
                }

                if (!string.Equals(fraudStatus, "ACCEPTED", StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Failed($"Unexpected Klarna fraud_status: {fraudStatus ?? "unknown"}.", "fraud_unknown");
                }

                return PaymentResult.Authorized(orderId, amount);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error placing Klarna order for invoice {InvoiceId}", request.InvoiceId);
                return PaymentResult.Failed(ex.Message);
            }
        }

        var existingOrderId = request.SessionId;
        if (string.IsNullOrWhiteSpace(existingOrderId))
        {
            return PaymentResult.Failed("Klarna authorization_token or order_id is required.");
        }

        try
        {
            using var response = await SendAsync(config, HttpMethod.Get, $"ordermanagement/v1/orders/{Uri.EscapeDataString(existingOrderId)}", null, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return PaymentResult.Failed($"Klarna order lookup failed ({(int)response.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (request.InvoiceId != Guid.Empty)
            {
                var returnedRef = root.TryGetProperty("merchant_reference1", out var refEl) ? refEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(returnedRef) ||
                    (!string.Equals(returnedRef, request.InvoiceId.ToString("N"), StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(returnedRef, request.InvoiceId.ToString("D"), StringComparison.OrdinalIgnoreCase)))
                {
                    return PaymentResult.Failed("Klarna order merchant_reference1 is missing or does not match the requested invoice.");
                }
            }

            var status = root.TryGetProperty("status", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            var currency = root.TryGetProperty("purchase_currency", out var cur) ? cur.GetString()?.Trim() : null;
            if (!string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                if (string.IsNullOrWhiteSpace(currency) ||
                    !string.Equals(currency, request.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Failed($"Klarna order currency ({currency ?? "missing"}) does not match expected currency ({request.CurrencyCode}).");
                }
            }
            currency ??= "EUR";

            long orderMinor = 0;
            var hasOrderAmount = root.TryGetProperty("order_amount", out var amt) && amt.TryGetInt64(out orderMinor);
            long capturedMinor = 0;
            var hasCapturedAmount = root.TryGetProperty("captured_amount", out var capAmt) && capAmt.TryGetInt64(out capturedMinor);

            var normalizedStatus = status.ToUpperInvariant();
            var effectiveMinor = normalizedStatus == "PART_CAPTURED"
                ? (hasCapturedAmount ? capturedMinor : 0L)
                : (normalizedStatus == "CAPTURED" && hasCapturedAmount ? capturedMinor : (hasOrderAmount ? orderMinor : 0L));
            var hasEffectiveAmount = normalizedStatus == "PART_CAPTURED"
                ? hasCapturedAmount
                : (hasCapturedAmount || hasOrderAmount);
            var amount = hasEffectiveAmount ? currencyService.FromMinorUnits(effectiveMinor, currency) : 0m;

            return normalizedStatus switch
            {
                "CAPTURED" or "PART_CAPTURED" when !hasEffectiveAmount || amount <= 0m => PaymentResult.Failed("Klarna captured order did not report a valid captured amount."),
                "CAPTURED" or "PART_CAPTURED" => PaymentResult.Completed(existingOrderId, amount),
                "AUTHORIZED" when !hasOrderAmount || orderMinor <= 0L => PaymentResult.Failed("Klarna authorized order did not report a valid amount."),
                "AUTHORIZED" => PaymentResult.Authorized(existingOrderId, currencyService.FromMinorUnits(orderMinor, currency)),
                _ => PaymentResult.Failed($"Klarna order status: {status}", status)
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error fetching Klarna order {OrderId}", existingOrderId);
            return PaymentResult.Failed(ex.Message);
        }
    }

    public override async Task<PaymentCaptureResult> CapturePaymentAsync(
        string transactionId,
        decimal? amount = null,
        string? currencyCode = null,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentCaptureResult.Failure("Klarna is not configured.");
        }

        if (!amount.HasValue || amount.Value <= 0m)
        {
            return PaymentCaptureResult.Failure("Capture amount is required for Klarna.");
        }

        var currency = (currencyCode ?? "EUR").Trim().ToUpperInvariant();
        var minor = currencyService.ToMinorUnits(amount.Value, currency);

        try
        {
            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                $"ordermanagement/v1/orders/{Uri.EscapeDataString(transactionId)}/captures",
                new { captured_amount = minor },
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return PaymentCaptureResult.Failure($"Klarna capture failed ({(int)response.StatusCode}).");
            }

            var captureId = response.Headers.TryGetValues("Capture-Id", out var ids)
                ? ids.FirstOrDefault() ?? transactionId
                : transactionId;
            return PaymentCaptureResult.Successful(captureId, amount.Value);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing Klarna order {OrderId}", transactionId);
            return PaymentCaptureResult.Failure(ex.Message);
        }
    }

    public override async Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return RefundResult.Failure("Klarna is not configured.");
        }

        var refundAmount = request.Amount ?? request.OriginalAmount ?? 0m;
        if (refundAmount <= 0m)
        {
            return RefundResult.Failure("Refund amount must be greater than zero.");
        }

        var currency = (request.CurrencyCode ?? "EUR").Trim().ToUpperInvariant();
        var minor = currencyService.ToMinorUnits(refundAmount, currency);

        try
        {
            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                $"ordermanagement/v1/orders/{Uri.EscapeDataString(request.TransactionId)}/refunds",
                new { refunded_amount = minor, description = request.Reason ?? "Merchello refund" },
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return RefundResult.Failure($"Klarna refund failed ({(int)response.StatusCode}).");
            }

            var refundId = response.Headers.TryGetValues("Refund-Id", out var ids)
                ? ids.FirstOrDefault() ?? $"klarna_ref_{Guid.NewGuid():N}"
                : $"klarna_ref_{Guid.NewGuid():N}";
            return RefundResult.Successful(refundId, refundAmount);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Klarna order {OrderId}", request.TransactionId);
            return RefundResult.Failure(ex.Message);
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

        if (_config is not { } config || string.IsNullOrWhiteSpace(config.WebhookSecret) || string.IsNullOrWhiteSpace(payload))
        {
            return Task.FromResult(false);
        }

        if (!TryGetHeader(headers, SignatureHeader, out var signature))
        {
            return Task.FromResult(false);
        }

        var expected = ComputeHmacSha256Hex(payload, config.WebhookSecret);
        var a = Encoding.UTF8.GetBytes(expected.ToLowerInvariant());
        var b = Encoding.UTF8.GetBytes(signature.Trim().ToLowerInvariant());
        return Task.FromResult(a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b));
    }

    public override Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var orderId = root.TryGetProperty("order_id", out var oid) ? oid.GetString() ?? string.Empty : string.Empty;
            var eventName = root.TryGetProperty("event_type", out var ev) ? ev.GetString() ?? string.Empty : string.Empty;
            var currency = root.TryGetProperty("purchase_currency", out var cur) ? cur.GetString() ?? "EUR" : "EUR";
            decimal? amount = root.TryGetProperty("order_amount", out var amt) && amt.TryGetInt64(out var minor)
                ? currencyService.FromMinorUnits(minor, currency)
                : null;
            Guid? invoiceId = root.TryGetProperty("merchant_reference1", out var invRef) && Guid.TryParse(invRef.GetString(), out var inv)
                ? inv
                : null;

            var eventType = eventName.ToUpperInvariant() switch
            {
                "FRAUD_RISK_ACCEPTED" or "ORDER_CAPTURED" => WebhookEventType.PaymentCompleted,
                "FRAUD_RISK_REJECTED" or "FRAUD_RISK_STOPPED" => WebhookEventType.PaymentFailed,
                "ORDER_REFUNDED" => WebhookEventType.RefundCompleted,
                "ORDER_CANCELLED" => WebhookEventType.PaymentCancelled,
                _ => WebhookEventType.Unknown
            };

            var refundId = root.TryGetProperty("refund_id", out var rid) ? rid.GetString() : null;
            if (eventType == WebhookEventType.RefundCompleted)
            {
                if (root.TryGetProperty("refunded_amount", out var refAmtEl) && refAmtEl.TryGetInt64(out var refMinor))
                {
                    amount = currencyService.FromMinorUnits(refMinor, currency);
                }
                else if (root.TryGetProperty("refund", out var refObj) &&
                         refObj.ValueKind == JsonValueKind.Object &&
                         refObj.TryGetProperty("refunded_amount", out var nestedRefEl) &&
                         nestedRefEl.TryGetInt64(out var nestedRefMinor))
                {
                    amount = currencyService.FromMinorUnits(nestedRefMinor, currency);
                }
            }

            var eventId = !string.IsNullOrWhiteSpace(refundId)
                ? $"{orderId}:{eventName}:{refundId}"
                : $"{orderId}:{eventName}";

            return Task.FromResult(new WebhookProcessingResult
            {
                Success = true,
                EventType = eventType,
                EventId = eventId,
                TransactionId = eventType == WebhookEventType.RefundCompleted && !string.IsNullOrWhiteSpace(refundId)
                    ? refundId
                    : orderId,
                OriginalTransactionId = eventType == WebhookEventType.RefundCompleted ? orderId : null,
                InvoiceId = invoiceId,
                Amount = amount,
                CurrencyCode = currency
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(WebhookProcessingResult.Failure($"Invalid Klarna webhook payload: {ex.Message}"));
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
                Description = "Klarna accepted the order.",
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
            }
        ]);
    }

    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var currency = (string.IsNullOrWhiteSpace(parameters.Currency) ? "EUR" : parameters.Currency).Trim().ToUpperInvariant();
        var minor = currencyService.ToMinorUnits(parameters.Amount, currency);
        var payload = JsonSerializer.Serialize(new
        {
            order_id = parameters.TransactionId ?? Guid.NewGuid().ToString("D"),
            event_type = string.IsNullOrWhiteSpace(parameters.EventType) ? "FRAUD_RISK_ACCEPTED" : parameters.EventType,
            merchant_reference1 = (parameters.InvoiceId ?? Guid.NewGuid()).ToString("N"),
            purchase_currency = currency,
            order_amount = minor
        });

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_config is { } config)
        {
            headers[SignatureHeader] = ComputeHmacSha256Hex(payload, config.WebhookSecret);
        }

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
    }

    public static string ComputeHmacSha256Hex(string payload, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private async Task<HttpResponseMessage> SendAsync(
        KlarnaConfig config,
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken ct)
    {
        var client = httpClientFactory?.CreateClient(HttpClientName) ?? _fallbackHttpClient.Value;
        var request = new HttpRequestMessage(method, new Uri(new Uri(config.BaseUrl), relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", config.BasicAuth);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (payload != null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request, ct);
    }

    private static string ResolveCountryFromCurrency(string currency) => currency switch
    {
        "GBP" => "GB",
        "USD" => "US",
        "SEK" => "SE",
        "NOK" => "NO",
        "DKK" => "DK",
        "AUD" => "AU",
        "NZD" => "NZ",
        _ => "DE"
    };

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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _fallbackHttpClient.IsValueCreated)
        {
            _fallbackHttpClient.Value.Dispose();
        }
    }

    private sealed record KlarnaConfig(string BasicAuth, string WebhookSecret, string BaseUrl);
}
