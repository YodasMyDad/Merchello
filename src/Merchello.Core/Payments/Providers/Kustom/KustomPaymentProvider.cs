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

namespace Merchello.Core.Payments.Providers.Kustom;

/// <summary>
/// Kustom (formerly Klarna Checkout) payment provider using the Kustom Checkout API v3
/// and Order Management API v1 across EU and NA regions.
/// </summary>
public class KustomPaymentProvider(
    ILogger<KustomPaymentProvider> logger,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, IDisposable
{
    private const string ProviderAlias = Constants.PaymentProviders.Aliases.Kustom;
    private const string HttpClientName = "Kustom";
    private const string SignatureHeader = "X-Kustom-Signature";
    private const string SkipValidationHeader = "X-Merchello-Skip-Validation";

    private readonly Lazy<HttpClient> _fallbackHttpClient = new(() => new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(30)
    });

    private volatile KustomConfig? _config;
    private int _disposed;

    public bool IsTestMode => Configuration?.IsTestMode ?? true;

    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Kustom (Klarna Checkout)",
        Icon = "icon-wallet",
        IconHtml = ProviderBrandLogoCatalog.Kustom,
        Description = "Accept Nordic and European payments via Kustom Checkout (formerly Klarna Checkout) — Pay Now, Pay Later, and Slice It.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## Kustom (formerly Klarna Checkout) Setup Instructions

            1. Sign in to the **Kustom Merchant Portal** and generate API credentials (**API Username** & **API Password**).
            2. Select your API **Region** (`EU` or `NA`) and enter your store **Terms URL**.
            3. Configure push/notification webhooks to `https://your-site.com/umbraco/merchello/webhooks/payments/kustom`.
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
            DefaultSortOrder = 10
        },
        new PaymentMethodDefinition
        {
            Alias = "pay-now",
            DisplayName = "Kustom Pay Now",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Kustom,
            Description = "Pay immediately via Kustom.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 11
        },
        new PaymentMethodDefinition
        {
            Alias = "pay-later",
            DisplayName = "Kustom Pay Later",
            Icon = "icon-wallet",
            IconHtml = ProviderBrandLogoCatalog.Kustom,
            Description = "Buy now, pay later with Kustom.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 12,
            MethodType = PaymentMethodTypes.BuyNowPayLater
        },
        new PaymentMethodDefinition
        {
            Alias = "slice-it",
            DisplayName = "Kustom Slice It",
            Icon = "icon-wallet",
            IconHtml = ProviderBrandLogoCatalog.Kustom,
            Description = "Split payments over time with Kustom Slice It.",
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
                Key = "region",
                Label = "API Region",
                Description = "Kustom regional API cluster (EU or NA)",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "EU",
                Options =
                [
                    new SelectOption { Value = "EU", Label = "Europe (EU)" },
                    new SelectOption { Value = "NA", Label = "North America (NA)" }
                ]
            },
            new()
            {
                Key = "webhookSecret",
                Label = "Webhook Signing Secret",
                Description = "HMAC-SHA256 secret used to verify X-Kustom-Signature callbacks (required in Live mode; defaults to API password in Test mode only)",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = false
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
        var region = configuration?.GetValue("region")?.Trim().ToUpperInvariant() ?? "EU";
        var webhookSecret = configuration?.GetValue("webhookSecret")?.Trim();
        var termsUrl = configuration?.GetValue("termsUrl")?.Trim();

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            _config = null;
            return;
        }

        var basicAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        var baseUrl = (IsTestMode, region) switch
        {
            (true, "NA") => "https://api-na.playground.kustom.co/",
            (false, "NA") => "https://api-na.kustom.co/",
            (true, _) => "https://api.playground.kustom.co/",
            _ => "https://api.kustom.co/"
        };

        _config = new KustomConfig(
            BasicAuth: basicAuth,
            WebhookSecret: !string.IsNullOrWhiteSpace(webhookSecret)
                ? webhookSecret
                : (IsTestMode ? password : string.Empty),
            TermsUrl: termsUrl,
            BaseUrl: baseUrl);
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
            var country = ResolveCountryFromCurrency(currency);

            var payload = new
            {
                purchase_country = country,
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
                    terms = string.IsNullOrWhiteSpace(config.TermsUrl) ? request.ReturnUrl : config.TermsUrl,
                    checkout = request.ReturnUrl,
                    confirmation = request.ReturnUrl,
                    push = string.IsNullOrWhiteSpace(request.WebhookUrl) ? request.ReturnUrl : request.WebhookUrl
                }
            };

            using var response = await SendAsync(config, HttpMethod.Post, "checkout/v3/orders", payload, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return PaymentSessionResult.Failed($"Kustom Checkout API error ({(int)response.StatusCode}).", ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var orderId = root.TryGetProperty("order_id", out var oid) ? oid.GetString() : null;
            var redirectUrl = root.TryGetProperty("redirect_url", out var rUrl) ? rUrl.GetString() : null;

            if (string.IsNullOrWhiteSpace(orderId))
            {
                return PaymentSessionResult.Failed("Kustom did not return an order_id.");
            }

            var targetUrl = !string.IsNullOrWhiteSpace(redirectUrl)
                ? redirectUrl
                : $"{request.ReturnUrl}{(request.ReturnUrl.Contains('?') ? '&' : '?')}kustomOrderId={Uri.EscapeDataString(orderId)}";

            return PaymentSessionResult.Redirect(targetUrl, orderId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Kustom Checkout order for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed(ex.Message);
        }
    }

    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentResult.Failed("Kustom is not configured.");
        }

        var orderId = request.SessionId;
        if (string.IsNullOrWhiteSpace(orderId) && request.RedirectParams != null)
        {
            request.RedirectParams.TryGetValue("kustomOrderId", out orderId);
            orderId ??= request.RedirectParams.GetValueOrDefault("order_id");
        }

        if (string.IsNullOrWhiteSpace(orderId))
        {
            return PaymentResult.Failed("Kustom order_id is required.");
        }

        try
        {
            using var response = await SendAsync(config, HttpMethod.Get, $"ordermanagement/v1/orders/{Uri.EscapeDataString(orderId)}", null, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return PaymentResult.Failed($"Kustom order lookup failed ({(int)response.StatusCode}).");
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
                    return PaymentResult.Failed("Kustom order merchant_reference1 is missing or does not match the requested invoice.");
                }
            }

            var status = root.TryGetProperty("status", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            var currency = root.TryGetProperty("purchase_currency", out var cur) ? cur.GetString()?.Trim() : null;
            if (!string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                if (string.IsNullOrWhiteSpace(currency) ||
                    !string.Equals(currency, request.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Failed($"Kustom order currency ({currency ?? "missing"}) does not match expected currency ({request.CurrencyCode}).");
                }
            }
            currency ??= "SEK";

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
                "CAPTURED" or "PART_CAPTURED" when !hasEffectiveAmount || amount <= 0m => PaymentResult.Failed("Kustom captured order did not report a valid captured amount."),
                "CAPTURED" or "PART_CAPTURED" => PaymentResult.Completed(orderId, amount),
                "AUTHORIZED" when !hasOrderAmount || orderMinor <= 0L => PaymentResult.Failed("Kustom authorized order did not report a valid amount."),
                "AUTHORIZED" => PaymentResult.Authorized(orderId, currencyService.FromMinorUnits(orderMinor, currency)),
                _ => PaymentResult.Failed($"Kustom order status: {status}", status)
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error checking Kustom order {OrderId}", orderId);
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
            return PaymentCaptureResult.Failure("Kustom is not configured.");
        }

        if (!amount.HasValue || amount.Value <= 0m)
        {
            return PaymentCaptureResult.Failure("Capture amount is required for Kustom.");
        }

        var currency = (currencyCode ?? "SEK").Trim().ToUpperInvariant();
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
                return PaymentCaptureResult.Failure($"Kustom capture failed ({(int)response.StatusCode}).");
            }

            var captureId = response.Headers.TryGetValues("Capture-Id", out var ids)
                ? ids.FirstOrDefault() ?? transactionId
                : transactionId;
            return PaymentCaptureResult.Successful(captureId, amount.Value);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing Kustom order {OrderId}", transactionId);
            return PaymentCaptureResult.Failure(ex.Message);
        }
    }

    public override async Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return RefundResult.Failure("Kustom is not configured.");
        }

        var refundAmount = request.Amount ?? request.OriginalAmount ?? 0m;
        if (refundAmount <= 0m)
        {
            return RefundResult.Failure("Refund amount must be greater than zero.");
        }

        var currency = (request.CurrencyCode ?? "SEK").Trim().ToUpperInvariant();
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
                return RefundResult.Failure($"Kustom refund failed ({(int)response.StatusCode}).");
            }

            var refundId = response.Headers.TryGetValues("Refund-Id", out var ids)
                ? ids.FirstOrDefault() ?? $"kustom_ref_{Guid.NewGuid():N}"
                : $"kustom_ref_{Guid.NewGuid():N}";
            return RefundResult.Successful(refundId, refundAmount);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Kustom order {OrderId}", request.TransactionId);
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
            var currency = root.TryGetProperty("purchase_currency", out var cur) ? cur.GetString() ?? "SEK" : "SEK";
            decimal? amount = root.TryGetProperty("order_amount", out var amt) && amt.TryGetInt64(out var minor)
                ? currencyService.FromMinorUnits(minor, currency)
                : null;
            Guid? invoiceId = root.TryGetProperty("merchant_reference1", out var invRef) && Guid.TryParse(invRef.GetString(), out var inv)
                ? inv
                : null;

            var eventType = eventName.ToUpperInvariant() switch
            {
                "ORDER_CAPTURED" or "CHECKOUT_COMPLETE" => WebhookEventType.PaymentCompleted,
                "ORDER_AUTHORIZED" => WebhookEventType.PaymentCompleted,
                "ORDER_REFUNDED" => WebhookEventType.RefundCompleted,
                "ORDER_CANCELLED" => WebhookEventType.PaymentCancelled,
                "FRAUD_RISK_REJECTED" => WebhookEventType.PaymentFailed,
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
                CurrencyCode = currency,
                IsAuthorizedOnly = string.Equals(eventName, "ORDER_AUTHORIZED", StringComparison.OrdinalIgnoreCase)
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(WebhookProcessingResult.Failure($"Invalid Kustom webhook payload: {ex.Message}"));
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
                Description = "Kustom Checkout order completed.",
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
        var payload = JsonSerializer.Serialize(new
        {
            order_id = parameters.TransactionId ?? Guid.NewGuid().ToString("D"),
            event_type = string.IsNullOrWhiteSpace(parameters.EventType) ? "CHECKOUT_COMPLETE" : parameters.EventType,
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
        KustomConfig config,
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
        "SEK" => "SE",
        "NOK" => "NO",
        "DKK" => "DK",
        "GBP" => "GB",
        "USD" => "US",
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

    private sealed record KustomConfig(string BasicAuth, string WebhookSecret, string? TermsUrl, string BaseUrl);
}
