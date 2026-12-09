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

namespace Merchello.Core.Payments.Providers.Opayo;

/// <summary>
/// Opayo (Elavon / SagePay) payment provider for UK &amp; Ireland using the Opayo Pi API v1.
/// Supports cards, Apple Pay, PayPal, auth-and-capture instructions, refunds, and HMAC-SHA256 webhook verification.
/// </summary>
public class OpayoPaymentProvider(
    ILogger<OpayoPaymentProvider> logger,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, IDisposable
{
    private const string ProviderAlias = Constants.PaymentProviders.Aliases.Opayo;
    private const string HttpClientName = "Opayo";
    private const string LiveBaseUrl = "https://live.opayo.eu.elavon.com/api/v1/";
    private const string TestBaseUrl = "https://sandbox.opayo.eu.elavon.com/api/v1/";
    private const string SignatureHeader = "X-Opayo-Signature";
    private const string SkipValidationHeader = "X-Merchello-Skip-Validation";

    private readonly Lazy<HttpClient> _fallbackHttpClient = new(() => new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(30)
    });

    private volatile OpayoConfig? _config;
    private int _disposed;

    public bool IsTestMode => Configuration?.IsTestMode ?? true;

    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Opayo (Elavon / SagePay)",
        Icon = "icon-credit-card",
        IconHtml = ProviderBrandLogoCatalog.Opayo,
        Description = "Accept UK and Irish payments via Opayo (Elavon / SagePay) Pi API v1.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## Opayo (Elavon / SagePay) Setup Instructions

            1. Sign in to **MyOpayo** and create Pi API credentials (**Integration Key** & **Integration Password**).
            2. Enter your **Vendor Name** as registered with Opayo.
            3. Configure webhook notifications to `https://your-site.com/umbraco/merchello/webhooks/payments/opayo`.
            4. Uncheck **Test Mode** to switch from `sandbox.opayo.eu.elavon.com` to `live.opayo.eu.elavon.com`.
            """
    };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "opayo",
            DisplayName = "Opayo Card Payment",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Opayo,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Opayo,
            Description = "Pay securely with Visa, Mastercard, or Maestro via Opayo.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = true,
            DefaultSortOrder = 10,
            MethodType = PaymentMethodTypes.Cards,
            SupportedRegions =
            [
                new PaymentMethodRegion { Code = "GB", Name = "United Kingdom" },
                new PaymentMethodRegion { Code = "IE", Name = "Ireland" }
            ]
        },
        new PaymentMethodDefinition
        {
            Alias = "applepay",
            DisplayName = "Apple Pay (Opayo)",
            Icon = "icon-apple",
            IconHtml = ProviderBrandLogoCatalog.ApplePay,
            CheckoutIconHtml = ProviderBrandLogoCatalog.ApplePay,
            Description = "Pay with Apple Pay via Opayo.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 11,
            MethodType = PaymentMethodTypes.ApplePay
        },
        new PaymentMethodDefinition
        {
            Alias = "paypal",
            DisplayName = "PayPal (Opayo)",
            Icon = "icon-paypal",
            IconHtml = ProviderBrandLogoCatalog.PayPal,
            CheckoutIconHtml = ProviderBrandLogoCatalog.PayPal,
            Description = "Pay with PayPal via Opayo.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 12,
            MethodType = PaymentMethodTypes.PayPal
        }
    ];

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new()
            {
                Key = "vendorName",
                Label = "Vendor Name",
                Description = "Your Opayo / SagePay vendor account name",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "yourvendorname"
            },
            new()
            {
                Key = "integrationKey",
                Label = "Integration Key",
                Description = "Your Opayo Pi API Integration Key",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Your Integration Key"
            },
            new()
            {
                Key = "integrationPassword",
                Label = "Integration Password",
                Description = "Your Opayo Pi API Integration Password",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Your Integration Password"
            },
            new()
            {
                Key = "webhookSecret",
                Label = "Webhook Signing Secret",
                Description = "Shared secret for verifying X-Opayo-Signature HMAC-SHA256 webhook signatures (required in Live mode; falls back to Integration Password in Test mode only)",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = false,
                Placeholder = "Your webhook secret"
            }
        ]);
    }

    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        var vendorName = configuration?.GetValue("vendorName")?.Trim();
        var integrationKey = configuration?.GetValue("integrationKey")?.Trim();
        var integrationPassword = configuration?.GetValue("integrationPassword")?.Trim();
        var webhookSecret = configuration?.GetValue("webhookSecret")?.Trim();

        if (string.IsNullOrWhiteSpace(vendorName) ||
            string.IsNullOrWhiteSpace(integrationKey) ||
            string.IsNullOrWhiteSpace(integrationPassword))
        {
            _config = null;
            return;
        }

        var basicAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{integrationKey}:{integrationPassword}"));
        _config = new OpayoConfig(
            VendorName: vendorName,
            BasicAuth: basicAuth,
            WebhookSecret: !string.IsNullOrWhiteSpace(webhookSecret)
                ? webhookSecret
                : (IsTestMode ? integrationPassword : string.Empty),
            BaseUrl: IsTestMode ? TestBaseUrl : LiveBaseUrl);
    }

    public override async Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentSessionResult.Failed("Opayo is not configured. Please enter Vendor Name, Integration Key, and Integration Password.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            return PaymentSessionResult.Failed("Return URL is required for Opayo payments.");
        }

        try
        {
            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                "merchant-session-keys",
                new { vendorName = config.VendorName },
                cancellationToken);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return PaymentSessionResult.Failed($"Opayo session creation failed ({(int)response.StatusCode}).", ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var sessionKey = root.TryGetProperty("merchantSessionKey", out var msk) ? msk.GetString() : null;
            var redirectUrl = root.TryGetProperty("redirectUrl", out var rUrl) ? rUrl.GetString() : null;

            if (string.IsNullOrWhiteSpace(sessionKey))
            {
                return PaymentSessionResult.Failed("Opayo did not return a merchantSessionKey.");
            }

            if (!string.IsNullOrWhiteSpace(redirectUrl))
            {
                return PaymentSessionResult.Redirect(redirectUrl, sessionKey);
            }

            // Opayo Pi merchantSessionKey is used by the client Drop-in / Hosted Fields flow to tokenize card data
            return new PaymentSessionResult
            {
                Success = true,
                IntegrationType = PaymentIntegrationType.HostedFields,
                SessionId = sessionKey,
                ClientToken = sessionKey,
                ProviderAlias = ProviderAlias,
                MethodAlias = request.MethodAlias
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Opayo session for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed(ex.Message);
        }
    }

    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentResult.Failed("Opayo is not configured.");
        }

        var transactionId = request.SessionId;
        if (string.IsNullOrWhiteSpace(transactionId) && request.RedirectParams != null)
        {
            request.RedirectParams.TryGetValue("transactionId", out transactionId);
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentResult.Failed("Opayo transactionId is required.");
        }

        try
        {
            using var response = await SendAsync(
                config,
                HttpMethod.Get,
                $"transactions/{Uri.EscapeDataString(transactionId)}",
                null,
                cancellationToken);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return PaymentResult.Failed($"Opayo transaction lookup failed ({(int)response.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (request.InvoiceId != Guid.Empty)
            {
                var returnedRef = root.TryGetProperty("vendorTxCode", out var vtxEl) ? vtxEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(returnedRef) ||
                    (!string.Equals(returnedRef, request.InvoiceId.ToString("N"), StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(returnedRef, request.InvoiceId.ToString("D"), StringComparison.OrdinalIgnoreCase)))
                {
                    return PaymentResult.Failed("Opayo transaction vendorTxCode is missing or does not match the requested invoice.");
                }
            }

            var status = root.TryGetProperty("status", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            var currency = root.TryGetProperty("currency", out var cur) ? cur.GetString()?.Trim() : null;
            if (!string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                if (string.IsNullOrWhiteSpace(currency) ||
                    !string.Equals(currency, request.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Failed($"Opayo transaction currency ({currency ?? "missing"}) does not match expected currency ({request.CurrencyCode}).");
                }
            }
            currency ??= "GBP";

            long minor = 0;
            var hasGatewayAmount = root.TryGetProperty("amount", out var amtObj) && amtObj.ValueKind == JsonValueKind.Object &&
                                   amtObj.TryGetProperty("totalAmount", out var total) && total.TryGetInt64(out minor);
            var amount = hasGatewayAmount ? currencyService.FromMinorUnits(minor, currency) : 0m;

            return status.ToUpperInvariant() switch
            {
                "OK" when !hasGatewayAmount || amount <= 0m => PaymentResult.Failed("Opayo completed transaction did not report a valid amount."),
                "OK" => PaymentResult.Completed(transactionId, amount),
                "DEFERRED" or "AUTHENTICATED" when !hasGatewayAmount || amount <= 0m => PaymentResult.Failed("Opayo authorized transaction did not report a valid amount."),
                "DEFERRED" or "AUTHENTICATED" => PaymentResult.Authorized(transactionId, amount),
                "3DAUTH" or "PENDING" => PaymentResult.Pending(transactionId, hasGatewayAmount ? amount : (request.Amount ?? 0m)),
                _ => PaymentResult.Failed($"Opayo transaction status: {status}", status)
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error verifying Opayo transaction {TransactionId}", transactionId);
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
            return PaymentCaptureResult.Failure("Opayo is not configured.");
        }

        if (!amount.HasValue || amount.Value <= 0m)
        {
            return PaymentCaptureResult.Failure("Capture amount is required for Opayo.");
        }

        var currency = (currencyCode ?? "GBP").Trim().ToUpperInvariant();
        var minor = currencyService.ToMinorUnits(amount.Value, currency);

        try
        {
            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                $"transactions/{Uri.EscapeDataString(transactionId)}/instructions",
                new { instructionType = "release", amount = minor },
                cancellationToken);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return PaymentCaptureResult.Failure($"Opayo release instruction failed ({(int)response.StatusCode}).");
            }

            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("status", out var statusEl))
                {
                    var captureStatus = statusEl.GetString();
                    if (!string.IsNullOrWhiteSpace(captureStatus) &&
                        !string.Equals(captureStatus, "Ok", StringComparison.OrdinalIgnoreCase))
                    {
                        return PaymentCaptureResult.Failure($"Opayo release instruction was not accepted (status: {captureStatus}).");
                    }
                }
            }

            return PaymentCaptureResult.Successful(transactionId, amount.Value);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error releasing Opayo deferred transaction {TransactionId}", transactionId);
            return PaymentCaptureResult.Failure(ex.Message);
        }
    }

    public override async Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return RefundResult.Failure("Opayo is not configured.");
        }

        var refundAmount = request.Amount ?? request.OriginalAmount ?? 0m;
        if (refundAmount <= 0m)
        {
            return RefundResult.Failure("Refund amount must be greater than zero.");
        }

        var currency = (request.CurrencyCode ?? "GBP").Trim().ToUpperInvariant();
        var minor = currencyService.ToMinorUnits(refundAmount, currency);

        try
        {
            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                "transactions",
                new
                {
                    transactionType = "Refund",
                    referenceTransactionId = request.TransactionId,
                    vendorTxCode = $"REF-{Guid.NewGuid():N}"[..32],
                    amount = minor,
                    description = request.Reason ?? "Merchello refund"
                },
                cancellationToken);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return RefundResult.Failure($"Opayo refund failed ({(int)response.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(body);
            var refundStatus = doc.RootElement.TryGetProperty("status", out var statusEl) ? statusEl.GetString() : null;
            if (!string.Equals(refundStatus, "Ok", StringComparison.OrdinalIgnoreCase))
            {
                return RefundResult.Failure($"Opayo refund was not accepted (status: {refundStatus ?? "unknown"}).");
            }

            var refundId = doc.RootElement.TryGetProperty("transactionId", out var tid) ? tid.GetString() : null;
            return RefundResult.Successful(refundId ?? $"opayo_ref_{Guid.NewGuid():N}", refundAmount);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Opayo transaction {TransactionId}", request.TransactionId);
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
            var txId = root.TryGetProperty("transactionId", out var tid) ? tid.GetString() ?? string.Empty : string.Empty;
            var status = root.TryGetProperty("status", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            var txType = root.TryGetProperty("transactionType", out var tt) ? tt.GetString() ?? string.Empty : string.Empty;
            var currency = root.TryGetProperty("currency", out var c) ? c.GetString() ?? "GBP" : "GBP";
            decimal? amount = null;
            if (root.TryGetProperty("amount", out var a))
            {
                if (a.ValueKind == JsonValueKind.Number && a.TryGetInt64(out var flatMinor))
                {
                    amount = currencyService.FromMinorUnits(flatMinor, currency);
                }
                else if (a.ValueKind == JsonValueKind.Object &&
                         a.TryGetProperty("totalAmount", out var totalAmtEl) &&
                         totalAmtEl.TryGetInt64(out var nestedMinor))
                {
                    amount = currencyService.FromMinorUnits(nestedMinor, currency);
                }
            }
            Guid? invoiceId = root.TryGetProperty("vendorTxCode", out var v) && Guid.TryParse(v.GetString(), out var inv)
                ? inv
                : null;

            var eventType = string.Equals(txType, "Refund", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(status, "Ok", StringComparison.OrdinalIgnoreCase)
                ? WebhookEventType.RefundCompleted
                : status.ToUpperInvariant() switch
                {
                    "OK" => WebhookEventType.PaymentCompleted,
                    "ABORT" or "CANCELLED" => WebhookEventType.PaymentCancelled,
                    "NOTAUTHED" or "REJECTED" or "ERROR" => WebhookEventType.PaymentFailed,
                    _ => WebhookEventType.Unknown
                };

            var originalTxId = root.TryGetProperty("referenceTransactionId", out var rtid) ? rtid.GetString() : null;

            return Task.FromResult(new WebhookProcessingResult
            {
                Success = true,
                EventType = eventType,
                EventId = $"{txId}:{status}",
                TransactionId = txId,
                OriginalTransactionId = eventType == WebhookEventType.RefundCompleted ? originalTxId : null,
                InvoiceId = invoiceId,
                Amount = amount,
                CurrencyCode = currency
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(WebhookProcessingResult.Failure($"Invalid Opayo webhook payload: {ex.Message}"));
        }
    }

    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(
        [
            new WebhookEventTemplate
            {
                EventType = "opayo.transaction.ok",
                DisplayName = "Transaction OK",
                Description = "Opayo payment authorized and settled.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new WebhookEventTemplate
            {
                EventType = "opayo.transaction.rejected",
                DisplayName = "Transaction Rejected",
                Description = "Opayo payment was declined or rejected.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            }
        ]);
    }

    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var currency = (string.IsNullOrWhiteSpace(parameters.Currency) ? "GBP" : parameters.Currency).Trim().ToUpperInvariant();
        var minor = currencyService.ToMinorUnits(parameters.Amount, currency);
        var status = parameters.EventType.Contains("rejected", StringComparison.OrdinalIgnoreCase) ? "Rejected" : "Ok";
        var payload = JsonSerializer.Serialize(new
        {
            transactionId = parameters.TransactionId ?? Guid.NewGuid().ToString("D"),
            transactionType = "Payment",
            status,
            vendorTxCode = (parameters.InvoiceId ?? Guid.NewGuid()).ToString("N"),
            currency,
            amount = minor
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
        OpayoConfig config,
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

    private sealed record OpayoConfig(string VendorName, string BasicAuth, string WebhookSecret, string BaseUrl);
}
