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

namespace Merchello.Core.Payments.Providers.NetsEasy;

/// <summary>
/// Nets Easy (Nexi Checkout) payment provider for Nordic markets (DK, NO, SE, FI).
/// Uses Nets Easy REST API v1 with Hosted Checkout redirect, Dankort/Vipps/MobilePay/Swish support,
/// charge capture, full/partial refunds, and constant-time webhook authorization verification.
/// </summary>
public class NetsEasyPaymentProvider(
    ILogger<NetsEasyPaymentProvider> logger,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, IDisposable
{
    private const string ProviderAlias = Constants.PaymentProviders.Aliases.NetsEasy;
    private const string HttpClientName = "NetsEasy";
    private const string LiveBaseUrl = "https://api.dibspayment.eu/v1/";
    private const string TestBaseUrl = "https://test.api.dibspayment.eu/v1/";
    private const string SkipValidationHeader = "X-Merchello-Skip-Validation";

    private readonly Lazy<HttpClient> _fallbackHttpClient = new(() => new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(30)
    });

    private volatile NetsEasyConfig? _config;
    private int _disposed;

    public bool IsTestMode => Configuration?.IsTestMode ?? true;

    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Nets Easy (Nexi)",
        Icon = "icon-credit-card",
        IconHtml = ProviderBrandLogoCatalog.NetsEasy,
        Description = "Accept Nordic payments via Nets Easy / Nexi Checkout (Cards, Dankort, Vipps, MobilePay, Swish).",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## Nets Easy (Nexi Checkout) Setup Instructions

            1. Sign in to the [Nexi Checkout Portal](https://portal.dibspayment.eu).
            2. Navigate to **Company → Integration** and copy your **Secret Key** and **Checkout Key**.
            3. Enter an arbitrary **Webhook Authorization Secret** (8–32 chars) and register webhooks pointing to:
               `https://your-site.com/umbraco/merchello/webhooks/payments/nets-easy`
            4. Uncheck **Test Mode** to switch from `test.api.dibspayment.eu` to `api.dibspayment.eu`.
            """
    };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "nets-easy",
            DisplayName = "Nets Easy Checkout",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.NetsEasy,
            CheckoutIconHtml = ProviderBrandLogoCatalog.NetsEasy,
            Description = "Pay with Cards, Dankort, Vipps, MobilePay, or Swish via Nets Easy.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = true,
            DefaultSortOrder = 10
        },
        new PaymentMethodDefinition
        {
            Alias = "dankort",
            DisplayName = "Dankort",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.NetsEasy,
            Description = "Pay with Dankort via Nets Easy.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 11,
            SupportedRegions = [new PaymentMethodRegion { Code = "DK", Name = "Denmark" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "vipps",
            DisplayName = "Vipps",
            Icon = "icon-phone",
            IconHtml = ProviderBrandLogoCatalog.NetsEasy,
            Description = "Pay with Vipps via Nets Easy.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 12,
            SupportedRegions = [new PaymentMethodRegion { Code = "NO", Name = "Norway" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "mobilepay",
            DisplayName = "MobilePay",
            Icon = "icon-phone",
            IconHtml = ProviderBrandLogoCatalog.NetsEasy,
            Description = "Pay with MobilePay via Nets Easy.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 13,
            SupportedRegions =
            [
                new PaymentMethodRegion { Code = "DK", Name = "Denmark" },
                new PaymentMethodRegion { Code = "FI", Name = "Finland" }
            ]
        },
        new PaymentMethodDefinition
        {
            Alias = "swish",
            DisplayName = "Swish",
            Icon = "icon-phone",
            IconHtml = ProviderBrandLogoCatalog.NetsEasy,
            Description = "Pay with Swish via Nets Easy.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 14,
            SupportedRegions = [new PaymentMethodRegion { Code = "SE", Name = "Sweden" }]
        }
    ];

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new()
            {
                Key = "secretKey",
                Label = "Secret Key",
                Description = "Your Nets Easy Secret API Key from Nexi Checkout Portal",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "test-secret-key-..."
            },
            new()
            {
                Key = "checkoutKey",
                Label = "Checkout Key",
                Description = "Optional Nets Easy public Checkout Key",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "test-checkout-key-..."
            },
            new()
            {
                Key = "webhookSecret",
                Label = "Webhook Authorization Secret",
                Description = "Shared secret sent by Nets Easy in the Authorization header on webhook callbacks",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Your webhook authorization token"
            },
            new()
            {
                Key = "termsUrl",
                Label = "Terms URL",
                Description = "Public HTTPS URL of your store Terms & Conditions (required by Nets Easy Hosted Checkout)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "https://your-site.com/terms"
            },
            new()
            {
                Key = "autoCharge",
                Label = "Auto Charge",
                Description = "Automatically charge authorized payments immediately",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "true"
            }
        ]);
    }

    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        var secretKey = configuration?.GetValue("secretKey")?.Trim();
        var webhookSecret = configuration?.GetValue("webhookSecret")?.Trim();
        var termsUrl = configuration?.GetValue("termsUrl")?.Trim();
        var autoCharge = configuration?.GetBool("autoCharge", defaultValue: true) ?? true;

        if (string.IsNullOrWhiteSpace(secretKey) && string.IsNullOrWhiteSpace(webhookSecret))
        {
            _config = null;
            return;
        }

        _config = new NetsEasyConfig(
            SecretKey: secretKey ?? string.Empty,
            WebhookSecret: webhookSecret ?? string.Empty,
            TermsUrl: termsUrl,
            AutoCharge: autoCharge,
            BaseUrl: IsTestMode ? TestBaseUrl : LiveBaseUrl);
    }

    public override async Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config || string.IsNullOrWhiteSpace(config.SecretKey))
        {
            return PaymentSessionResult.Failed("Nets Easy is not configured. Please add your Secret Key.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            return PaymentSessionResult.Failed("Return URL is required for Nets Easy payments.");
        }

        try
        {
            var currency = request.Currency.Trim().ToUpperInvariant();
            var minorAmount = currencyService.ToMinorUnits(request.Amount, currency);

            var body = new Dictionary<string, object?>
            {
                ["order"] = new
                {
                    items = new[]
                    {
                        new
                        {
                            reference = request.InvoiceId.ToString("N"),
                            name = request.Description ?? $"Invoice {request.InvoiceId:N}",
                            quantity = 1,
                            unit = "pcs",
                            unitPrice = minorAmount,
                            grossTotalAmount = minorAmount,
                            netTotalAmount = minorAmount
                        }
                    },
                    amount = minorAmount,
                    currency,
                    reference = request.InvoiceId.ToString("N")
                },
                ["checkout"] = new
                {
                    integrationType = "HostedPaymentPage",
                    returnUrl = request.ReturnUrl,
                    cancelUrl = string.IsNullOrWhiteSpace(request.CancelUrl) ? request.ReturnUrl : request.CancelUrl,
                    termsUrl = string.IsNullOrWhiteSpace(config.TermsUrl) ? request.ReturnUrl : config.TermsUrl,
                    charge = config.AutoCharge
                }
            };

            if (!string.IsNullOrWhiteSpace(request.WebhookUrl) && !string.IsNullOrWhiteSpace(config.WebhookSecret))
            {
                body["notifications"] = new
                {
                    webHooks = new[]
                    {
                        new { eventName = "payment.charge.created.v2", url = request.WebhookUrl, authorization = config.WebhookSecret },
                        new { eventName = "payment.refund.completed", url = request.WebhookUrl, authorization = config.WebhookSecret },
                        new { eventName = "payment.cancel.created", url = request.WebhookUrl, authorization = config.WebhookSecret }
                    }
                };
            }

            using var response = await SendAsync(config, HttpMethod.Post, "payments", body, cancellationToken);
            var responseText = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return PaymentSessionResult.Failed($"Nets Easy API error ({(int)response.StatusCode}).", ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            using var doc = JsonDocument.Parse(responseText);
            var root = doc.RootElement;
            var paymentId = root.TryGetProperty("paymentId", out var pidEl) ? pidEl.GetString() : null;
            var hostedUrl = root.TryGetProperty("hostedPaymentPageUrl", out var urlEl) ? urlEl.GetString() : null;

            if (string.IsNullOrWhiteSpace(paymentId) || string.IsNullOrWhiteSpace(hostedUrl))
            {
                return PaymentSessionResult.Failed("Nets Easy did not return a paymentId and hostedPaymentPageUrl.");
            }

            return PaymentSessionResult.Redirect(hostedUrl, paymentId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Nets Easy session for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed(ex.Message);
        }
    }

    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config || string.IsNullOrWhiteSpace(config.SecretKey))
        {
            return PaymentResult.Failed("Nets Easy is not configured.");
        }

        var paymentId = request.SessionId;
        if (string.IsNullOrWhiteSpace(paymentId) && request.RedirectParams != null)
        {
            request.RedirectParams.TryGetValue("paymentid", out paymentId);
            paymentId ??= request.RedirectParams.GetValueOrDefault("paymentId");
        }

        if (string.IsNullOrWhiteSpace(paymentId))
        {
            return PaymentResult.Failed("Nets Easy paymentId is required.");
        }

        try
        {
            using var response = await SendAsync(config, HttpMethod.Get, $"payments/{Uri.EscapeDataString(paymentId)}", null, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return PaymentResult.Failed($"Nets Easy status lookup failed ({(int)response.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(text);
            var payment = doc.RootElement.TryGetProperty("payment", out var p) ? p : doc.RootElement;
            var hasOrderDetails = payment.TryGetProperty("orderDetails", out var od) && od.ValueKind == JsonValueKind.Object;
            if (request.InvoiceId != Guid.Empty)
            {
                var returnedRef = hasOrderDetails && od.TryGetProperty("reference", out var refEl)
                    ? refEl.GetString()?.Trim()
                    : null;
                if (string.IsNullOrWhiteSpace(returnedRef) ||
                    (!string.Equals(returnedRef, request.InvoiceId.ToString("N"), StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(returnedRef, request.InvoiceId.ToString("D"), StringComparison.OrdinalIgnoreCase)))
                {
                    return PaymentResult.Failed("Nets Easy payment reference is missing or does not match the requested invoice.");
                }
            }

            var currency = hasOrderDetails && od.TryGetProperty("currency", out var c)
                ? c.GetString()?.Trim()
                : null;
            if (!string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                if (string.IsNullOrWhiteSpace(currency) ||
                    !string.Equals(currency, request.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Failed($"Nets Easy payment currency ({currency ?? "missing"}) does not match expected currency ({request.CurrencyCode}).");
                }
            }
            currency ??= "DKK";

            var summary = payment.TryGetProperty("summary", out var s) ? s : default;

            if (summary.ValueKind == JsonValueKind.Object)
            {
                if (summary.TryGetProperty("chargedAmount", out var charged) && charged.GetInt64() > 0)
                {
                    return PaymentResult.Completed(paymentId, currencyService.FromMinorUnits(charged.GetInt64(), currency));
                }

                if (summary.TryGetProperty("reservedAmount", out var reserved) && reserved.GetInt64() > 0)
                {
                    return PaymentResult.Authorized(paymentId, currencyService.FromMinorUnits(reserved.GetInt64(), currency));
                }
            }

            return PaymentResult.Pending(paymentId, request.Amount ?? 0m);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error verifying Nets Easy payment {PaymentId}", paymentId);
            return PaymentResult.Failed(ex.Message);
        }
    }

    public override async Task<PaymentCaptureResult> CapturePaymentAsync(
        string transactionId,
        decimal? amount = null,
        string? currencyCode = null,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config || string.IsNullOrWhiteSpace(config.SecretKey))
        {
            return PaymentCaptureResult.Failure("Nets Easy is not configured.");
        }

        if (!amount.HasValue || amount.Value <= 0m)
        {
            return PaymentCaptureResult.Failure("Capture amount is required for Nets Easy.");
        }

        var currency = (currencyCode ?? "DKK").Trim().ToUpperInvariant();
        var minorAmount = currencyService.ToMinorUnits(amount.Value, currency);

        try
        {
            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                $"payments/{Uri.EscapeDataString(transactionId)}/charges",
                new { amount = minorAmount },
                cancellationToken);

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return PaymentCaptureResult.Failure($"Nets Easy charge failed ({(int)response.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(text);
            var chargeId = doc.RootElement.TryGetProperty("chargeId", out var cid) ? cid.GetString() ?? transactionId : transactionId;
            return PaymentCaptureResult.Successful(chargeId, amount.Value);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing Nets Easy payment {PaymentId}", transactionId);
            return PaymentCaptureResult.Failure(ex.Message);
        }
    }

    public override async Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config || string.IsNullOrWhiteSpace(config.SecretKey))
        {
            return RefundResult.Failure("Nets Easy is not configured.");
        }

        var refundAmount = request.Amount ?? request.OriginalAmount ?? 0m;
        if (refundAmount <= 0m)
        {
            return RefundResult.Failure("Refund amount must be greater than zero.");
        }

        var currency = (request.CurrencyCode ?? "DKK").Trim().ToUpperInvariant();
        var minorAmount = currencyService.ToMinorUnits(refundAmount, currency);

        try
        {
            var chargeId = request.TransactionId;
            using var initialResponse = await SendAsync(
                config,
                HttpMethod.Post,
                $"charges/{Uri.EscapeDataString(chargeId)}/refunds",
                new { amount = minorAmount },
                cancellationToken);

            HttpResponseMessage response = initialResponse;
            HttpResponseMessage? retryResponse = null;
            try
            {
                // Auto-charged Nets Easy payments store paymentId as TransactionId; resolve the underlying chargeId when needed.
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    var resolvedChargeId = await TryResolveChargeIdFromPaymentAsync(config, request.TransactionId, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(resolvedChargeId) &&
                        !string.Equals(resolvedChargeId, chargeId, StringComparison.Ordinal))
                    {
                        retryResponse = await SendAsync(
                            config,
                            HttpMethod.Post,
                            $"charges/{Uri.EscapeDataString(resolvedChargeId)}/refunds",
                            new { amount = minorAmount },
                            cancellationToken);
                        response = retryResponse;
                    }
                }

                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    return RefundResult.Failure($"Nets Easy refund failed ({(int)response.StatusCode}).");
                }

                using var doc = JsonDocument.Parse(text);
                var refundId = doc.RootElement.TryGetProperty("refundId", out var rid) ? rid.GetString() : null;
                return RefundResult.Successful(refundId ?? $"nets_ref_{Guid.NewGuid():N}", refundAmount);
            }
            finally
            {
                retryResponse?.Dispose();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Nets Easy charge {ChargeId}", request.TransactionId);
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

        if (_config is not { } config || string.IsNullOrWhiteSpace(config.WebhookSecret))
        {
            return Task.FromResult(false);
        }

        if (!TryGetHeader(headers, "Authorization", out var authHeader))
        {
            return Task.FromResult(false);
        }

        var expected = Encoding.UTF8.GetBytes(config.WebhookSecret);
        var provided = Encoding.UTF8.GetBytes(authHeader.Trim());
        return Task.FromResult(expected.Length == provided.Length && CryptographicOperations.FixedTimeEquals(expected, provided));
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
            var eventId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var eventName = root.TryGetProperty("event", out var evEl) ? evEl.GetString() ?? string.Empty : string.Empty;
            var data = root.TryGetProperty("data", out var dataEl) ? dataEl : root;

            var paymentId = data.TryGetProperty("paymentId", out var pidEl) ? pidEl.GetString() ?? string.Empty : string.Empty;
            var currency = data.TryGetProperty("amount", out var amtObj) && amtObj.ValueKind == JsonValueKind.Object && amtObj.TryGetProperty("currency", out var curEl)
                ? curEl.GetString()
                : null;
            decimal? amount = null;
            if (data.TryGetProperty("amount", out var aObj) && aObj.ValueKind == JsonValueKind.Object && aObj.TryGetProperty("amount", out var minorEl) && minorEl.TryGetInt64(out var minor))
            {
                amount = currencyService.FromMinorUnits(minor, currency ?? "DKK");
            }

            Guid? invoiceId = data.TryGetProperty("orderReference", out var refEl) && Guid.TryParse(refEl.GetString(), out var inv)
                ? inv
                : null;

            var eventType = eventName switch
            {
                "payment.charge.created" or "payment.charge.created.v2" or "payment.checkout.completed" => WebhookEventType.PaymentCompleted,
                "payment.reservation.created" or "payment.reservation.created.v2" => WebhookEventType.PaymentCompleted,
                "payment.refund.completed" => WebhookEventType.RefundCompleted,
                "payment.cancel.created" => WebhookEventType.PaymentCancelled,
                "payment.charge.failed" or "payment.reservation.failed" => WebhookEventType.PaymentFailed,
                _ => WebhookEventType.Unknown
            };

            var refundId = data.TryGetProperty("refundId", out var ridEl) ? ridEl.GetString() : null;
            var chargeId = data.TryGetProperty("chargeId", out var cidEl) ? cidEl.GetString() : null;

            return Task.FromResult(new WebhookProcessingResult
            {
                Success = true,
                EventType = eventType,
                EventId = eventId ?? $"{paymentId}:{eventName}",
                TransactionId = eventType == WebhookEventType.RefundCompleted && !string.IsNullOrWhiteSpace(refundId)
                    ? refundId
                    : paymentId,
                OriginalTransactionId = eventType == WebhookEventType.RefundCompleted
                    ? (!string.IsNullOrWhiteSpace(chargeId) ? chargeId : paymentId)
                    : null,
                InvoiceId = invoiceId,
                Amount = amount,
                CurrencyCode = currency,
                IsAuthorizedOnly = eventName.StartsWith("payment.reservation.", StringComparison.OrdinalIgnoreCase)
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(WebhookProcessingResult.Failure($"Invalid Nets Easy webhook payload: {ex.Message}"));
        }
    }

    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(
        [
            new WebhookEventTemplate
            {
                EventType = "payment.charge.created.v2",
                DisplayName = "Charge Created",
                Description = "Nets Easy payment charge completed.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new WebhookEventTemplate
            {
                EventType = "payment.refund.completed",
                DisplayName = "Refund Completed",
                Description = "Nets Easy refund completed.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            }
        ]);
    }

    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var currency = (string.IsNullOrWhiteSpace(parameters.Currency) ? "DKK" : parameters.Currency).Trim().ToUpperInvariant();
        var minor = currencyService.ToMinorUnits(parameters.Amount, currency);
        var payload = JsonSerializer.Serialize(new
        {
            id = Guid.NewGuid().ToString("N"),
            @event = string.IsNullOrWhiteSpace(parameters.EventType) ? "payment.charge.created.v2" : parameters.EventType,
            data = new
            {
                paymentId = parameters.TransactionId ?? Guid.NewGuid().ToString("N"),
                orderReference = (parameters.InvoiceId ?? Guid.NewGuid()).ToString("N"),
                amount = new { amount = minor, currency }
            }
        });

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_config is { WebhookSecret.Length: > 0 } config)
        {
            headers["Authorization"] = config.WebhookSecret;
        }

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
    }

    private async Task<string?> TryResolveChargeIdFromPaymentAsync(
        NetsEasyConfig config,
        string paymentId,
        CancellationToken ct)
    {
        using var lookup = await SendAsync(config, HttpMethod.Get, $"payments/{Uri.EscapeDataString(paymentId)}", null, ct);
        if (!lookup.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await lookup.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var payment = doc.RootElement.TryGetProperty("payment", out var p) ? p : doc.RootElement;
        if (payment.TryGetProperty("charges", out var charges) &&
            charges.ValueKind == JsonValueKind.Array &&
            charges.GetArrayLength() > 0 &&
            charges[0].TryGetProperty("chargeId", out var cidEl))
        {
            return cidEl.GetString();
        }

        return null;
    }

    private async Task<HttpResponseMessage> SendAsync(
        NetsEasyConfig config,
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken ct)
    {
        var client = httpClientFactory?.CreateClient(HttpClientName) ?? _fallbackHttpClient.Value;
        var request = new HttpRequestMessage(method, new Uri(new Uri(config.BaseUrl), relativePath));
        request.Headers.TryAddWithoutValidation("Authorization", config.SecretKey);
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

    private sealed record NetsEasyConfig(string SecretKey, string WebhookSecret, string? TermsUrl, bool AutoCharge, string BaseUrl);
}
