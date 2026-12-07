using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Mollie.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Providers.Mollie;

/// <summary>
/// Mollie payment provider using the Mollie Payments API v2.
/// Supports redirect checkout, iDEAL, Bancontact, Credit Cards, Klarna, SEPA Bank Transfer, EPS, Przelewy24,
/// manual auth-and-capture, full/partial refunds, payment links, and both Classic and Next-Gen webhooks.
/// </summary>
/// <remarks>
/// Configuration:
/// - apiKey: Mollie API key (test_... or live_...)
/// - profileId: Optional Mollie Profile ID (pfl_...)
/// - webhookSigningSecret: Optional signing secret for Mollie Next-Gen webhooks (X-Mollie-Signature)
/// - captureMode: automatic (default) or manual
///
/// Webhook endpoint: /umbraco/merchello/webhooks/payments/mollie
/// </remarks>
public class MolliePaymentProvider(
    ILogger<MolliePaymentProvider> logger,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, IDisposable
{
    private const string ProviderAlias = "mollie";
    private const string HttpClientName = "Mollie";
    private const string ApiBaseUrl = "https://api.mollie.com/v2/";
    private const string SkipValidationHeader = "X-Merchello-Skip-Validation";
    private const string MollieSignatureHeader = "X-Mollie-Signature";

    private const string CardIconSvg = """<svg viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg"><rect x="2" y="5" width="20" height="14" rx="2" stroke="currentColor" stroke-width="1.5"/><path d="M2 9h20" stroke="currentColor" stroke-width="1.5"/><rect x="5" y="13" width="5" height="2" rx="0.5" fill="currentColor" opacity="0.5"/></svg>""";

    private static readonly Uri BaseUri = new(ApiBaseUrl);

    private static readonly HashSet<string> SpecificMethodAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "creditcard",
        "ideal",
        "bancontact",
        "klarna",
        "banktransfer",
        "eps",
        "przelewy24"
    };

    private readonly Lazy<HttpClient> _fallbackHttpClient = new(() => new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(30)
    });

    private volatile MollieConfiguration? _config;
    private int _disposed;

    /// <summary>
    /// Whether the provider is operating in test mode.
    /// </summary>
    public bool IsTestMode => Configuration?.IsTestMode ?? true;

    /// <inheritdoc />
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Mollie",
        Icon = "icon-credit-card",
        IconHtml = ProviderBrandLogoCatalog.Mollie,
        Description = "Accept European and global payments via Mollie. Supports Mollie Checkout, iDEAL, Bancontact, Credit Cards, Klarna, SEPA Bank Transfer, EPS, and Przelewy24.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = true,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## Mollie Setup Instructions

            ### 1. Get Your Mollie API Key

            1. Sign in to the [Mollie Dashboard](https://my.mollie.com)
            2. Navigate to **Developers → API keys**
            3. Copy your **Test API key** (`test_...`) for sandbox testing or **Live API key** (`live_...`) for production
            4. Optionally note your **Profile ID** (`pfl_...`) under **Developers → Profiles**

            ### 2. Configure Webhooks

            Merchello supports both Mollie webhook modes on the same endpoint:
            ```
            https://your-site.com/umbraco/merchello/webhooks/payments/mollie
            ```

            - **Classic Webhooks (Default):** Leave **Webhook Signing Secret** blank. Merchello automatically passes your public HTTPS webhook URL when creating payments and verifies every incoming `id=tr_...` notification directly against Mollie's Payments API.
            - **Next-Gen Webhooks:** Configure a webhook subscription in the Mollie Dashboard and paste the signing secret into **Webhook Signing Secret**. Merchello verifies the `X-Mollie-Signature` HMAC-SHA256 header on every event.

            ### 3. Capture Mode

            - **Automatic** (default): Payments are captured immediately upon authorization.
            - **Manual**: Eligible payment methods are authorized first and can be captured from the Merchello backoffice.

            ### 4. Going Live

            1. Complete Mollie account onboarding and activate desired payment methods on your profile
            2. Replace the `test_...` API key with your `live_...` API key
            3. Uncheck **Test Mode** in the provider settings
            """
    };

    /// <inheritdoc />
    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "mollie",
            DisplayName = "Mollie Checkout",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Mollie,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Mollie,
            Description = "Pay with your preferred payment method via Mollie.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = true,
            DefaultSortOrder = 10,
            MethodType = null
        },
        new PaymentMethodDefinition
        {
            Alias = "creditcard",
            DisplayName = "Credit/Debit Card",
            Icon = "icon-credit-card",
            IconHtml = CardIconSvg,
            Description = "Pay with Visa, Mastercard, or American Express via Mollie.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 20,
            MethodType = PaymentMethodTypes.Cards
        },
        new PaymentMethodDefinition
        {
            Alias = "ideal",
            DisplayName = "iDEAL",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.Ideal,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Ideal,
            Description = "Pay directly from your Dutch bank account with iDEAL.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 21,
            MethodType = null,
            SupportedRegions = [new PaymentMethodRegion { Code = "NL", Name = "Netherlands" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "bancontact",
            DisplayName = "Bancontact",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.Bancontact,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Bancontact,
            Description = "Pay with Bancontact (Belgium) via Mollie.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 22,
            MethodType = null,
            SupportedRegions = [new PaymentMethodRegion { Code = "BE", Name = "Belgium" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "klarna",
            DisplayName = "Klarna",
            Icon = "icon-klarna",
            IconHtml = ProviderBrandLogoCatalog.Klarna,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Klarna,
            Description = "Buy now, pay later with Klarna via Mollie.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 23,
            MethodType = PaymentMethodTypes.BuyNowPayLater
        },
        new PaymentMethodDefinition
        {
            Alias = "banktransfer",
            DisplayName = "SEPA Bank Transfer",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.Sepa,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Sepa,
            Description = "Pay via SEPA bank transfer through Mollie.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 24,
            MethodType = PaymentMethodTypes.BankTransfer,
            SupportedRegions = [new PaymentMethodRegion { Code = "EU", Name = "European Union" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "eps",
            DisplayName = "EPS",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.Eps,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Eps,
            Description = "Pay with EPS (Austria) via Mollie.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 25,
            MethodType = null,
            SupportedRegions = [new PaymentMethodRegion { Code = "AT", Name = "Austria" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "przelewy24",
            DisplayName = "Przelewy24",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.P24,
            CheckoutIconHtml = ProviderBrandLogoCatalog.P24,
            Description = "Pay with Przelewy24 (Poland) via Mollie.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 26,
            MethodType = null,
            SupportedRegions = [new PaymentMethodRegion { Code = "PL", Name = "Poland" }]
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
                Key = "apiKey",
                Label = "API Key",
                Description = "Your Mollie API Key (starts with test_ for sandbox or live_ for production)",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "test_..."
            },
            new()
            {
                Key = "profileId",
                Label = "Profile ID",
                Description = "Optional Mollie Profile ID (starts with pfl_)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "pfl_..."
            },
            new()
            {
                Key = "webhookSigningSecret",
                Label = "Webhook Signing Secret",
                Description = "Optional signing secret for Mollie Next-Gen Webhooks (X-Mollie-Signature). Leave blank for classic fetch-verified webhooks.",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = false,
                Placeholder = "Optional Next-Gen webhook signing secret"
            },
            new()
            {
                Key = "captureMode",
                Label = "Capture Mode",
                Description = "Choose whether Mollie captures authorized payments automatically or waits for manual capture",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "automatic",
                Options =
                [
                    new SelectOption { Value = "automatic", Label = "Automatic" },
                    new SelectOption { Value = "manual", Label = "Manual" }
                ]
            }
        ]);
    }

    /// <inheritdoc />
    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        var apiKey = configuration?.GetValue("apiKey")?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _config = null;
            return;
        }

        var profileId = configuration?.GetValue("profileId")?.Trim();
        var webhookSigningSecret = configuration?.GetValue("webhookSigningSecret")?.Trim();
        var captureMode = configuration?.GetValue("captureMode")?.Trim();

        _config = new MollieConfiguration(
            ApiKey: apiKey,
            ProfileId: string.IsNullOrWhiteSpace(profileId) ? null : profileId,
            WebhookSigningSecret: string.IsNullOrWhiteSpace(webhookSigningSecret) ? null : webhookSigningSecret,
            CaptureMode: string.Equals(captureMode, "manual", StringComparison.OrdinalIgnoreCase)
                ? "manual"
                : "automatic");
    }

    // =====================================================
    // Payment Flow
    // =====================================================

    /// <inheritdoc />
    public override async Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentSessionResult.Failed("Mollie is not configured. Please add your API key.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return PaymentSessionResult.Failed("Currency is required for Mollie payments.");
        }

        if (string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            return PaymentSessionResult.Failed("Return URL is required for Mollie payments.");
        }

        try
        {
            var payload = new MollieCreatePaymentRequest
            {
                Amount = BuildMollieAmount(request.Amount, request.Currency),
                Description = string.IsNullOrWhiteSpace(request.Description)
                    ? $"Invoice #{request.InvoiceId}"
                    : request.Description,
                RedirectUrl = BuildReturnUrl(request.ReturnUrl, request.InvoiceId),
                CancelUrl = !string.IsNullOrWhiteSpace(request.CancelUrl)
                    ? BuildReturnUrl(request.CancelUrl, request.InvoiceId)
                    : null,
                WebhookUrl = IsPublicHttpsUrl(request.WebhookUrl) ? request.WebhookUrl : null,
                Metadata = BuildMetadata(request),
                Method = ResolveMollieMethod(request.MethodAlias),
                CaptureMode = config.CaptureMode == "manual" ? "manual" : null,
                ProfileId = config.ProfileId
            };

            var json = JsonSerializer.Serialize(payload, MollieJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(HttpMethod.Post, "payments", config.ApiKey, json);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
                logger.LogWarning("Mollie payment creation failed: {StatusCode} - {Error}", response.StatusCode, errorMessage);
                return PaymentSessionResult.Failed(errorMessage, errorCode);
            }

            var payment = JsonSerializer.Deserialize<MolliePaymentResponse>(responseBody, MollieJsonOptions.Default);
            var checkoutUrl = payment?.Links?.Checkout?.Href;
            if (payment is null || string.IsNullOrWhiteSpace(payment.Id) || string.IsNullOrWhiteSpace(checkoutUrl))
            {
                logger.LogWarning("Mollie payment creation returned an incomplete response: {Response}", responseBody);
                return PaymentSessionResult.Failed("Mollie did not return a valid checkout URL.");
            }

            return PaymentSessionResult.Redirect(
                redirectUrl: checkoutUrl,
                sessionId: payment.Id);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Mollie API while creating payment session");
            return PaymentSessionResult.Failed($"Network error communicating with Mollie: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Mollie payment session");
            return PaymentSessionResult.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentResult.Failed("Mollie is not configured.");
        }

        var paymentId = ResolvePaymentId(request);
        if (string.IsNullOrWhiteSpace(paymentId))
        {
            return PaymentResult.Failed("Mollie payment ID (SessionId) is required.");
        }

        try
        {
            var (payment, errorMessage, errorCode) = await FetchPaymentAsync(paymentId, config.ApiKey, cancellationToken);
            if (payment is null)
            {
                return PaymentResult.Failed(errorMessage ?? "Failed to retrieve Mollie payment.", errorCode);
            }

            // Validate invoice correlation if metadata contains invoiceId
            if (request.InvoiceId != Guid.Empty)
            {
                var metadataInvoiceId = TryExtractInvoiceId(payment.Metadata);
                if (metadataInvoiceId.HasValue && metadataInvoiceId.Value != request.InvoiceId)
                {
                    logger.LogWarning(
                        "Mollie payment {PaymentId} invoiceId mismatch. Expected {ExpectedInvoiceId}, got {ActualInvoiceId}.",
                        payment.Id,
                        request.InvoiceId,
                        metadataInvoiceId.Value);
                    return PaymentResult.Failed("Mollie payment does not match this invoice.", "invoice_mismatch");
                }
            }

            // Validate currency correlation when requested
            var paymentCurrency = payment.Amount?.Currency;
            if (!string.IsNullOrWhiteSpace(request.CurrencyCode) &&
                !string.IsNullOrWhiteSpace(paymentCurrency) &&
                !string.Equals(paymentCurrency, request.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Mollie payment {PaymentId} currency mismatch. Expected {ExpectedCurrency}, got {ActualCurrency}.",
                    payment.Id,
                    request.CurrencyCode,
                    paymentCurrency);
                return PaymentResult.Failed("Mollie payment currency does not match invoice currency.", "currency_mismatch");
            }

            var resolvedId = string.IsNullOrWhiteSpace(payment.Id) ? paymentId : payment.Id;
            var amount = ParseMollieAmount(payment.Amount?.Value) ?? request.Amount ?? 0m;
            var status = payment.Status?.Trim().ToLowerInvariant();

            return status switch
            {
                "paid" => PaymentResult.Completed(resolvedId, amount),
                "authorized" => PaymentResult.Authorized(resolvedId, amount),
                "open" or "pending" => PaymentResult.Pending(resolvedId, amount),
                "canceled" => PaymentResult.Cancelled("Payment was cancelled by customer."),
                "failed" => PaymentResult.Failed("Mollie payment failed.", "failed"),
                "expired" => PaymentResult.Failed("Mollie payment expired.", "expired"),
                _ => PaymentResult.Failed($"Unexpected Mollie payment status: {payment.Status}", payment.Status)
            };
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Mollie API while processing payment {PaymentId}", paymentId);
            return PaymentResult.Failed($"Network error communicating with Mollie: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing Mollie payment {PaymentId}", paymentId);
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
        if (_config is not { } config)
        {
            return PaymentCaptureResult.Failure("Mollie is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentCaptureResult.Failure("Transaction ID is required for capture.");
        }

        if (amount.HasValue && amount.Value <= 0m)
        {
            return PaymentCaptureResult.Failure("Capture amount must be greater than zero.");
        }

        try
        {
            var captureRequest = new MollieCreateCaptureRequest();

            if (amount.HasValue)
            {
                var resolvedCurrency = currencyCode;
                if (string.IsNullOrWhiteSpace(resolvedCurrency))
                {
                    var (payment, fetchError, fetchCode) = await FetchPaymentAsync(transactionId, config.ApiKey, cancellationToken);
                    if (payment is null)
                    {
                        return PaymentCaptureResult.Failure(
                            fetchError ?? "Unable to resolve payment currency for partial capture.",
                            fetchCode);
                    }

                    resolvedCurrency = payment.Amount?.Currency;
                }

                if (string.IsNullOrWhiteSpace(resolvedCurrency))
                {
                    return PaymentCaptureResult.Failure("Currency code is required for Mollie partial capture.");
                }

                captureRequest.Amount = BuildMollieAmount(amount.Value, resolvedCurrency);
            }

            var json = JsonSerializer.Serialize(captureRequest, MollieJsonOptions.Default);
            var relativeUri = $"payments/{Uri.EscapeDataString(transactionId)}/captures";
            using var httpRequest = CreateHttpRequest(HttpMethod.Post, relativeUri, config.ApiKey, json);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
                logger.LogWarning("Mollie capture failed for {TransactionId}: {StatusCode} - {Error}",
                    transactionId, response.StatusCode, errorMessage);
                return PaymentCaptureResult.Failure(errorMessage, errorCode);
            }

            var capture = JsonSerializer.Deserialize<MollieCaptureResponse>(responseBody, MollieJsonOptions.Default);
            var capturedAmount = ParseMollieAmount(capture?.Amount?.Value) ?? amount ?? 0m;
            var captureResponseId = capture?.Id;
            var captureId = !string.IsNullOrWhiteSpace(captureResponseId) ? captureResponseId : transactionId;

            return PaymentCaptureResult.Successful(captureId, capturedAmount);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Mollie API while capturing payment {TransactionId}", transactionId);
            return PaymentCaptureResult.Failure($"Network error communicating with Mollie: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing Mollie payment {TransactionId}", transactionId);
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
        if (_config is not { } config)
        {
            return RefundResult.Failure("Mollie is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Failure("Transaction ID is required for refund.");
        }

        if (request.Amount.HasValue && request.Amount.Value <= 0m)
        {
            return RefundResult.Failure("Refund amount must be greater than zero.");
        }

        try
        {
            var refundAmount = request.Amount;
            var currency = request.CurrencyCode;

            // Mollie requires an explicit amount and currency on refund creation.
            // If either is omitted (e.g., full refund), fetch the payment to resolve remaining refundable amount and currency.
            if (!refundAmount.HasValue || string.IsNullOrWhiteSpace(currency))
            {
                var (payment, fetchError, fetchCode) = await FetchPaymentAsync(request.TransactionId, config.ApiKey, cancellationToken);
                if (payment is null)
                {
                    return RefundResult.Failure(
                        fetchError ?? "Failed to retrieve Mollie payment details for refund.",
                        fetchCode);
                }

                currency ??= payment.AmountRemaining?.Currency ?? payment.Amount?.Currency;
                refundAmount ??= ParseMollieAmount(payment.AmountRemaining?.Value)
                    ?? ParseMollieAmount(payment.Amount?.Value)
                    ?? request.OriginalAmount;
            }

            if (string.IsNullOrWhiteSpace(currency))
            {
                return RefundResult.Failure("Currency code is required for Mollie refunds.");
            }

            if (!refundAmount.HasValue || refundAmount.Value <= 0m)
            {
                return RefundResult.Failure("Unable to determine a valid refund amount.");
            }

            var refundRequest = new MollieCreateRefundRequest
            {
                Amount = BuildMollieAmount(refundAmount.Value, currency),
                Description = request.Reason,
                Metadata = request.Metadata
            };

            var json = JsonSerializer.Serialize(refundRequest, MollieJsonOptions.Default);
            var relativeUri = $"payments/{Uri.EscapeDataString(request.TransactionId)}/refunds";
            using var httpRequest = CreateHttpRequest(HttpMethod.Post, relativeUri, config.ApiKey, json);

            if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
            {
                httpRequest.Headers.TryAddWithoutValidation("Idempotency-Key", request.IdempotencyKey);
            }

            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
                logger.LogWarning("Mollie refund failed for {TransactionId}: {StatusCode} - {Error}",
                    request.TransactionId, response.StatusCode, errorMessage);
                return RefundResult.Failure(errorMessage, errorCode);
            }

            var refund = JsonSerializer.Deserialize<MollieRefundResponse>(responseBody, MollieJsonOptions.Default);
            var refundedAmount = ParseMollieAmount(refund?.Amount?.Value) ?? refundAmount.Value;
            var refundResponseId = refund?.Id;
            var refundId = !string.IsNullOrWhiteSpace(refundResponseId)
                ? refundResponseId
                : $"{request.TransactionId}-refund";

            return RefundResult.Successful(refundId, refundedAmount);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Mollie API while refunding payment {TransactionId}", request.TransactionId);
            return RefundResult.Failure($"Network error communicating with Mollie: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Mollie payment {TransactionId}", request.TransactionId);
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
        if (_config is not { } config)
        {
            return PaymentLinkResult.Failed("Mollie is not configured. Please add your API key.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentLinkResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return PaymentLinkResult.Failed("Currency is required for Mollie payment links.");
        }

        try
        {
            var payload = new MollieCreatePaymentLinkRequest
            {
                Description = string.IsNullOrWhiteSpace(request.Description)
                    ? $"Invoice #{request.InvoiceId}"
                    : request.Description,
                Amount = BuildMollieAmount(request.Amount, request.Currency),
                ProfileId = config.ProfileId
            };

            var json = JsonSerializer.Serialize(payload, MollieJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(HttpMethod.Post, "payment-links", config.ApiKey, json);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
                logger.LogWarning("Mollie payment link creation failed: {StatusCode} - {Error}", response.StatusCode, errorMessage);
                return PaymentLinkResult.Failed(errorMessage, errorCode);
            }

            var paymentLink = JsonSerializer.Deserialize<MolliePaymentLinkResponse>(responseBody, MollieJsonOptions.Default);
            var paymentUrl = paymentLink?.Links?.PaymentLink?.Href ?? paymentLink?.Links?.Checkout?.Href;

            if (paymentLink is null || string.IsNullOrWhiteSpace(paymentLink.Id) || string.IsNullOrWhiteSpace(paymentUrl))
            {
                logger.LogWarning("Mollie payment link creation returned an incomplete response: {Response}", responseBody);
                return PaymentLinkResult.Failed("Mollie did not return a valid payment link URL.");
            }

            return PaymentLinkResult.Created(
                paymentUrl: paymentUrl,
                providerLinkId: paymentLink.Id,
                expiresAt: paymentLink.ExpiresAt);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Mollie API while creating payment link");
            return PaymentLinkResult.Failed($"Network error communicating with Mollie: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Mollie payment link");
            return PaymentLinkResult.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    public override async Task<bool> DeactivatePaymentLinkAsync(
        string providerLinkId,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config || string.IsNullOrWhiteSpace(providerLinkId))
        {
            return false;
        }

        try
        {
            var relativeUri = $"payment-links/{Uri.EscapeDataString(providerLinkId)}";
            using var httpRequest = CreateHttpRequest(HttpMethod.Delete, relativeUri, config.ApiKey);
            using var response = await SendAsync(httpRequest, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deactivate Mollie payment link {ProviderLinkId}", providerLinkId);
            return false;
        }
    }

    // =====================================================
    // Webhooks (Classic Fetch-Verified & Next-Gen Signed)
    // =====================================================

    /// <inheritdoc />
    public override async Task<bool> ValidateWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        // Only allow backoffice webhook tester bypass when explicitly configured in test mode
        if (HasSkipValidationHeader(headers) && Configuration?.IsTestMode == true)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        if (_config is not { } config)
        {
            logger.LogWarning("Mollie webhook validation failed: provider is not configured.");
            return false;
        }

        // Next-Gen signed JSON webhook path
        var hasSignatureHeader = TryGetHeader(headers, MollieSignatureHeader, out var signature);
        var isJson = IsJsonPayload(payload);

        if (hasSignatureHeader || isJson)
        {
            if (string.IsNullOrWhiteSpace(config.WebhookSigningSecret))
            {
                logger.LogWarning("Mollie Next-Gen webhook validation failed: webhookSigningSecret is not configured.");
                return false;
            }

            if (!hasSignatureHeader || !VerifyMollieSignature(payload, signature, config.WebhookSigningSecret))
            {
                logger.LogWarning("Mollie Next-Gen webhook validation failed: invalid or missing X-Mollie-Signature header.");
                return false;
            }

            return IsValidJson(payload);
        }

        // Classic form-encoded webhook path (id=tr_xxxxxxxxxx) — verify fail-closed by querying Mollie API
        if (!TryExtractClassicPaymentId(payload, out var paymentId) || !IsValidMolliePaymentId(paymentId))
        {
            logger.LogWarning("Mollie classic webhook validation failed: missing or invalid payment ID in form body.");
            return false;
        }

        try
        {
            var (payment, _, _) = await FetchPaymentAsync(paymentId, config.ApiKey, cancellationToken);
            return payment is not null && string.Equals(payment.Id, paymentId, StringComparison.Ordinal);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Mollie classic webhook verification failed while querying payment {PaymentId}", paymentId);
            return false;
        }
    }

    /// <inheritdoc />
    public override async Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        var skipValidation = HasSkipValidationHeader(headers) && Configuration?.IsTestMode == true;

        if (skipValidation && IsJsonPayload(payload))
        {
            return await ProcessJsonWebhookAsync(payload, config: null, allowNetworkFetch: false, cancellationToken);
        }

        if (_config is not { } config)
        {
            return WebhookProcessingResult.Failure("Mollie is not configured.");
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            return WebhookProcessingResult.Failure("Empty Mollie webhook payload.");
        }

        try
        {
            if (IsJsonPayload(payload))
            {
                return await ProcessJsonWebhookAsync(payload, config, allowNetworkFetch: true, cancellationToken);
            }

            // Classic form-encoded webhook: id=tr_xxx
            if (!TryExtractClassicPaymentId(payload, out var paymentId) || !IsValidMolliePaymentId(paymentId))
            {
                return WebhookProcessingResult.Failure("Invalid Mollie webhook payload: missing payment id.");
            }

            var (payment, errorMessage, _) = await FetchPaymentAsync(paymentId, config.ApiKey, cancellationToken);
            if (payment is null)
            {
                return WebhookProcessingResult.Failure(
                    errorMessage ?? $"Failed to fetch Mollie payment '{paymentId}'.");
            }

            return MapPaymentToWebhookResult(payment, eventIdOverride: null, eventTypeHint: null);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Mollie API while processing webhook");
            return WebhookProcessingResult.Failure($"Network error communicating with Mollie: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing Mollie webhook");
            return WebhookProcessingResult.Failure($"Error processing Mollie webhook: {ex.Message}");
        }
    }

    // =====================================================
    // Webhook Testing (Backoffice Simulator)
    // =====================================================

    /// <inheritdoc />
    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        List<WebhookEventTemplate> templates =
        [
            new()
            {
                EventType = "payment.paid",
                DisplayName = "Payment Paid",
                Description = "Fired when a Mollie payment has been paid and confirmed.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "payment.authorized",
                DisplayName = "Payment Authorized",
                Description = "Fired when a manual-capture Mollie payment has been authorized.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "payment.failed",
                DisplayName = "Payment Failed",
                Description = "Fired when a Mollie payment fails and cannot be completed.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "payment.expired",
                DisplayName = "Payment Expired",
                Description = "Fired when a Mollie payment expires before the customer completes it.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "payment.canceled",
                DisplayName = "Payment Cancelled",
                Description = "Fired when a customer cancels a Mollie payment.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCancelled
            },
            new()
            {
                EventType = "payment.refunded",
                DisplayName = "Payment Refunded",
                Description = "Fired when a Mollie payment is refunded (full or partial).",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            }
        ];

        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(templates);
    }

    /// <inheritdoc />
    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var signingSecret = _config?.WebhookSigningSecret;

        if (!string.IsNullOrWhiteSpace(parameters.CustomPayload))
        {
            var customHeaders = new Dictionary<string, string>
            {
                ["Content-Type"] = "application/json",
                [MollieSignatureHeader] = BuildSignatureHeaderValue(parameters.CustomPayload, signingSecret)
            };

            return ValueTask.FromResult<(string, IDictionary<string, string>)>((parameters.CustomPayload, customHeaders));
        }

        var transactionId = !string.IsNullOrWhiteSpace(parameters.TransactionId)
            ? parameters.TransactionId
            : $"tr_test_{Guid.NewGuid():N}"[..16];
        var invoiceId = parameters.InvoiceId ?? Guid.NewGuid();
        var currency = string.IsNullOrWhiteSpace(parameters.Currency) ? "EUR" : parameters.Currency.Trim().ToUpperInvariant();
        var formattedAmount = BuildMollieAmount(parameters.Amount, currency);
        var normalizedEvent = parameters.EventType.Trim().ToLowerInvariant();

        var isRefund = normalizedEvent.Contains("refund", StringComparison.Ordinal);
        var status = normalizedEvent switch
        {
            "payment.paid" => "paid",
            "payment.authorized" => "authorized",
            "payment.failed" => "failed",
            "payment.expired" => "expired",
            "payment.canceled" or "payment.cancelled" => "canceled",
            "payment.refunded" => "paid",
            _ => "paid"
        };

        var eventPayload = new
        {
            resource = "event",
            id = $"event_test_{Guid.NewGuid():N}",
            type = parameters.EventType,
            entityId = transactionId,
            createdAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            _embedded = new
            {
                entity = new
                {
                    resource = "payment",
                    id = transactionId,
                    status,
                    amount = formattedAmount,
                    amountRefunded = isRefund ? formattedAmount : null,
                    metadata = new
                    {
                        invoiceId = invoiceId.ToString(),
                        source = "merchello"
                    }
                }
            }
        };

        var payload = JsonSerializer.Serialize(eventPayload, MollieJsonOptions.Default);
        var headers = new Dictionary<string, string>
        {
            ["Content-Type"] = "application/json",
            [MollieSignatureHeader] = BuildSignatureHeaderValue(payload, signingSecret)
        };

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
    }

    // =====================================================
    // IDisposable
    // =====================================================

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_fallbackHttpClient.IsValueCreated)
        {
            _fallbackHttpClient.Value.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    // =====================================================
    // Internal & Private Helpers
    // =====================================================

    private async Task<WebhookProcessingResult> ProcessJsonWebhookAsync(
        string payload,
        MollieConfiguration? config,
        bool allowNetworkFetch,
        CancellationToken cancellationToken)
    {
        try
        {
            var webhookEvent = JsonSerializer.Deserialize<MollieWebhookEvent>(payload, MollieJsonOptions.Default);
            if (webhookEvent is null)
            {
                return WebhookProcessingResult.Failure("Invalid Mollie webhook JSON payload.");
            }

            // Support direct payment object payloads as well as Next-Gen event envelopes
            if (string.Equals(webhookEvent.Resource, "payment", StringComparison.OrdinalIgnoreCase))
            {
                var directPayment = JsonSerializer.Deserialize<MolliePaymentResponse>(payload, MollieJsonOptions.Default);
                if (directPayment is null || string.IsNullOrWhiteSpace(directPayment.Id))
                {
                    return WebhookProcessingResult.Failure("Invalid Mollie payment webhook payload.");
                }

                return MapPaymentToWebhookResult(directPayment, eventIdOverride: null, eventTypeHint: null);
            }

            var embedded = webhookEvent.Embedded?.Entity;
            if (embedded is not null)
            {
                // Ensure ID is populated even if only present on the outer event envelope
                if (string.IsNullOrWhiteSpace(embedded.Id))
                {
                    embedded.Id = webhookEvent.EntityId;
                }

                return MapPaymentToWebhookResult(embedded, webhookEvent.Id, webhookEvent.Type);
            }

            // Thin Next-Gen event without embedded entity: fetch authoritative payment from Mollie API
            if (allowNetworkFetch &&
                config is not null &&
                !string.IsNullOrWhiteSpace(webhookEvent.EntityId) &&
                IsValidMolliePaymentId(webhookEvent.EntityId))
            {
                var (fetchedPayment, fetchError, _) = await FetchPaymentAsync(webhookEvent.EntityId, config.ApiKey, cancellationToken);
                if (fetchedPayment is null)
                {
                    return WebhookProcessingResult.Failure(
                        fetchError ?? $"Failed to fetch Mollie payment '{webhookEvent.EntityId}'.");
                }

                return MapPaymentToWebhookResult(fetchedPayment, webhookEvent.Id, webhookEvent.Type);
            }

            return WebhookProcessingResult.Failure("Mollie webhook payload did not include a recognizable payment entity.");
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid JSON in Mollie webhook payload");
            return WebhookProcessingResult.Failure($"Invalid JSON in Mollie webhook payload: {ex.Message}");
        }
    }

    private static WebhookProcessingResult MapPaymentToWebhookResult(
        MolliePaymentResponse payment,
        string? eventIdOverride,
        string? eventTypeHint)
    {
        var transactionId = !string.IsNullOrWhiteSpace(payment.PaymentId)
            ? payment.PaymentId
            : payment.Id;

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return WebhookProcessingResult.Failure("Mollie webhook payload did not contain a payment ID.");
        }

        var invoiceId = TryExtractInvoiceId(payment.Metadata);
        var amount = ParseMollieAmount(payment.Amount?.Value);
        var currency = payment.Amount?.Currency;
        var amountRefunded = ParseMollieAmount(payment.AmountRefunded?.Value);
        var isRefundEvent = (!string.IsNullOrWhiteSpace(eventTypeHint) &&
                             eventTypeHint.Contains("refund", StringComparison.OrdinalIgnoreCase)) ||
                            string.Equals(payment.Resource, "refund", StringComparison.OrdinalIgnoreCase) ||
                            amountRefunded is > 0m;

        if (isRefundEvent)
        {
            var refundAmount = amountRefunded is > 0m ? amountRefunded : amount;
            var refundCurrency = payment.AmountRefunded?.Currency ?? currency;
            var refundedValueText = payment.AmountRefunded?.Value;
            var refundEventId = !string.IsNullOrWhiteSpace(eventIdOverride)
                ? eventIdOverride
                : !string.IsNullOrWhiteSpace(refundedValueText)
                    ? $"{transactionId}:refunded:{refundedValueText}"
                    : $"{transactionId}:refunded";

            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.RefundCompleted,
                transactionId: transactionId,
                invoiceId: invoiceId,
                amount: refundAmount,
                eventId: refundEventId,
                currencyCode: refundCurrency,
                originalTransactionId: transactionId,
                isCumulativeRefundAmount: amountRefunded is > 0m);
        }

        var effectiveStatus = !string.IsNullOrWhiteSpace(payment.Status)
            ? payment.Status.Trim().ToLowerInvariant()
            : DeriveStatusFromEventType(eventTypeHint);

        var eventType = effectiveStatus switch
        {
            "paid" or "authorized" => WebhookEventType.PaymentCompleted,
            "failed" or "expired" => WebhookEventType.PaymentFailed,
            "canceled" or "cancelled" => WebhookEventType.PaymentCancelled,
            _ => WebhookEventType.Unknown
        };

        var eventId = !string.IsNullOrWhiteSpace(eventIdOverride)
            ? eventIdOverride
            : $"{transactionId}:{effectiveStatus ?? "unknown"}";

        return WebhookProcessingResult.Successful(
            eventType: eventType,
            transactionId: transactionId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: eventId,
            currencyCode: currency,
            isAuthorizedOnly: string.Equals(effectiveStatus, "authorized", StringComparison.OrdinalIgnoreCase));
    }

    private static string? DeriveStatusFromEventType(string? eventType)
    {
        if (string.IsNullOrWhiteSpace(eventType))
        {
            return null;
        }

        return eventType.Trim().ToLowerInvariant() switch
        {
            "payment.paid" or "payment-link.paid" => "paid",
            "payment.authorized" => "authorized",
            "payment.failed" => "failed",
            "payment.expired" => "expired",
            "payment.canceled" or "payment.cancelled" => "canceled",
            _ => null
        };
    }

    private async Task<(MolliePaymentResponse? Payment, string? ErrorMessage, string? ErrorCode)> FetchPaymentAsync(
        string paymentId,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var relativeUri = $"payments/{Uri.EscapeDataString(paymentId)}";
        using var httpRequest = CreateHttpRequest(HttpMethod.Get, relativeUri, apiKey);
        using var response = await SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
            logger.LogWarning("Mollie payment lookup failed for {PaymentId}: {StatusCode} - {Error}",
                paymentId, response.StatusCode, errorMessage);
            return (null, errorMessage, errorCode);
        }

        var payment = JsonSerializer.Deserialize<MolliePaymentResponse>(responseBody, MollieJsonOptions.Default);
        if (payment is null)
        {
            return (null, "Mollie returned an empty payment response.", null);
        }

        return (payment, null, null);
    }

    private HttpClient GetHttpClient() =>
        httpClientFactory?.CreateClient(HttpClientName) ?? _fallbackHttpClient.Value;

    private static HttpRequestMessage CreateHttpRequest(
        HttpMethod method,
        string relativeUri,
        string apiKey,
        string? jsonBody = null)
    {
        var request = new HttpRequestMessage(method, new Uri(BaseUri, relativeUri));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        GetHttpClient().SendAsync(request, cancellationToken);

    private MollieAmount BuildMollieAmount(decimal amount, string currencyCode)
    {
        var normalizedCurrency = currencyCode.Trim().ToUpperInvariant();
        var decimalPlaces = Math.Clamp(currencyService.GetCurrency(normalizedCurrency).DecimalPlaces, 0, 6);
        var rounded = Math.Round(amount, decimalPlaces, MidpointRounding.AwayFromZero);

        return new MollieAmount
        {
            Currency = normalizedCurrency,
            Value = rounded.ToString($"F{decimalPlaces}", CultureInfo.InvariantCulture)
        };
    }

    private static decimal? ParseMollieAmount(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private string BuildReturnUrl(string url, Guid invoiceId)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        var hashIndex = url.IndexOf('#');
        if (hashIndex >= 0 && url.IndexOf('?', hashIndex) < 0)
        {
            var basePart = url[..hashIndex];
            var fragment = url[hashIndex..];
            var baseSeparator = basePart.Contains('?') ? "&" : "?";
            return $"{basePart}{baseSeparator}invoiceId={invoiceId}&provider={Uri.EscapeDataString(Metadata.Alias)}{fragment}";
        }

        var separator = url.Contains('?') ? "&" : "?";
        return $"{url}{separator}invoiceId={invoiceId}&provider={Uri.EscapeDataString(Metadata.Alias)}";
    }

    private static Dictionary<string, string> BuildMetadata(PaymentRequest request)
    {
        var metadata = new Dictionary<string, string>();

        if (request.Metadata is not null)
        {
            foreach (var kvp in request.Metadata)
            {
                metadata[kvp.Key] = kvp.Value;
            }
        }

        // Always enforce canonical Merchello correlation keys last so custom metadata cannot overwrite them
        metadata["invoiceId"] = request.InvoiceId.ToString();
        metadata["source"] = "merchello";

        if (!string.IsNullOrWhiteSpace(request.MethodAlias))
        {
            metadata["methodAlias"] = request.MethodAlias;
        }

        return metadata;
    }

    private static string? ResolveMollieMethod(string? methodAlias)
    {
        if (string.IsNullOrWhiteSpace(methodAlias))
        {
            return null;
        }

        var normalized = methodAlias.Trim().ToLowerInvariant();
        return SpecificMethodAliases.Contains(normalized) ? normalized : null;
    }

    private static string? ResolvePaymentId(ProcessPaymentRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            return request.SessionId.Trim();
        }

        if (request.RedirectParams is not null)
        {
            foreach (var kvp in request.RedirectParams)
            {
                if ((string.Equals(kvp.Key, "sessionId", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(kvp.Key, "id", StringComparison.OrdinalIgnoreCase)) &&
                    !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    return kvp.Value.Trim();
                }
            }
        }

        return null;
    }

    private static Guid? TryExtractInvoiceId(JsonElement? metadata)
    {
        if (metadata is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }

        foreach (var property in obj.EnumerateObject())
        {
            if ((string.Equals(property.Name, "invoiceId", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(property.Name, "invoice_id", StringComparison.OrdinalIgnoreCase)) &&
                property.Value.ValueKind == JsonValueKind.String &&
                Guid.TryParse(property.Value.GetString(), out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static (string Message, string? Code) ParseErrorResponse(string responseBody, HttpStatusCode statusCode)
    {
        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                var error = JsonSerializer.Deserialize<MollieErrorResponse>(responseBody, MollieJsonOptions.Default);
                if (error is not null && (!string.IsNullOrWhiteSpace(error.Detail) || !string.IsNullOrWhiteSpace(error.Title)))
                {
                    var message = !string.IsNullOrWhiteSpace(error.Detail) ? error.Detail : error.Title!;
                    var code = error.Field ?? error.Status?.ToString(CultureInfo.InvariantCulture);
                    return (message, code);
                }
            }
            catch (JsonException)
            {
                // Response was not JSON; fall through to HTTP status error
            }
        }

        return ($"Mollie API request failed with status {(int)statusCode} ({statusCode}).", ((int)statusCode).ToString(CultureInfo.InvariantCulture));
    }

    private static bool TryExtractClassicPaymentId(string payload, out string paymentId)
    {
        paymentId = string.Empty;
        if (string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        foreach (var pair in payload.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equalsIndex = pair.IndexOf('=');
            if (equalsIndex <= 0)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..equalsIndex].Replace('+', ' ')).Trim();
            if (!string.Equals(key, "id", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rawValue = pair[(equalsIndex + 1)..];
            paymentId = Uri.UnescapeDataString(rawValue.Replace('+', ' ')).Trim();
            return !string.IsNullOrWhiteSpace(paymentId);
        }

        return false;
    }

    private static bool IsValidMolliePaymentId(string paymentId)
    {
        if (string.IsNullOrWhiteSpace(paymentId) ||
            !paymentId.StartsWith("tr_", StringComparison.Ordinal) ||
            paymentId.Length <= 3 ||
            paymentId.Length > 64)
        {
            return false;
        }

        foreach (var ch in paymentId)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '_' and not '-')
            {
                return false;
            }
        }

        return true;
    }

    private static bool VerifyMollieSignature(string payload, string signatureHeader, string signingSecret)
    {
        var provided = signatureHeader.Trim();
        if (provided.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
        {
            provided = provided["sha256=".Length..].Trim();
        }

        if (string.IsNullOrEmpty(provided))
        {
            return false;
        }

        var expectedHash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(signingSecret),
            Encoding.UTF8.GetBytes(payload));
        var expectedHex = Convert.ToHexString(expectedHash).ToLowerInvariant();

        return FixedTimeEqualsUtf8(provided.ToLowerInvariant(), expectedHex);
    }

    private static string BuildSignatureHeaderValue(string payload, string? signingSecret)
    {
        if (string.IsNullOrWhiteSpace(signingSecret))
        {
            return "sha256=test_signature_for_simulation";
        }

        var hash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(signingSecret),
            Encoding.UTF8.GetBytes(payload));
        return $"sha256={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static bool FixedTimeEqualsUtf8(string a, string b)
    {
        var aBytes = Encoding.UTF8.GetBytes(a);
        var bBytes = Encoding.UTF8.GetBytes(b);
        return aBytes.Length == bBytes.Length && CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }

    private static bool IsJsonPayload(string payload) =>
        !string.IsNullOrWhiteSpace(payload) && payload.TrimStart().StartsWith('{');

    private static bool IsValidJson(string payload)
    {
        try
        {
            using var _ = JsonDocument.Parse(payload);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasSkipValidationHeader(IDictionary<string, string> headers) =>
        TryGetHeader(headers, SkipValidationHeader, out var value) &&
        string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase);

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

    private static bool IsPublicHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            uri.IsLoopback ||
            UrlSecurityValidator.IsLocalHostName(uri.DnsSafeHost))
        {
            return false;
        }

        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            return IPAddress.TryParse(uri.DnsSafeHost, out var ip) &&
                   !UrlSecurityValidator.IsPrivateOrReservedAddress(ip);
        }

        if (IPAddress.TryParse(uri.DnsSafeHost, out var parsedIp))
        {
            return !UrlSecurityValidator.IsPrivateOrReservedAddress(parsedIp);
        }

        return true;
    }

    private sealed record MollieConfiguration(
        string ApiKey,
        string? ProfileId,
        string? WebhookSigningSecret,
        string CaptureMode);
}
