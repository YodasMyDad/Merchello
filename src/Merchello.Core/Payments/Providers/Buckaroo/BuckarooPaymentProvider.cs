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

namespace Merchello.Core.Payments.Providers.Buckaroo;

/// <summary>
/// Buckaroo payment provider (Netherlands &amp; Belgium) using the Buckaroo JSON REST API.
/// Supports iDEAL, Bancontact, SEPA Direct Debit, AfterPay/Riverty, and Credit Cards
/// with HMAC-SHA256 request signing and constant-time push webhook validation.
/// </summary>
public class BuckarooPaymentProvider(
    ILogger<BuckarooPaymentProvider> logger,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, IDisposable
{
    private const string ProviderAlias = Constants.PaymentProviders.Aliases.Buckaroo;
    private const string HttpClientName = "Buckaroo";
    private const string LiveBaseUrl = "https://checkout.buckaroo.nl/json/";
    private const string TestBaseUrl = "https://testcheckout.buckaroo.nl/json/";
    private const string SignatureHeader = "X-Buckaroo-Signature";
    private const string SkipValidationHeader = "X-Merchello-Skip-Validation";

    private readonly Lazy<HttpClient> _fallbackHttpClient = new(() => new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(30)
    });

    private volatile BuckarooConfig? _config;
    private int _disposed;

    public bool IsTestMode => Configuration?.IsTestMode ?? true;

    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Buckaroo",
        Icon = "icon-credit-card",
        IconHtml = ProviderBrandLogoCatalog.Buckaroo,
        Description = "Accept Dutch, Belgian, and European payments via Buckaroo (iDEAL, Bancontact, SEPA Direct Debit, Riverty/AfterPay, and Cards).",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## Buckaroo Setup Instructions

            1. Sign in to the [Buckaroo Plaza](https://plaza.buckaroo.nl) portal.
            2. Navigate to **Configuration → Websites** and copy your **Website Key**.
            3. Navigate to **Configuration → Security → Secret Key** and copy your **Secret Key**.
            4. Configure your push URL to `https://your-site.com/umbraco/merchello/webhooks/payments/buckaroo` (or `/umbraco/merchello/webhooks/payments/buckaroo/{storeKey}` for multi-store).
            5. Uncheck **Test Mode** when ready for live transactions.
            """
    };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "buckaroo",
            DisplayName = "Buckaroo",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Buckaroo,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Buckaroo,
            Description = "Pay securely via Buckaroo Checkout.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = true,
            DefaultSortOrder = 10
        },
        new PaymentMethodDefinition
        {
            Alias = "ideal",
            DisplayName = "iDEAL",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.Ideal,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Ideal,
            Description = "Pay directly with your Dutch bank via iDEAL (Buckaroo).",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 11,
            SupportedRegions = [new PaymentMethodRegion { Code = "NL", Name = "Netherlands" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "bancontact",
            DisplayName = "Bancontact",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Bancontact,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Bancontact,
            Description = "Pay with Bancontact via Buckaroo.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 12,
            SupportedRegions = [new PaymentMethodRegion { Code = "BE", Name = "Belgium" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "sepadirectdebit",
            DisplayName = "SEPA Direct Debit",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.Sepa,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Sepa,
            Description = "Pay via SEPA Direct Debit (Buckaroo).",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 13
        },
        new PaymentMethodDefinition
        {
            Alias = "afterpay",
            DisplayName = "Riverty / AfterPay",
            Icon = "icon-wallet",
            IconHtml = ProviderBrandLogoCatalog.Buckaroo,
            Description = "Buy now, pay later with Riverty / AfterPay via Buckaroo.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 14,
            MethodType = PaymentMethodTypes.BuyNowPayLater,
            SupportedRegions =
            [
                new PaymentMethodRegion { Code = "NL", Name = "Netherlands" },
                new PaymentMethodRegion { Code = "BE", Name = "Belgium" },
                new PaymentMethodRegion { Code = "DE", Name = "Germany" }
            ]
        },
        new PaymentMethodDefinition
        {
            Alias = "creditcard",
            DisplayName = "Credit/Debit Card (Buckaroo)",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Buckaroo,
            Description = "Pay with Visa or Mastercard via Buckaroo.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 15,
            MethodType = PaymentMethodTypes.Cards
        }
    ];

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new()
            {
                Key = "websiteKey",
                Label = "Website Key",
                Description = "Buckaroo Website Key from Buckaroo Plaza (Configuration → Websites)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "Your Buckaroo website key"
            },
            new()
            {
                Key = "secretKey",
                Label = "Secret Key",
                Description = "Buckaroo Secret Key used for HMAC-SHA256 request authentication and push webhook signatures",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Your Buckaroo secret key"
            },
            new()
            {
                Key = "culture",
                Label = "Culture",
                Description = "Default Buckaroo checkout culture (e.g., nl-NL, nl-BE, en-US)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "nl-NL",
                Placeholder = "nl-NL"
            }
        ]);
    }

    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        var websiteKey = configuration?.GetValue("websiteKey")?.Trim();
        var secretKey = configuration?.GetValue("secretKey")?.Trim();
        var culture = configuration?.GetValue("culture")?.Trim();

        if (string.IsNullOrWhiteSpace(websiteKey) || string.IsNullOrWhiteSpace(secretKey))
        {
            _config = null;
            return;
        }

        _config = new BuckarooConfig(
            WebsiteKey: websiteKey,
            SecretKey: secretKey,
            Culture: string.IsNullOrWhiteSpace(culture) ? "nl-NL" : culture,
            BaseUrl: IsTestMode ? TestBaseUrl : LiveBaseUrl);
    }

    public override async Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentSessionResult.Failed("Buckaroo is not configured. Please add your Website Key and Secret Key.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            return PaymentSessionResult.Failed("Return URL is required for Buckaroo payments.");
        }

        try
        {
            var currency = request.Currency.Trim().ToUpperInvariant();
            var amount = currencyService.Round(request.Amount, currency);
            var serviceName = MapServiceName(request.MethodAlias);

            var payload = new Dictionary<string, object?>
            {
                ["Currency"] = currency,
                ["AmountDebit"] = amount,
                ["Invoice"] = request.InvoiceId.ToString("N"),
                ["Description"] = request.Description ?? $"Invoice {request.InvoiceId:N}",
                ["ReturnURL"] = request.ReturnUrl,
                ["ReturnURLCancel"] = string.IsNullOrWhiteSpace(request.CancelUrl) ? request.ReturnUrl : request.CancelUrl,
                ["PushURL"] = request.WebhookUrl,
                ["ContinueOnIncomplete"] = 1
            };

            if (!string.IsNullOrWhiteSpace(serviceName))
            {
                payload["Services"] = new
                {
                    ServiceList = new[]
                    {
                        new { Name = serviceName, Action = "Pay" }
                    }
                };
            }

            using var response = await SendSignedJsonAsync(config, HttpMethod.Post, "Transaction", payload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return PaymentSessionResult.Failed($"Buckaroo API error ({(int)response.StatusCode}).", ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var transactionKey = root.TryGetProperty("Key", out var keyEl) ? keyEl.GetString() : null;
            string? redirectUrl = null;
            if (root.TryGetProperty("RequiredAction", out var actionEl) &&
                actionEl.ValueKind == JsonValueKind.Object &&
                actionEl.TryGetProperty("RedirectURL", out var urlEl))
            {
                redirectUrl = urlEl.GetString();
            }

            if (string.IsNullOrWhiteSpace(redirectUrl))
            {
                return PaymentSessionResult.Failed("Buckaroo did not return a RedirectURL.");
            }

            return PaymentSessionResult.Redirect(redirectUrl, transactionKey ?? request.InvoiceId.ToString("N"));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Buckaroo payment session for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed(ex.Message);
        }
    }

    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentResult.Failed("Buckaroo is not configured.");
        }

        var transactionKey = request.SessionId;
        if (string.IsNullOrWhiteSpace(transactionKey) && request.RedirectParams != null)
        {
            request.RedirectParams.TryGetValue("brq_transactions", out transactionKey);
            transactionKey ??= request.RedirectParams.GetValueOrDefault("transactionKey");
        }

        if (string.IsNullOrWhiteSpace(transactionKey))
        {
            return PaymentResult.Failed("Buckaroo transaction key is required.");
        }

        try
        {
            using var response = await SendSignedJsonAsync(
                config,
                HttpMethod.Get,
                $"Transaction/Status/{Uri.EscapeDataString(transactionKey)}",
                payload: null,
                cancellationToken);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return PaymentResult.Failed($"Buckaroo status check failed ({(int)response.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (request.InvoiceId != Guid.Empty)
            {
                var returnedInv = root.TryGetProperty("Invoice", out var invEl) ? invEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(returnedInv) ||
                    (!string.Equals(returnedInv, request.InvoiceId.ToString("N"), StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(returnedInv, request.InvoiceId.ToString("D"), StringComparison.OrdinalIgnoreCase)))
                {
                    return PaymentResult.Failed("Buckaroo transaction invoice reference is missing or does not match the requested invoice.");
                }
            }

            if (!string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                var returnedCurrency = root.TryGetProperty("Currency", out var curEl) ? curEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(returnedCurrency) ||
                    !string.Equals(returnedCurrency, request.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Failed($"Buckaroo transaction currency ({returnedCurrency ?? "missing"}) does not match expected currency ({request.CurrencyCode}).");
                }
            }

            var statusCode = root.TryGetProperty("Status", out var st) &&
                             st.TryGetProperty("Code", out var codeEl) &&
                             codeEl.TryGetProperty("Code", out var numEl)
                ? numEl.GetInt32()
                : 0;
            decimal gatewayAmount = 0m;
            var hasGatewayAmount = root.TryGetProperty("AmountDebit", out var amtEl) && amtEl.TryGetDecimal(out gatewayAmount);
            var amount = hasGatewayAmount ? gatewayAmount : 0m;

            return statusCode switch
            {
                190 when !hasGatewayAmount || amount <= 0m => PaymentResult.Failed("Buckaroo completed transaction did not report a valid amount."),
                190 => PaymentResult.Completed(transactionKey, amount),
                790 or 791 or 792 or 793 => PaymentResult.Pending(transactionKey, hasGatewayAmount ? amount : (request.Amount ?? 0m)),
                _ => PaymentResult.Failed($"Buckaroo payment not completed (status code {statusCode}).", statusCode.ToString(CultureInfo.InvariantCulture))
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error checking Buckaroo transaction {TransactionKey}", transactionKey);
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
            return PaymentCaptureResult.Failure("Buckaroo is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentCaptureResult.Failure("Transaction ID is required.");
        }

        var currency = (currencyCode ?? "EUR").Trim().ToUpperInvariant();
        var captureAmount = currencyService.Round(amount ?? 0m, currency);
        var payload = new Dictionary<string, object?>
        {
            ["Currency"] = currency,
            ["OriginalTransactionKey"] = transactionId,
            ["AmountDebit"] = captureAmount,
            ["Services"] = new
            {
                ServiceList = new[]
                {
                    new { Name = "creditcard", Action = "Capture" }
                }
            }
        };

        try
        {
            using var response = await SendSignedJsonAsync(config, HttpMethod.Post, "Transaction", payload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return PaymentCaptureResult.Failure($"Buckaroo capture failed ({(int)response.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(body);
            var captureStatusCode = ExtractStatusCode(doc.RootElement);
            if (captureStatusCode != 190)
            {
                return PaymentCaptureResult.Failure($"Buckaroo capture was not accepted (status code {captureStatusCode}).");
            }

            var key = doc.RootElement.TryGetProperty("Key", out var k) ? k.GetString() ?? transactionId : transactionId;
            return PaymentCaptureResult.Successful(key, captureAmount);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing Buckaroo transaction {TransactionId}", transactionId);
            return PaymentCaptureResult.Failure(ex.Message);
        }
    }

    public override async Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return RefundResult.Failure("Buckaroo is not configured.");
        }

        var refundAmount = request.Amount ?? request.OriginalAmount ?? 0m;
        if (refundAmount <= 0m)
        {
            return RefundResult.Failure("Refund amount must be greater than zero.");
        }

        var currency = (request.CurrencyCode ?? "EUR").Trim().ToUpperInvariant();
        var payload = new Dictionary<string, object?>
        {
            ["Currency"] = currency,
            ["AmountCredit"] = currencyService.Round(refundAmount, currency),
            ["OriginalTransactionKey"] = request.TransactionId,
            ["Description"] = request.Reason ?? "Merchello refund"
        };

        try
        {
            using var response = await SendSignedJsonAsync(config, HttpMethod.Post, "Transaction", payload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return RefundResult.Failure($"Buckaroo refund failed ({(int)response.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(body);
            var refundStatusCode = ExtractStatusCode(doc.RootElement);
            if (refundStatusCode != 190)
            {
                return RefundResult.Failure($"Buckaroo refund was not accepted (status code {refundStatusCode}).");
            }

            var refundKey = doc.RootElement.TryGetProperty("Key", out var k) ? k.GetString() : null;
            return RefundResult.Successful(refundKey ?? $"buckaroo_ref_{Guid.NewGuid():N}", refundAmount);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Buckaroo transaction {TransactionId}", request.TransactionId);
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

        if (_config is not { } config || string.IsNullOrWhiteSpace(payload))
        {
            return Task.FromResult(false);
        }

        // 1. Native Buckaroo Plaza JSON push Authorization header:
        //    "hmac {websiteKey}:{base64(HMAC-SHA256(websiteKey + httpMethod + encodedUri + timestamp + nonce + base64(MD5(body))))}:{nonce}:{timestamp}"
        if (TryGetHeader(headers, "Authorization", out var authHeader) &&
            authHeader.Trim().StartsWith("hmac ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader.Trim()[5..].Trim();
            var parts = token.Split(':');
            if (parts.Length == 4 &&
                string.Equals(parts[0], config.WebsiteKey, StringComparison.OrdinalIgnoreCase))
            {
                var providedBase64 = parts[1];
                var nonce = parts[2];
                var timestamp = parts[3];

                var timestampValid = !string.IsNullOrWhiteSpace(nonce) &&
                                     long.TryParse(timestamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds) &&
                                     Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unixSeconds) <= 300;

                var contentHash = Convert.ToBase64String(MD5.HashData(Encoding.UTF8.GetBytes(payload)));
                var requestUri = TryGetHeader(headers, "X-Merchello-Internal-Request-Uri", out var serverUri)
                    ? serverUri.Trim()
                    : (TryGetHeader(headers, "Host", out var host)
                        ? $"{host.Trim()}/umbraco/merchello/webhooks/payments/{ProviderAlias}"
                        : string.Empty);

                if (timestampValid && !string.IsNullOrWhiteSpace(requestUri))
                {
                    var strippedUri = requestUri.Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
                        .Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase);
                    var encodedUri = Uri.EscapeDataString(strippedUri).ToLowerInvariant();
                    var rawData = $"{config.WebsiteKey}POST{encodedUri}{timestamp}{nonce}{contentHash}";
                    using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(config.SecretKey));
                    var expectedBase64 = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawData)));
                    if (FixedTimeEqualsExact(expectedBase64, providedBase64))
                    {
                        return Task.FromResult(true);
                    }
                }
            }
        }

        // 2. Explicit hex HMAC-SHA256 signature header (proxy / webhook test simulations)
        if (!TryGetHeader(headers, SignatureHeader, out var signature) &&
            !TryGetHeader(headers, "Authorization", out signature))
        {
            return Task.FromResult(false);
        }

        var provided = signature.Trim();
        if (provided.StartsWith("hmac ", StringComparison.OrdinalIgnoreCase))
        {
            provided = provided[5..].Trim();
        }

        var expected = ComputeHmacSha256Hex(payload, config.SecretKey);
        return Task.FromResult(FixedTimeEqualsAscii(expected, provided));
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
            var txNode = root.TryGetProperty("Transaction", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;

            var txKey = txNode.TryGetProperty("Key", out var keyEl) ? keyEl.GetString() ?? string.Empty : string.Empty;
            var statusCode = txNode.TryGetProperty("Status", out var statusEl) &&
                             statusEl.TryGetProperty("Code", out var codeObj) &&
                             codeObj.TryGetProperty("Code", out var numEl)
                ? numEl.GetInt32()
                : 0;
            var isRefund = txNode.TryGetProperty("AmountCredit", out var creditEl) && creditEl.TryGetDecimal(out var credit) && credit > 0m;
            var amount = isRefund
                ? creditEl.GetDecimal()
                : txNode.TryGetProperty("AmountDebit", out var debitEl) && debitEl.TryGetDecimal(out var debit) ? debit : (decimal?)null;
            var currency = txNode.TryGetProperty("Currency", out var curEl) ? curEl.GetString() : null;
            Guid? invoiceId = txNode.TryGetProperty("Invoice", out var invEl) && Guid.TryParse(invEl.GetString(), out var parsedId)
                ? parsedId
                : null;

            var eventType = isRefund && statusCode == 190
                ? WebhookEventType.RefundCompleted
                : statusCode switch
                {
                    190 => WebhookEventType.PaymentCompleted,
                    890 or 891 => WebhookEventType.PaymentCancelled,
                    490 or 491 or 492 or 690 => WebhookEventType.PaymentFailed,
                    _ => WebhookEventType.Unknown
                };

            string? originalTxKey = null;
            if (isRefund)
            {
                if (txNode.TryGetProperty("OriginalTransactionKey", out var origEl))
                {
                    originalTxKey = origEl.GetString();
                }
                else if (txNode.TryGetProperty("RelatedTransactions", out var relEl) &&
                         relEl.ValueKind == JsonValueKind.Array &&
                         relEl.GetArrayLength() > 0 &&
                         relEl[0].TryGetProperty("RelatedTransactionKey", out var rkEl))
                {
                    originalTxKey = rkEl.GetString();
                }
            }

            return Task.FromResult(new WebhookProcessingResult
            {
                Success = true,
                EventType = eventType,
                EventId = $"{txKey}:{statusCode}",
                TransactionId = txKey,
                OriginalTransactionId = originalTxKey,
                InvoiceId = invoiceId,
                Amount = amount,
                CurrencyCode = currency
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(WebhookProcessingResult.Failure($"Invalid Buckaroo webhook payload: {ex.Message}"));
        }
    }

    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(
        [
            new WebhookEventTemplate
            {
                EventType = "buckaroo.transaction.190",
                DisplayName = "Transaction Succeeded (190)",
                Description = "Buckaroo transaction completed successfully.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new WebhookEventTemplate
            {
                EventType = "buckaroo.transaction.490",
                DisplayName = "Transaction Failed (490)",
                Description = "Buckaroo transaction failed.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            }
        ]);
    }

    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var statusCode = parameters.EventType.EndsWith("490", StringComparison.Ordinal) ? 490 : 190;
        var payload = JsonSerializer.Serialize(new
        {
            Transaction = new
            {
                Key = parameters.TransactionId ?? $"BRQ{Guid.NewGuid():N}",
                Invoice = (parameters.InvoiceId ?? Guid.NewGuid()).ToString("N"),
                Currency = string.IsNullOrWhiteSpace(parameters.Currency) ? "EUR" : parameters.Currency,
                AmountDebit = parameters.Amount,
                Status = new { Code = new { Code = statusCode } }
            }
        });

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_config is { } config)
        {
            headers[SignatureHeader] = ComputeHmacSha256Hex(payload, config.SecretKey);
        }

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
    }

    public static string ComputeHmacSha256Hex(string payload, string secretKey)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secretKey));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private async Task<HttpResponseMessage> SendSignedJsonAsync(
        BuckarooConfig config,
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken ct)
    {
        var client = httpClientFactory?.CreateClient(HttpClientName) ?? _fallbackHttpClient.Value;
        var fullUri = new Uri(new Uri(config.BaseUrl), relativePath);
        var json = payload != null ? JsonSerializer.Serialize(payload) : string.Empty;

        var request = new HttpRequestMessage(method, fullUri);
        if (payload != null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Guid.NewGuid().ToString("N");
        var encodedUri = Uri.EscapeDataString($"{fullUri.Host}{fullUri.PathAndQuery}").ToLowerInvariant();
        var contentHash = string.IsNullOrEmpty(json)
            ? string.Empty
            : Convert.ToBase64String(MD5.HashData(Encoding.UTF8.GetBytes(json)));

        var rawData = $"{config.WebsiteKey}{method.Method.ToUpperInvariant()}{encodedUri}{timestamp}{nonce}{contentHash}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(config.SecretKey));
        var signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawData)));

        request.Headers.Authorization = new AuthenticationHeaderValue(
            "hmac",
            $"{config.WebsiteKey}:{signature}:{nonce}:{timestamp}");
        request.Headers.Add("Culture", config.Culture);

        return await client.SendAsync(request, ct);
    }

    private static string? MapServiceName(string? methodAlias) => methodAlias?.Trim().ToLowerInvariant() switch
    {
        "ideal" => "ideal",
        "bancontact" => "bancontactmrcash",
        "sepadirectdebit" => "sepadirectdebit",
        "afterpay" => "afterpay",
        "creditcard" => "visa",
        _ => null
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

    private static int ExtractStatusCode(JsonElement root) =>
        root.TryGetProperty("Status", out var st) &&
        st.TryGetProperty("Code", out var codeEl) &&
        codeEl.TryGetProperty("Code", out var numEl) &&
        numEl.TryGetInt32(out var code)
            ? code
            : 0;

    private static bool FixedTimeEqualsExact(string expected, string provided)
    {
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(provided);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static bool FixedTimeEqualsAscii(string expected, string provided)
    {
        var a = Encoding.UTF8.GetBytes(expected.ToLowerInvariant());
        var b = Encoding.UTF8.GetBytes(provided.ToLowerInvariant());
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _fallbackHttpClient.IsValueCreated)
        {
            _fallbackHttpClient.Value.Dispose();
        }
    }

    private sealed record BuckarooConfig(string WebsiteKey, string SecretKey, string Culture, string BaseUrl);
}
