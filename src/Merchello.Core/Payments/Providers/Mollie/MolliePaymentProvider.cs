using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
public partial class MolliePaymentProvider(
    ILogger<MolliePaymentProvider> logger,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, IDisposable
{
    private const int MaxSkuLength = 64;
    private const string ProviderAlias = "mollie";
    private const string HttpClientName = "Mollie";
    private const string ApiBaseUrl = "https://api.mollie.com/v2/";
    private const string SkipValidationHeader = "X-Merchello-Skip-Validation";
    private const string MollieSignatureHeader = "X-Mollie-Signature";

    private const string CardIconSvg = """<svg viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg"><rect x="2" y="5" width="20" height="14" rx="2" stroke="currentColor" stroke-width="1.5"/><path d="M2 9h20" stroke="currentColor" stroke-width="1.5"/><rect x="5" y="13" width="5" height="2" rx="0.5" fill="currentColor" opacity="0.5"/></svg>""";

    private static readonly Uri BaseUri = new(ApiBaseUrl);

    // Clock-skew allowance for the far-future sanity check on a signed webhook's createdAt.
    private static readonly TimeSpan MaxWebhookTimestampFutureSkew = TimeSpan.FromMinutes(15);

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

    private static readonly HashSet<string> ManualCaptureSupportedMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "creditcard",
        "klarna",
        "billie",
        "riverty",
        "vipps",
        "mobilepay",
        "paypal",
        "billink"
    };

    private static readonly HashSet<string> SupportedMollieLineTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "physical",
        "digital",
        "shipping_fee",
        "discount",
        "store_credit",
        "gift_card",
        "surcharge"
    };

    private static readonly Regex DescriptionGuidRegex = new(
        @"(?:\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b|\b[0-9a-fA-F]{32}\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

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

    private volatile MollieConfiguration? _config;

    /// <summary>
    /// Whether the provider is operating in test mode.
    /// </summary>
    public bool IsTestMode => _config?.IsTestMode ?? Configuration?.IsTestMode ?? true;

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
        SupportsRefundIdempotency = true,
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
            4. **Profile ID (`pfl_...`)**: Only needed when authenticating with an OAuth or Organization Access Token (`access_...` / `org_...`). Standard `test_...` and `live_...` API keys are already scoped to a single website profile, so Merchello automatically omits `profileId` and `testmode` when using API keys to prevent HTTP 422 errors.

            ### 2. Configure Webhooks

            Merchello supports both Mollie webhook modes on the same endpoint:
            ```
            https://your-site.com/umbraco/merchello/webhooks/payments/mollie
            ```
            For **Multi-Store** setups with per-store Mollie credentials, use the store-scoped webhook URL:
            ```
            https://your-site.com/umbraco/merchello/webhooks/payments/mollie/{storeKey}
            ```

            - **Classic Webhooks (Default):** Leave **Webhook Signing Secret** blank. Merchello automatically passes your public HTTPS webhook URL when creating payments and payment links, and verifies every incoming `id=tr_...` or `id=pl_...` notification directly against Mollie's API.
            - **Next-Gen Webhooks:** Configure a webhook subscription in the Mollie Dashboard (including payment, refund, chargeback, and payment-link events) and paste the signing secret into **Webhook Signing Secret**. Merchello verifies the `X-Mollie-Signature` HMAC-SHA256 header (including comma-separated rotated signatures) on every event.

            ### 3. Capture Mode

            - **Automatic** (default): Payments are captured immediately upon authorization.
            - **Manual**: Payments using methods that support manual capture (`creditcard`, `klarna`, `billie`, `riverty`, `vipps`, `mobilepay`, `paypal`, `billink`, or hosted Mollie Checkout) are authorized first and can be captured or voided from the Merchello backoffice. Non-eligible methods automatically fall back to automatic capture.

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
                Description = "Optional Mollie Profile ID (starts with pfl_). Only sent with OAuth or Organization Access Tokens; automatically omitted for test_ and live_ API keys.",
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
                : "automatic",
            IsTestMode: configuration?.IsTestMode ?? true);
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
            var resolvedMethod = ResolveMollieMethod(request.MethodAlias);
            var useManualCapture = config.CaptureMode == "manual" &&
                (resolvedMethod is null || ManualCaptureSupportedMethods.Contains(resolvedMethod));
            var isOAuthToken = IsOAuthOrOrgAccessToken(config.ApiKey);
            var isKlarna = string.Equals(resolvedMethod, "klarna", StringComparison.OrdinalIgnoreCase);

            var payload = new MollieCreatePaymentRequest
            {
                Amount = BuildMollieAmount(request.Amount, request.Currency),
                Description = TruncateDescription(
                    string.IsNullOrWhiteSpace(request.Description)
                        ? $"Invoice #{request.InvoiceId}"
                        : request.Description),
                RedirectUrl = BuildReturnUrl(request.ReturnUrl, request.InvoiceId),
                CancelUrl = !string.IsNullOrWhiteSpace(request.CancelUrl)
                    ? BuildReturnUrl(request.CancelUrl, request.InvoiceId)
                    : null,
                WebhookUrl = IsPublicHttpsUrl(request.WebhookUrl) ? request.WebhookUrl : null,
                Metadata = BuildMetadata(request),
                Method = resolvedMethod,
                CaptureMode = useManualCapture ? "manual" : null,
                ProfileId = isOAuthToken ? config.ProfileId : null,
                Testmode = isOAuthToken && config.IsTestMode ? true : null,
                Lines = isKlarna ? BuildMollieLines(request) : null,
                BillingAddress = isKlarna ? BuildMollieBillingAddress(request) : null
            };

            var json = JsonSerializer.Serialize(payload, MollieJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(
                HttpMethod.Post,
                "payments",
                config.ApiKey,
                json,
                idempotencyKey: Guid.NewGuid().ToString());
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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
            var (payment, errorMessage, errorCode, isUnconfirmed) = await FetchPaymentAsync(paymentId, config, cancellationToken);
            if (payment is null)
            {
                errorMessage ??= "Failed to retrieve Mollie payment.";
                return isUnconfirmed
                    ? PaymentResult.TransientFailure(errorMessage, errorCode)
                    : PaymentResult.Failed(errorMessage, "payment_not_found");
            }

            // Validate invoice correlation — fail closed if invoiceId metadata is missing or mismatched (S05-03)
            if (request.InvoiceId != Guid.Empty)
            {
                var metadataInvoiceId = TryExtractInvoiceId(payment.Metadata);
                if (!metadataInvoiceId.HasValue || metadataInvoiceId.Value != request.InvoiceId)
                {
                    logger.LogWarning(
                        "Mollie payment {PaymentId} invoiceId mismatch or missing. Expected {ExpectedInvoiceId}, got {ActualInvoiceId}.",
                        payment.Id,
                        request.InvoiceId,
                        metadataInvoiceId);
                    return metadataInvoiceId.HasValue
                        ? PaymentResult.Failed("Mollie payment does not match this invoice.", "invoice_mismatch")
                        : PaymentMismatch.CreateWithoutReference(
                            payment.Status?.Trim().ToLowerInvariant() is "canceled" or "failed" or "expired",
                            payment.Id ?? paymentId);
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
                return PaymentMismatch.Create(IsMoneyTaken(payment), "Mollie payment currency does not match invoice currency.", "currency_mismatch", payment.Id);
            }

            var resolvedId = string.IsNullOrWhiteSpace(payment.Id) ? paymentId : payment.Id;
            var parsedAmount = ParseMollieAmount(payment.Amount?.Value);

            // Validate amount correlation when requested — fail closed on missing or mismatched payment amount (S05-03)
            if (request.Amount.HasValue)
            {
                var roundingCurrency = !string.IsNullOrWhiteSpace(paymentCurrency)
                    ? paymentCurrency
                    : (!string.IsNullOrWhiteSpace(request.CurrencyCode) ? request.CurrencyCode : "EUR");
                var expectedRounded = currencyService.Round(request.Amount.Value, roundingCurrency);
                var actualRounded = parsedAmount.HasValue
                    ? currencyService.Round(parsedAmount.Value, roundingCurrency)
                    : (decimal?)null;

                if (!actualRounded.HasValue || actualRounded.Value != expectedRounded)
                {
                    logger.LogWarning(
                        "Mollie payment {PaymentId} amount mismatch. Expected {ExpectedAmount} {Currency}, got {ActualAmount}.",
                        payment.Id,
                        expectedRounded,
                        roundingCurrency,
                        actualRounded);
                    return PaymentMismatch.Create(IsMoneyTaken(payment), "Mollie payment amount does not match invoice amount.", "amount_mismatch", payment.Id);
                }
            }

            var amount = parsedAmount ?? request.Amount ?? 0m;
            var status = payment.Status?.Trim().ToLowerInvariant();

            return status switch
            {
                "paid" => PaymentResult.Completed(resolvedId, amount),
                "authorized" => PaymentResult.Authorized(resolvedId, amount),
                "open" or "pending" => PaymentResult.Pending(resolvedId, amount),
                "canceled" => PaymentResult.Cancelled("Payment was cancelled by customer."),
                "failed" => PaymentResult.Declined("Mollie payment failed.", "failed"),
                "expired" => PaymentResult.Declined("Mollie payment expired.", "expired"),
                _ => PaymentResult.TransientFailure($"Unexpected Mollie payment status: {payment.Status}", payment.Status)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Mollie API while processing payment {PaymentId}", paymentId);
            return PaymentResult.TransientFailure($"Network error communicating with Mollie: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing Mollie payment {PaymentId}", paymentId);
            return PaymentResult.TransientFailure("The Mollie payment status could not be confirmed.");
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
            var isOAuthToken = IsOAuthOrOrgAccessToken(config.ApiKey);
            var captureRequest = new MollieCreateCaptureRequest
            {
                Testmode = isOAuthToken && config.IsTestMode ? true : null
            };

            if (amount.HasValue)
            {
                var resolvedCurrency = currencyCode;
                if (string.IsNullOrWhiteSpace(resolvedCurrency))
                {
                    var (payment, fetchError, fetchCode, _) = await FetchPaymentAsync(transactionId, config, cancellationToken);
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
            using var httpRequest = CreateHttpRequest(
                HttpMethod.Post,
                relativeUri,
                config.ApiKey,
                json,
                idempotencyKey: request.IdempotencyKey ?? Guid.NewGuid().ToString());
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
                logger.LogWarning("Mollie capture failed for {TransactionId}: {StatusCode} - {Error}",
                    transactionId, response.StatusCode, errorMessage);
                return CaptureFailure.FromStatus((int)response.StatusCode, errorMessage, errorCode);
            }

            var capture = JsonSerializer.Deserialize<MollieCaptureResponse>(responseBody, MollieJsonOptions.Default);
            if (string.Equals(capture?.Status, "failed", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Mollie capture returned failed status for {TransactionId} (CaptureId={CaptureId})",
                    transactionId, capture?.Id);
                return PaymentCaptureResult.Failure("Mollie capture failed.", "capture_failed");
            }

            var capturedAmount = ParseMollieAmount(capture?.Amount?.Value) ?? amount ?? 0m;
            var captureResponseId = capture?.Id;
            var captureId = !string.IsNullOrWhiteSpace(captureResponseId) ? captureResponseId : transactionId;

            if (string.Equals(capture?.Status, "pending", StringComparison.OrdinalIgnoreCase))
            {
                return PaymentCaptureResult.Pending(captureId, capturedAmount);
            }

            return PaymentCaptureResult.Successful(captureId, capturedAmount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Mollie API while capturing payment {TransactionId}", transactionId);
            return CaptureFailure.FromException(ex, $"Network error communicating with Mollie: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing Mollie payment {TransactionId}", transactionId);
            return CaptureFailure.FromException(ex, ex.Message);
        }
    }

    // =====================================================
    // Void / Release Authorization
    // =====================================================

    /// <inheritdoc />
    public override async Task<PaymentVoidResult> VoidPaymentAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentVoidResult.Failure("Mollie is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentVoidResult.Failure("Transaction ID is required to void a payment.");
        }

        try
        {
            var isOAuthToken = IsOAuthOrOrgAccessToken(config.ApiKey);
            var releaseBody = isOAuthToken && config.IsTestMode ? "{\"testmode\":true}" : "{}";
            var releaseUri = $"payments/{Uri.EscapeDataString(transactionId)}/release-authorization";
            var idempotencyKey = Guid.NewGuid().ToString();

            using var releaseRequest = CreateHttpRequest(
                HttpMethod.Post,
                releaseUri,
                config.ApiKey,
                releaseBody,
                idempotencyKey: idempotencyKey);
            using var releaseResponse = await SendAsync(releaseRequest, cancellationToken);

            if (releaseResponse.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted or HttpStatusCode.NoContent)
            {
                return PaymentVoidResult.Successful(transactionId);
            }

            var releaseResponseBody = await releaseResponse.Content.ReadAsStringAsync(cancellationToken);
            var (errorMessage, errorCode) = ParseErrorResponse(releaseResponseBody, releaseResponse.StatusCode);

            // If Mollie rejects release-authorization because the payment is still 'open' (not yet authorized),
            // check isCancelable and fall back to DELETE /v2/payments/{id}.
            if (releaseResponse.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
            {
                var (payment, _, _, _) = await FetchPaymentAsync(transactionId, config, cancellationToken);
                if (payment is not null &&
                    string.Equals(payment.Status, "open", StringComparison.OrdinalIgnoreCase) &&
                    payment.IsCancelable == true)
                {
                    var deleteUri = AppendTestModeQueryIfNeeded($"payments/{Uri.EscapeDataString(transactionId)}", config);
                    using var deleteRequest = CreateHttpRequest(
                        HttpMethod.Delete,
                        deleteUri,
                        config.ApiKey,
                        idempotencyKey: Guid.NewGuid().ToString());
                    using var deleteResponse = await SendAsync(deleteRequest, cancellationToken);

                    if (deleteResponse.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted or HttpStatusCode.NoContent)
                    {
                        return PaymentVoidResult.Successful(transactionId);
                    }

                    var deleteBody = await deleteResponse.Content.ReadAsStringAsync(cancellationToken);
                    var (deleteError, deleteCode) = ParseErrorResponse(deleteBody, deleteResponse.StatusCode);
                    logger.LogWarning("Mollie payment cancellation fallback failed for {TransactionId}: {StatusCode} - {Error}",
                        transactionId, deleteResponse.StatusCode, deleteError);
                    return PaymentVoidResult.Failure(deleteError, deleteCode);
                }
            }

            logger.LogWarning("Mollie release-authorization failed for {TransactionId}: {StatusCode} - {Error}",
                transactionId, releaseResponse.StatusCode, errorMessage);
            return PaymentVoidResult.Failure(errorMessage, errorCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Mollie API while voiding payment {TransactionId}", transactionId);
            return PaymentVoidResult.Failure($"Network error communicating with Mollie: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error voiding Mollie payment {TransactionId}", transactionId);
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
        if (_config is not { } config)
        {
            return RefundResult.Refused("Mollie is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Refused("Transaction ID is required for refund.");
        }

        if (request.Amount.HasValue && request.Amount.Value <= 0m)
        {
            return RefundResult.Refused("Refund amount must be greater than zero.");
        }

        var isSent = false;
        try
        {
            var refundAmount = request.Amount;
            var currency = request.CurrencyCode;

            // Mollie requires an explicit amount and currency on refund creation.
            // If either is omitted (e.g., full refund), fetch the payment to resolve remaining refundable amount and currency.
            if (!refundAmount.HasValue || string.IsNullOrWhiteSpace(currency))
            {
                var (payment, fetchError, fetchCode, _) = await FetchPaymentAsync(request.TransactionId, config, cancellationToken);
                if (payment is null)
                {
                    return RefundResult.Refused(
                        fetchError ?? "Failed to retrieve Mollie payment details for refund.",
                        fetchCode);
                }

                currency ??= payment.AmountRemaining?.Currency ?? payment.Amount?.Currency;
                refundAmount ??= ResolveFullRefundAmount(payment) ?? request.OriginalAmount;
            }

            if (string.IsNullOrWhiteSpace(currency))
            {
                return RefundResult.Refused("Currency code is required for Mollie refunds.");
            }

            if (!refundAmount.HasValue || refundAmount.Value <= 0m)
            {
                return RefundResult.Refused("Unable to determine a valid refund amount.");
            }

            var isOAuthToken = IsOAuthOrOrgAccessToken(config.ApiKey);
            var refundRequest = new MollieCreateRefundRequest
            {
                Amount = BuildMollieAmount(refundAmount.Value, currency),
                Description = string.IsNullOrWhiteSpace(request.Reason)
                    ? null
                    : TruncateDescription(request.Reason),
                Metadata = BuildRefundMetadata(request.Metadata),
                Testmode = isOAuthToken && config.IsTestMode ? true : null
            };

            var json = JsonSerializer.Serialize(refundRequest, MollieJsonOptions.Default);
            var relativeUri = $"payments/{Uri.EscapeDataString(request.TransactionId)}/refunds";
            var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
                ? request.IdempotencyKey
                : Guid.NewGuid().ToString();
            using var httpRequest = CreateHttpRequest(HttpMethod.Post, relativeUri, config.ApiKey, json, idempotencyKey);

            isSent = true;
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
                logger.LogWarning("Mollie refund failed for {TransactionId}: {StatusCode} - {Error}",
                    request.TransactionId, response.StatusCode, errorMessage);
                return RefundFailure.FromStatus((int)response.StatusCode, errorMessage, errorCode);
            }

            var refund = JsonSerializer.Deserialize<MollieRefundResponse>(responseBody, MollieJsonOptions.Default);
            if (IsFailedRefundStatus(refund?.Status))
            {
                logger.LogWarning("Mollie refund {RefundId} for {TransactionId} was returned with status {Status}",
                    refund?.Id, request.TransactionId, refund?.Status);
                return RefundResult.Refused("Mollie could not complete the refund.", refund?.Status);
            }

            var refundedAmount = ParseMollieAmount(refund?.Amount?.Value) ?? refundAmount.Value;
            var refundResponseId = refund?.Id;
            var refundId = !string.IsNullOrWhiteSpace(refundResponseId)
                ? refundResponseId
                : $"{request.TransactionId}-refund";

            return RefundResult.Successful(refundId, refundedAmount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Mollie API while refunding payment {TransactionId}", request.TransactionId);
            return RefundFailure.FromException(ex, $"Network error communicating with Mollie: {ex.Message}", isSent);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Mollie payment {TransactionId}", request.TransactionId);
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
            var isOAuthToken = IsOAuthOrOrgAccessToken(config.ApiKey);
            var payload = new MollieCreatePaymentLinkRequest
            {
                Description = BuildPaymentLinkDescription(request.Description, request.InvoiceId),
                Amount = BuildMollieAmount(request.Amount, request.Currency),
                RedirectUrl = !string.IsNullOrWhiteSpace(request.ReturnUrl) ? request.ReturnUrl.Trim() : null,
                WebhookUrl = IsPublicHttpsUrl(request.WebhookUrl) ? request.WebhookUrl : null,
                ProfileId = isOAuthToken ? config.ProfileId : null,
                Testmode = isOAuthToken && config.IsTestMode ? true : null
            };

            var json = JsonSerializer.Serialize(payload, MollieJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(
                HttpMethod.Post,
                "payment-links",
                config.ApiKey,
                json,
                idempotencyKey: Guid.NewGuid().ToString());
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
                expiresAt: paymentLink.ExpiresAt?.UtcDateTime);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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
            var baseRelativeUri = $"payment-links/{Uri.EscapeDataString(providerLinkId)}";
            var deleteUri = AppendTestModeQueryIfNeeded(baseRelativeUri, config);
            using var httpRequest = CreateHttpRequest(HttpMethod.Delete, deleteUri, config.ApiKey);
            using var response = await SendAsync(httpRequest, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            // Mollie returns 422 Unprocessable Entity when a payment link already has payments and cannot be deleted.
            // Fall back to archiving the payment link via PATCH { "archived": true }.
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var isOAuthToken = IsOAuthOrOrgAccessToken(config.ApiKey);
                var archivePayload = new MollieUpdatePaymentLinkRequest
                {
                    Archived = true,
                    Testmode = isOAuthToken && config.IsTestMode ? true : null
                };
                var patchJson = JsonSerializer.Serialize(archivePayload, MollieJsonOptions.Default);
                using var patchRequest = CreateHttpRequest(HttpMethod.Patch, baseRelativeUri, config.ApiKey, patchJson);
                using var patchResponse = await SendAsync(patchRequest, cancellationToken);
                return patchResponse.IsSuccessStatusCode;
            }

            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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
        var config = _config;

        // Only allow backoffice webhook tester bypass when explicitly configured in test mode
        if (HasSkipValidationHeader(headers) && config?.IsTestMode == true)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        if (config is null)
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

            return IsValidJsonWithPlausibleTimestamp(payload);
        }

        // Classic form-encoded webhook path (id=tr_... or id=pl_...) — verify fail-closed by querying Mollie API.
        // Classic webhooks are unsigned by design and keep arriving alongside Next-Gen events (this provider registers
        // a per-payment webhookUrl), so they stay accepted when webhookSigningSecret is configured: the body only names
        // a resource, and its authoritative state is always fetched from Mollie.
        if (!TryExtractClassicPaymentId(payload, out var resourceId) ||
            (!IsValidMolliePaymentId(resourceId) && !IsValidMolliePaymentLinkId(resourceId)))
        {
            logger.LogWarning("Mollie classic webhook validation failed: missing or invalid resource ID in form body.");
            return false;
        }

        try
        {
            if (IsValidMolliePaymentLinkId(resourceId))
            {
                var (paymentLink, _, _) = await FetchPaymentLinkAsync(resourceId, config, cancellationToken);
                return paymentLink is not null && string.Equals(paymentLink.Id, resourceId, StringComparison.Ordinal);
            }

            var (payment, _, _, _) = await FetchPaymentAsync(resourceId, config, cancellationToken);
            return payment is not null && string.Equals(payment.Id, resourceId, StringComparison.Ordinal);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Mollie classic webhook verification failed while querying resource {ResourceId}", resourceId);
            return false;
        }
    }

    /// <inheritdoc />
    public override async Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        var skipValidation = HasSkipValidationHeader(headers) && config?.IsTestMode == true;

        if (skipValidation && IsJsonPayload(payload))
        {
            return await ProcessJsonWebhookAsync(payload, config: null, allowNetworkFetch: false, cancellationToken);
        }

        if (config is null)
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

            // Classic form-encoded webhook: id=tr_xxx or id=pl_xxx
            if (!TryExtractClassicPaymentId(payload, out var resourceId))
            {
                return WebhookProcessingResult.Failure("Invalid Mollie webhook payload: missing payment id.");
            }

            if (IsValidMolliePaymentLinkId(resourceId))
            {
                return await ProcessPaymentLinkWebhookAsync(
                    resourceId,
                    config,
                    eventIdOverride: null,
                    fallbackDescription: null,
                    cancellationToken);
            }

            if (!IsValidMolliePaymentId(resourceId))
            {
                return WebhookProcessingResult.Failure("Invalid Mollie webhook payload: missing payment id.");
            }

            var (payment, errorMessage, _, _) = await FetchPaymentAsync(resourceId, config, cancellationToken, embedRefunds: true);
            if (payment is null)
            {
                return WebhookProcessingResult.Failure(
                    errorMessage ?? $"Failed to fetch Mollie payment '{resourceId}'.");
            }

            if (FindFailedRefundsToReport(payment) is [var newest, ..] failedRefunds)
            {
                var failure = new WebhookProcessingResult
                {
                    Success = true,
                    EventType = WebhookEventType.RefundFailed,
                    TransactionId = newest.Id,
                    OriginalTransactionId = payment.Id ?? resourceId,
                    InvoiceId = TryExtractInvoiceId(payment.Metadata),
                    Amount = ParseMollieAmount(newest.Amount?.Value),
                    CurrencyCode = newest.Amount?.Currency,
                    EventId = string.Join(',', failedRefunds.Select(r => $"{r.Id}:{r.Status?.Trim().ToLowerInvariant()}")),
                    RefundEntries = failedRefunds
                        .Select(r => new WebhookRefundEntry
                        {
                            TransactionId = r.Id!,
                            Amount = ParseMollieAmount(r.Amount?.Value) ?? 0m,
                            CurrencyCode = r.Amount?.Currency
                        })
                        .ToList()
                };
                return await AddChargebacksAsync(failure, payment, config, eventIdOverride: null, cancellationToken);
            }

            return await MapPaymentWithChargebacksAsync(payment, config, eventIdOverride: null, eventTypeHint: null, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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
            },
            new()
            {
                EventType = "chargeback.received",
                DisplayName = "Chargeback Received",
                Description = "Fired when a Mollie payment is charged back. Mollie has then taken the money from your balance.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeResolved
            },
            new()
            {
                EventType = "chargeback.reversed",
                DisplayName = "Chargeback Reversed",
                Description = "Fired when a Mollie chargeback is reversed in the merchant's favor.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeResolved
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
        var createdAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        object eventPayload;
        if (normalizedEvent is "chargeback.received" or "chargeback.reversed")
        {
            var chargebackId = transactionId.StartsWith("chb_", StringComparison.Ordinal)
                ? transactionId
                : $"chb_test_{Guid.NewGuid():N}"[..16];
            var parentPaymentId = transactionId.StartsWith("chb_", StringComparison.Ordinal)
                ? $"tr_test_{Guid.NewGuid():N}"[..16]
                : transactionId;

            eventPayload = new
            {
                resource = "event",
                id = $"event_test_{Guid.NewGuid():N}",
                type = parameters.EventType,
                entityId = chargebackId,
                createdAt,
                _embedded = new
                {
                    entity = new
                    {
                        resource = "chargeback",
                        id = chargebackId,
                        paymentId = parentPaymentId,
                        amount = formattedAmount,
                        createdAt,
                        reason = new
                        {
                            code = "AM04",
                            description = "Insufficient funds"
                        },
                        reversedAt = normalizedEvent == "chargeback.reversed" ? createdAt : null,
                        metadata = new
                        {
                            invoiceId = invoiceId.ToString(),
                            source = "merchello"
                        }
                    }
                }
            };
        }
        else
        {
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

            eventPayload = new
            {
                resource = "event",
                id = $"event_test_{Guid.NewGuid():N}",
                type = parameters.EventType,
                entityId = transactionId,
                createdAt,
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
        }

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

            // Support direct payment/refund/chargeback/payment-link object payloads as well as Next-Gen event envelopes
            if (string.Equals(webhookEvent.Resource, "payment", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(webhookEvent.Resource, "refund", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(webhookEvent.Resource, "chargeback", StringComparison.OrdinalIgnoreCase))
            {
                var directEntity = JsonSerializer.Deserialize<MolliePaymentResponse>(payload, MollieJsonOptions.Default);
                if (directEntity is null || string.IsNullOrWhiteSpace(directEntity.Id))
                {
                    return WebhookProcessingResult.Failure("Invalid Mollie webhook entity payload.");
                }

                return MapPaymentToWebhookResult(directEntity, eventIdOverride: null, eventTypeHint: null);
            }

            if (string.Equals(webhookEvent.Resource, "payment-link", StringComparison.OrdinalIgnoreCase))
            {
                var directLink = JsonSerializer.Deserialize<MolliePaymentLinkResponse>(payload, MollieJsonOptions.Default);
                if (directLink is null || string.IsNullOrWhiteSpace(directLink.Id))
                {
                    return WebhookProcessingResult.Failure("Invalid Mollie payment link webhook payload.");
                }

                if (allowNetworkFetch && config is not null && IsValidMolliePaymentLinkId(directLink.Id))
                {
                    return await ProcessPaymentLinkWebhookAsync(
                        directLink.Id,
                        config,
                        eventIdOverride: null,
                        fallbackDescription: directLink.Description,
                        cancellationToken);
                }

                return WebhookProcessingResult.Failure("Unable to resolve Mollie payment link payments without API access.");
            }

            var embedded = webhookEvent.Embedded?.Entity;
            var isPaymentLinkEvent =
                string.Equals(webhookEvent.Type, "payment-link.paid", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(embedded?.Resource, "payment-link", StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(webhookEvent.EntityId) && IsValidMolliePaymentLinkId(webhookEvent.EntityId));

            if (isPaymentLinkEvent)
            {
                var paymentLinkId = !string.IsNullOrWhiteSpace(embedded?.Id) && IsValidMolliePaymentLinkId(embedded.Id)
                    ? embedded.Id
                    : webhookEvent.EntityId;

                if (allowNetworkFetch &&
                    config is not null &&
                    !string.IsNullOrWhiteSpace(paymentLinkId) &&
                    IsValidMolliePaymentLinkId(paymentLinkId))
                {
                    return await ProcessPaymentLinkWebhookAsync(
                        paymentLinkId,
                        config,
                        webhookEvent.Id,
                        embedded?.Description,
                        cancellationToken);
                }

                if (embedded is not null)
                {
                    if (string.IsNullOrWhiteSpace(embedded.Id))
                    {
                        embedded.Id = webhookEvent.EntityId;
                    }

                    return MapPaymentToWebhookResult(embedded, webhookEvent.Id, webhookEvent.Type);
                }
            }

            if (embedded is not null)
            {
                // Ensure ID is populated even if only present on the outer event envelope
                if (string.IsNullOrWhiteSpace(embedded.Id))
                {
                    embedded.Id = webhookEvent.EntityId;
                }

                if (IsChargeback(embedded, webhookEvent.Type))
                {
                    return MapChargebackToWebhookResult(embedded, webhookEvent);
                }

                return allowNetworkFetch && config is not null
                    ? await MapPaymentWithChargebacksAsync(embedded, config, webhookEvent.Id, webhookEvent.Type, cancellationToken)
                    : MapPaymentToWebhookResult(embedded, webhookEvent.Id, webhookEvent.Type);
            }

            // Thin Next-Gen chargeback event without embedded entity: fetch authoritative chargeback details when possible
            if (!string.IsNullOrWhiteSpace(webhookEvent.EntityId) &&
                IsValidMollieChargebackId(webhookEvent.EntityId) &&
                webhookEvent.Type?.StartsWith("chargeback.", StringComparison.OrdinalIgnoreCase) == true)
            {
                MolliePaymentResponse? chargebackEntity = null;
                if (allowNetworkFetch && config is not null)
                {
                    chargebackEntity = await FetchChargebackAsync(webhookEvent.EntityId, config, cancellationToken);
                    if (chargebackEntity is null)
                    {
                        // Without it nobody knows which payment lost its money. Mollie sends the event again.
                        return WebhookProcessingResult.Failure($"Failed to fetch Mollie chargeback '{webhookEvent.EntityId}'.");
                    }
                }

                chargebackEntity ??= new MolliePaymentResponse
                {
                    Resource = "chargeback",
                    Id = webhookEvent.EntityId
                };

                if (string.IsNullOrWhiteSpace(chargebackEntity.Resource))
                {
                    chargebackEntity.Resource = "chargeback";
                }

                if (string.IsNullOrWhiteSpace(chargebackEntity.Id))
                {
                    chargebackEntity.Id = webhookEvent.EntityId;
                }

                return MapChargebackToWebhookResult(chargebackEntity, webhookEvent);
            }

            // Thin Next-Gen refund failure: the refund ID is all that is needed to reverse the recorded refund
            if (webhookEvent.EntityId?.StartsWith("re_", StringComparison.Ordinal) == true &&
                IsFailedRefundStatus(DeriveRefundStatusFromEventType(webhookEvent.Type)))
            {
                return MapPaymentToWebhookResult(
                    new MolliePaymentResponse { Resource = "refund", Id = webhookEvent.EntityId },
                    webhookEvent.Id,
                    webhookEvent.Type);
            }

            // Thin Next-Gen event without embedded entity: fetch authoritative payment from Mollie API
            if (allowNetworkFetch &&
                config is not null &&
                !string.IsNullOrWhiteSpace(webhookEvent.EntityId) &&
                IsValidMolliePaymentId(webhookEvent.EntityId))
            {
                var (fetchedPayment, fetchError, _, _) = await FetchPaymentAsync(webhookEvent.EntityId, config, cancellationToken);
                if (fetchedPayment is null)
                {
                    return WebhookProcessingResult.Failure(
                        fetchError ?? $"Failed to fetch Mollie payment '{webhookEvent.EntityId}'.");
                }

                return await MapPaymentWithChargebacksAsync(fetchedPayment, config, webhookEvent.Id, webhookEvent.Type, cancellationToken);
            }

            return WebhookProcessingResult.Failure("Mollie webhook payload did not include a recognizable payment entity.");
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid JSON in Mollie webhook payload");
            return WebhookProcessingResult.Failure($"Invalid JSON in Mollie webhook payload: {ex.Message}");
        }
    }

    private async Task<WebhookProcessingResult> ProcessPaymentLinkWebhookAsync(
        string paymentLinkId,
        MollieConfiguration config,
        string? eventIdOverride,
        string? fallbackDescription,
        CancellationToken cancellationToken)
    {
        var (payments, fetchError, _) = await FetchPaymentLinkPaymentsAsync(paymentLinkId, config, cancellationToken);
        if (payments is null)
        {
            return WebhookProcessingResult.Failure(
                fetchError ?? $"Failed to fetch payments for Mollie payment link '{paymentLinkId}'.");
        }

        var selectedPayment = payments.FirstOrDefault(p =>
                                  string.Equals(p.Status, "paid", StringComparison.OrdinalIgnoreCase))
                              ?? payments.FirstOrDefault(p =>
                                  string.Equals(p.Status, "authorized", StringComparison.OrdinalIgnoreCase))
                              ?? payments.FirstOrDefault();

        if (selectedPayment is null)
        {
            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.Unknown,
                transactionId: paymentLinkId,
                invoiceId: TryExtractInvoiceIdFromDescription(fallbackDescription),
                eventId: !string.IsNullOrWhiteSpace(eventIdOverride)
                    ? eventIdOverride
                    : $"{paymentLinkId}:no_payments");
        }

        return await MapPaymentWithChargebacksAsync(
            selectedPayment,
            config,
            eventIdOverride,
            eventTypeHint: null,
            cancellationToken,
            fallbackInvoiceId: TryExtractInvoiceIdFromDescription(fallbackDescription));
    }

    /// <summary>
    /// Maps a payment with its refunds and its chargebacks. Mollie sends the same webhook for both.
    /// </summary>
    private async Task<WebhookProcessingResult> MapPaymentWithChargebacksAsync(
        MolliePaymentResponse payment,
        MollieConfiguration config,
        string? eventIdOverride,
        string? eventTypeHint,
        CancellationToken cancellationToken,
        Guid? fallbackInvoiceId = null)
    {
        var mapped = MapPaymentToWebhookResult(payment, eventIdOverride, eventTypeHint, fallbackInvoiceId);
        if (mapped.EventType == WebhookEventType.DisputeOpened && ParseMollieAmount(payment.AmountRefunded?.Value) is > 0m)
        {
            var refund = MapPaymentToWebhookResult(payment, eventIdOverride, "payment.refunded", fallbackInvoiceId);
            var withChargebacks = await AddChargebacksAsync(refund, payment, config, eventIdOverride, cancellationToken);
            // Without its chargebacks the payment stays an open dispute
            return withChargebacks is { Success: true, DisputeEntries: null } ? mapped : withChargebacks;
        }

        return await AddChargebacksAsync(mapped, payment, config, eventIdOverride, cancellationToken);
    }

    /// <summary>
    /// A payment that was charged back only has the total, so its chargebacks are read as well: each is reported under its
    /// own ID, the same one that chargeback events have, so no chargeback is ever recorded twice. A refund stays in the result.
    /// </summary>
    private async Task<WebhookProcessingResult> AddChargebacksAsync(
        WebhookProcessingResult mapped,
        MolliePaymentResponse payment,
        MollieConfiguration config,
        string? eventIdOverride,
        CancellationToken cancellationToken)
    {
        var isRefund = mapped.EventType is WebhookEventType.RefundCompleted or WebhookEventType.RefundFailed;
        // Mollie does not say whether a reversed chargeback leaves the total. The link tells that there was one.
        var isChargedBack = ParseMollieAmount(payment.AmountChargedBack?.Value) is > 0m ||
            ((isRefund || mapped.EventType == WebhookEventType.PaymentCompleted) && !string.IsNullOrWhiteSpace(payment.Links?.Chargebacks?.Href));
        if (!isChargedBack || payment.Id is not { Length: > 0 } paymentId)
        {
            return mapped;
        }

        var chargebacks = await FetchChargebacksAsync($"payments/{Uri.EscapeDataString(paymentId)}/chargebacks?limit=250", paymentId, config, cancellationToken);
        if (chargebacks is null)
        {
            return WebhookProcessingResult.Failure($"Failed to fetch the chargebacks of Mollie payment '{paymentId}'.");
        }

        var entries = chargebacks
            .Where(c => !string.IsNullOrWhiteSpace(c.Id))
            .Select(c => new WebhookDisputeEntry
            {
                DisputeId = c.Id!,
                Outcome = GetChargebackOutcome(c, eventType: null),
                Amount = ParseMollieAmount(c.Amount?.Value),
                CurrencyCode = c.Amount?.Currency,
                Reason = ExtractReason(c.Reason),
                OccurredAtUtc = ParseMollieTime(c.ReversedAt ?? c.CreatedAt)
            })
            .ToList();
        if (entries.Count == 0)
        {
            // Nobody can tell what happened to the money, so this stays an open dispute
            return mapped;
        }

        // A chargeback that comes or goes is a new event, also when the totals stay the same
        var chargebackState = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(',', entries.Select(e => $"{e.DisputeId}={e.Outcome}")))));
        if (isRefund)
        {
            return new WebhookProcessingResult
            {
                Success = true,
                EventType = mapped.EventType,
                TransactionId = mapped.TransactionId,
                OriginalTransactionId = mapped.OriginalTransactionId,
                InvoiceId = mapped.InvoiceId,
                Amount = mapped.Amount,
                CurrencyCode = mapped.CurrencyCode,
                IsCumulativeRefundAmount = mapped.IsCumulativeRefundAmount,
                RefundEntries = mapped.RefundEntries,
                EventId = !string.IsNullOrWhiteSpace(eventIdOverride) ? eventIdOverride : $"{mapped.EventId}:chargebacks:{chargebackState}",
                DisputeEntries = entries
            };
        }

        return new WebhookProcessingResult
        {
            Success = true,
            EventType = WebhookEventType.DisputeResolved,
            TransactionId = entries[0].DisputeId,
            OriginalTransactionId = paymentId,
            InvoiceId = mapped.InvoiceId,
            Amount = entries[0].Amount,
            CurrencyCode = entries[0].CurrencyCode ?? mapped.CurrencyCode,
            Reason = entries[0].Reason,
            DisputeOutcome = entries[0].Outcome,
            OccurredAtUtc = entries[0].OccurredAtUtc,
            EventId = !string.IsNullOrWhiteSpace(eventIdOverride) ? eventIdOverride : $"{paymentId}:chargebacks:{chargebackState}",
            DisputeEntries = entries
        };
    }

    private static bool IsChargeback(MolliePaymentResponse entity, string? eventType) =>
        string.Equals(entity.Resource, "chargeback", StringComparison.OrdinalIgnoreCase) ||
        eventType?.StartsWith("chargeback.", StringComparison.OrdinalIgnoreCase) == true;

    private static WebhookProcessingResult MapChargebackToWebhookResult(MolliePaymentResponse chargeback, MollieWebhookEvent webhookEvent)
    {
        var result = MapPaymentToWebhookResult(chargeback, webhookEvent.Id, webhookEvent.Type);
        result.OccurredAtUtc ??= ParseMollieTime(webhookEvent.CreatedAt);
        return result;
    }

    /// <summary>
    /// Mollie takes the money from the balance when it receives a chargeback, and gives it back when the chargeback is
    /// reversed. It has no state in between.
    /// </summary>
    private static string GetChargebackOutcome(MolliePaymentResponse chargeback, string? eventType) =>
        !string.IsNullOrWhiteSpace(chargeback.ReversedAt) ||
        string.Equals(eventType, "chargeback.reversed", StringComparison.OrdinalIgnoreCase)
            ? "won"
            : "lost";

    private static DateTime? ParseMollieTime(string? time) =>
        DateTime.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;

    private static WebhookProcessingResult MapPaymentToWebhookResult(
        MolliePaymentResponse payment,
        string? eventIdOverride,
        string? eventTypeHint,
        Guid? fallbackInvoiceId = null)
    {
        // 1. Next-Gen chargeback entity (chargeback.received / chargeback.reversed)
        if (IsChargeback(payment, eventTypeHint))
        {
            var chargebackId = !string.IsNullOrWhiteSpace(payment.Id) ? payment.Id : payment.PaymentId;
            if (string.IsNullOrWhiteSpace(chargebackId))
            {
                return WebhookProcessingResult.Failure("Mollie chargeback webhook payload did not contain a chargeback ID.");
            }

            var outcome = GetChargebackOutcome(payment, eventTypeHint);
            var disputeInvoiceId = TryExtractInvoiceId(payment.Metadata)
                ?? TryExtractInvoiceIdFromDescription(payment.Description)
                ?? fallbackInvoiceId;
            var disputeAmount = ParseMollieAmount(payment.Amount?.Value);
            var disputeCurrency = payment.Amount?.Currency;
            var disputeReason = ExtractReason(payment.Reason);
            var disputeEventId = !string.IsNullOrWhiteSpace(eventIdOverride)
                ? eventIdOverride
                : $"{chargebackId}:{(outcome == "won" ? "reversed" : "received")}";

            var chargebackResult = WebhookProcessingResult.Successful(
                eventType: WebhookEventType.DisputeResolved,
                transactionId: chargebackId,
                invoiceId: disputeInvoiceId,
                amount: disputeAmount,
                eventId: disputeEventId,
                currencyCode: disputeCurrency,
                originalTransactionId: !string.IsNullOrWhiteSpace(payment.PaymentId) ? payment.PaymentId : null,
                reason: disputeReason,
                disputeOutcome: outcome);
            // When the chargeback got to this state, so that an event that arrives late does not undo a newer one
            chargebackResult.OccurredAtUtc = ParseMollieTime(outcome == "won" ? payment.ReversedAt : payment.CreatedAt);
            return chargebackResult;
        }

        // 2. Next-Gen refund entity (resource == "refund", id = re_*, paymentId = tr_*)
        if (string.Equals(payment.Resource, "refund", StringComparison.OrdinalIgnoreCase))
        {
            var refundId = payment.Id;
            if (string.IsNullOrWhiteSpace(refundId))
            {
                return WebhookProcessingResult.Failure("Mollie refund webhook payload did not contain a refund ID.");
            }

            var refundStatus = !string.IsNullOrWhiteSpace(payment.Status)
                ? payment.Status.Trim().ToLowerInvariant()
                : DeriveRefundStatusFromEventType(eventTypeHint);
            var isCompletedRefund = refundStatus is "queued" or "pending" or "processing" or "refunded";
            var refundInvoiceId = TryExtractInvoiceId(payment.Metadata)
                ?? TryExtractInvoiceIdFromDescription(payment.Description)
                ?? fallbackInvoiceId;
            var refundAmount = ParseMollieAmount(payment.Amount?.Value);
            var refundCurrency = payment.Amount?.Currency;
            var refundEventId = !string.IsNullOrWhiteSpace(eventIdOverride)
                ? eventIdOverride
                : $"{refundId}:{refundStatus ?? "unknown"}";

            return WebhookProcessingResult.Successful(
                eventType: isCompletedRefund
                    ? WebhookEventType.RefundCompleted
                    : IsFailedRefundStatus(refundStatus) ? WebhookEventType.RefundFailed : WebhookEventType.Unknown,
                transactionId: refundId,
                invoiceId: refundInvoiceId,
                amount: refundAmount,
                eventId: refundEventId,
                currencyCode: refundCurrency,
                originalTransactionId: !string.IsNullOrWhiteSpace(payment.PaymentId) ? payment.PaymentId : null,
                isCumulativeRefundAmount: false);
        }

        // 3. Payment entity (classic id=tr_* fetch or Next-Gen payment.* event)
        var transactionId = !string.IsNullOrWhiteSpace(payment.PaymentId)
            ? payment.PaymentId
            : payment.Id;

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return WebhookProcessingResult.Failure("Mollie webhook payload did not contain a payment ID.");
        }

        var invoiceId = TryExtractInvoiceId(payment.Metadata)
            ?? TryExtractInvoiceIdFromDescription(payment.Description)
            ?? fallbackInvoiceId;
        var amount = ParseMollieAmount(payment.Amount?.Value);
        var currency = payment.Amount?.Currency;
        var amountChargedBack = ParseMollieAmount(payment.AmountChargedBack?.Value);
        var amountRefunded = ParseMollieAmount(payment.AmountRefunded?.Value);
        var isExplicitRefundHint = !string.IsNullOrWhiteSpace(eventTypeHint) &&
                                   eventTypeHint.Contains("refund", StringComparison.OrdinalIgnoreCase);

        // On classic id=tr_* webhooks, check amountChargedBack > 0 before treating as duplicate PaymentCompleted
        if (!isExplicitRefundHint && amountChargedBack is > 0m)
        {
            var chargedBackCurrency = payment.AmountChargedBack?.Currency ?? currency;
            var chargedBackValueText = payment.AmountChargedBack?.Value;
            var chargebackEventId = !string.IsNullOrWhiteSpace(eventIdOverride)
                ? eventIdOverride
                : !string.IsNullOrWhiteSpace(chargedBackValueText)
                    ? $"{transactionId}:chargeback:{chargedBackValueText}"
                    : $"{transactionId}:chargeback";

            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.DisputeOpened,
                transactionId: transactionId,
                invoiceId: invoiceId,
                amount: amountChargedBack,
                eventId: chargebackEventId,
                currencyCode: chargedBackCurrency,
                originalTransactionId: transactionId);
        }

        var isRefundEvent = isExplicitRefundHint || amountRefunded is > 0m;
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

    private static string? DeriveRefundStatusFromEventType(string? eventType)
    {
        if (string.IsNullOrWhiteSpace(eventType))
        {
            return null;
        }

        return eventType.Trim().ToLowerInvariant() switch
        {
            "refund.queued" => "queued",
            "refund.pending" => "pending",
            "refund.processing" => "processing",
            "refund.refunded" or "refund.created" => "refunded",
            "refund.failed" => "failed",
            "refund.canceled" or "refund.cancelled" => "canceled",
            _ => null
        };
    }

    /// <summary>
    /// Mollie reports refund progress only by re-sending the payment ID, so failed refunds have to be looked for.
    /// Walks from the newest refund and stops at the first one created outside Merchello that did not fail,
    /// because that one still has to be recorded from amountRefunded.
    /// </summary>
    private static List<MollieRefundResponse> FindFailedRefundsToReport(MolliePaymentResponse payment)
    {
        if (payment.Embedded?.Refunds is not { Count: > 0 } refunds ||
            ParseMollieAmount(payment.AmountChargedBack?.Value) is > 0m)
        {
            return [];
        }

        List<MollieRefundResponse> failed = [];
        foreach (var refund in refunds.OrderByDescending(r => r.CreatedAt, StringComparer.Ordinal))
        {
            if (IsFailedRefundStatus(refund.Status) && !string.IsNullOrWhiteSpace(refund.Id))
            {
                failed.Add(refund);
            }
            else if (!IsMerchelloRefund(refund))
            {
                break;
            }
        }

        return failed;
    }

    private static bool IsFailedRefundStatus(string? status) =>
        status?.Trim().ToLowerInvariant() is "failed" or "canceled" or "cancelled";

    private static bool IsMerchelloRefund(MollieRefundResponse refund) =>
        refund.Metadata is { ValueKind: JsonValueKind.Object } metadata &&
        metadata.TryGetProperty("source", out var source) &&
        source.ValueKind == JsonValueKind.String &&
        string.Equals(source.GetString(), "merchello", StringComparison.Ordinal);

    private static Dictionary<string, string> BuildRefundMetadata(Dictionary<string, string>? metadata) =>
        new(metadata ?? []) { ["source"] = "merchello" };

    // amountRemaining can exceed what the customer paid (Mollie allows goodwill refunds on top for some methods).
    private static decimal? ResolveFullRefundAmount(MolliePaymentResponse payment)
    {
        var remaining = ParseMollieAmount(payment.AmountRemaining?.Value);
        if (ParseMollieAmount(payment.Amount?.Value) is not { } paid)
        {
            return remaining;
        }

        var unrefunded = paid - (ParseMollieAmount(payment.AmountRefunded?.Value) ?? 0m);
        return remaining.HasValue ? Math.Min(remaining.Value, unrefunded) : unrefunded;
    }

    private static bool IsMoneyTaken(MolliePaymentResponse payment) =>
        payment.Status?.Trim().ToLowerInvariant() is "paid" or "authorized" or "pending";

    private static bool IsUnconfirmedLookupStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests ||
        (int)statusCode >= 500;

    private async Task<(MolliePaymentResponse? Payment, string? ErrorMessage, string? ErrorCode, bool IsUnconfirmed)> FetchPaymentAsync(
        string paymentId,
        MollieConfiguration config,
        CancellationToken cancellationToken,
        bool embedRefunds = false)
    {
        var relativeUri = AppendTestModeQueryIfNeeded(
            $"payments/{Uri.EscapeDataString(paymentId)}{(embedRefunds ? "?embed=refunds" : string.Empty)}",
            config);
        using var httpRequest = CreateHttpRequest(HttpMethod.Get, relativeUri, config.ApiKey);
        using var response = await SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
            logger.LogWarning("Mollie payment lookup failed for {PaymentId}: {StatusCode} - {Error}",
                paymentId, response.StatusCode, errorMessage);
            return (null, errorMessage, errorCode, IsUnconfirmedLookupStatus(response.StatusCode));
        }

        var payment = JsonSerializer.Deserialize<MolliePaymentResponse>(responseBody, MollieJsonOptions.Default);
        if (payment is null)
        {
            return (null, "Mollie returned an empty payment response.", null, true);
        }

        return (payment, null, null, false);
    }

    private async Task<(MolliePaymentLinkResponse? PaymentLink, string? ErrorMessage, string? ErrorCode)> FetchPaymentLinkAsync(
        string paymentLinkId,
        MollieConfiguration config,
        CancellationToken cancellationToken)
    {
        var relativeUri = AppendTestModeQueryIfNeeded($"payment-links/{Uri.EscapeDataString(paymentLinkId)}", config);
        using var httpRequest = CreateHttpRequest(HttpMethod.Get, relativeUri, config.ApiKey);
        using var response = await SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
            logger.LogWarning("Mollie payment link lookup failed for {PaymentLinkId}: {StatusCode} - {Error}",
                paymentLinkId, response.StatusCode, errorMessage);
            return (null, errorMessage, errorCode);
        }

        var paymentLink = JsonSerializer.Deserialize<MolliePaymentLinkResponse>(responseBody, MollieJsonOptions.Default);
        if (paymentLink is null)
        {
            return (null, "Mollie returned an empty payment link response.", null);
        }

        return (paymentLink, null, null);
    }

    private async Task<MolliePaymentResponse?> FetchChargebackAsync(
        string chargebackId,
        MollieConfiguration config,
        CancellationToken cancellationToken) =>
        (await FetchChargebacksAsync("chargebacks?limit=250", chargebackId, config, cancellationToken))?
        .FirstOrDefault(c => string.Equals(c.Id, chargebackId, StringComparison.Ordinal));

    /// <returns>Null when Mollie could not be read.</returns>
    private async Task<List<MolliePaymentResponse>?> FetchChargebacksAsync(
        string uri,
        string resourceId,
        MollieConfiguration config,
        CancellationToken cancellationToken)
    {
        try
        {
            var relativeUri = AppendTestModeQueryIfNeeded(uri, config);
            using var httpRequest = CreateHttpRequest(HttpMethod.Get, relativeUri, config.ApiKey);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, _) = ParseErrorResponse(responseBody, response.StatusCode);
                logger.LogWarning(
                    "Mollie chargebacks lookup failed while resolving {ResourceId}: {StatusCode} - {Error}",
                    resourceId,
                    response.StatusCode,
                    errorMessage);
                return null;
            }

            var list = JsonSerializer.Deserialize<MolliePaymentListResponse>(responseBody, MollieJsonOptions.Default);
            return list?.Embedded?.Chargebacks ?? [];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch Mollie chargeback details for {ResourceId}.", resourceId);
            return null;
        }
    }

    private async Task<(List<MolliePaymentResponse>? Payments, string? ErrorMessage, string? ErrorCode)> FetchPaymentLinkPaymentsAsync(
        string paymentLinkId,
        MollieConfiguration config,
        CancellationToken cancellationToken)
    {
        var relativeUri = AppendTestModeQueryIfNeeded($"payment-links/{Uri.EscapeDataString(paymentLinkId)}/payments", config);
        using var httpRequest = CreateHttpRequest(HttpMethod.Get, relativeUri, config.ApiKey);
        using var response = await SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
            logger.LogWarning("Mollie payment link payments lookup failed for {PaymentLinkId}: {StatusCode} - {Error}",
                paymentLinkId, response.StatusCode, errorMessage);
            return (null, errorMessage, errorCode);
        }

        var list = JsonSerializer.Deserialize<MolliePaymentListResponse>(responseBody, MollieJsonOptions.Default);
        return (list?.Embedded?.Payments ?? [], null, null);
    }

    private HttpClient GetHttpClient() =>
        httpClientFactory?.CreateClient(HttpClientName) ?? FallbackHttpClient.Value;

    private static HttpRequestMessage CreateHttpRequest(
        HttpMethod method,
        string relativeUri,
        string apiKey,
        string? jsonBody = null,
        string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(method, new Uri(BaseUri, relativeUri));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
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

    private MollieAmount BuildMollieAmount(decimal amount, string currencyCode)
    {
        var normalizedCurrency = currencyCode.Trim().ToUpperInvariant();
        var decimalPlaces = Math.Clamp(currencyService.GetCurrency(normalizedCurrency).DecimalPlaces, 0, 6);
        var rounded = currencyService.Round(amount, normalizedCurrency);

        return new MollieAmount
        {
            Currency = normalizedCurrency,
            Value = rounded.ToString($"F{decimalPlaces}", CultureInfo.InvariantCulture)
        };
    }

    private List<MolliePaymentLine> BuildMollieLines(PaymentRequest request)
    {
        var currencyCode = request.Currency;
        var amount = currencyService.Round(request.Amount, currencyCode);
        var orderLines = request.OrderLines;

        // Order lines are absent for part payments (deposits, gift card remainders), but Klarna requires lines
        // that add up to the payment amount, so those are sent as a single line.
        if (orderLines is not { Count: > 0 } || orderLines.Sum(l => l.TotalAmount) != amount)
        {
            return [BuildSingleMollieLine(request, amount)];
        }

        var lines = new List<MolliePaymentLine>(orderLines.Count);
        foreach (var line in orderLines)
        {
            var normalizedType = !string.IsNullOrWhiteSpace(line.Type) &&
                                 SupportedMollieLineTypes.Contains(line.Type.Trim())
                ? line.Type.Trim().ToLowerInvariant()
                : "physical";

            lines.Add(new MolliePaymentLine
            {
                Type = normalizedType,
                Description = TruncateDescription(string.IsNullOrWhiteSpace(line.Name) ? "Item" : line.Name),
                Quantity = Math.Max(1, line.Quantity),
                UnitPrice = BuildMollieAmount(line.UnitPrice, currencyCode),
                TotalAmount = BuildMollieAmount(line.TotalAmount, currencyCode),
                VatRate = FormatMollieVatRate(line.TaxRate),
                VatAmount = BuildMollieVatAmount(line.TotalAmount, line.TaxRate, currencyCode),
                Sku = TruncateSku(line.Sku)
            });
        }

        return lines;
    }

    private MolliePaymentLine BuildSingleMollieLine(PaymentRequest request, decimal amount)
    {
        decimal? vatRate = request.TaxAmount is { } tax && tax > 0m && tax < amount
            ? Math.Round(tax / (amount - tax) * 100m, 2, MidpointRounding.AwayFromZero)
            : null;

        return new MolliePaymentLine
        {
            Type = "physical",
            Description = TruncateDescription(string.IsNullOrWhiteSpace(request.Description) ? "Order" : request.Description),
            Quantity = 1,
            UnitPrice = BuildMollieAmount(amount, request.Currency),
            TotalAmount = BuildMollieAmount(amount, request.Currency),
            VatRate = vatRate.HasValue ? FormatMollieVatRate(vatRate.Value) : null,
            VatAmount = vatRate.HasValue ? BuildMollieVatAmount(amount, vatRate.Value, request.Currency) : null
        };
    }

    // Mollie documents rates with 2 decimals only, such as "21.00", and does not say whether it takes more
    private static decimal RoundMollieVatRate(decimal vatRate) => Math.Round(vatRate, 2, MidpointRounding.AwayFromZero);

    private static string FormatMollieVatRate(decimal vatRate) =>
        RoundMollieVatRate(vatRate).ToString("F2", CultureInfo.InvariantCulture);

    /// <summary>
    /// Mollie refuses a vatAmount other than totalAmount × (vatRate / (100 + vatRate)), so it is worked out from the rate that
    /// is sent. It can differ a little from the tax on the invoice, for a rate such as 8.875. The amount to pay does not change.
    /// https://docs.mollie.com/reference/create-payment
    /// </summary>
    private MollieAmount BuildMollieVatAmount(decimal totalAmount, decimal vatRate, string currencyCode)
    {
        var rate = RoundMollieVatRate(vatRate);
        return BuildMollieAmount(totalAmount * rate / (100m + rate), currencyCode);
    }

    private static string? TruncateSku(string? sku)
    {
        var trimmed = sku?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        return trimmed.Length > MaxSkuLength ? trimmed[..MaxSkuLength] : trimmed;
    }

    // Mollie rejects the whole payment when the optional phone number is not E.164.
    private static string? NormalizePhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
        {
            return null;
        }

        var normalized = string.Concat(phone.Where(c => c == '+' || char.IsAsciiDigit(c)));
        return Regex.IsMatch(normalized, "^\\+[1-9][0-9]{6,14}$", RegexOptions.CultureInvariant) ? normalized : null;
    }

    private static MollieAddress? BuildMollieBillingAddress(PaymentRequest request)
    {
        var (givenName, familyName) = SplitCustomerName(request.CustomerName);
        var email = string.IsNullOrWhiteSpace(request.CustomerEmail) ? null : request.CustomerEmail.Trim();
        var phone = NormalizePhone(request.BillingPhone);
        var streetAndNumber = string.IsNullOrWhiteSpace(request.BillingAddressOne) ? null : request.BillingAddressOne.Trim();
        var streetAdditional = string.IsNullOrWhiteSpace(request.BillingAddressTwo) ? null : request.BillingAddressTwo.Trim();
        var postalCode = string.IsNullOrWhiteSpace(request.BillingPostalCode) ? null : request.BillingPostalCode.Trim();
        var city = string.IsNullOrWhiteSpace(request.BillingTownCity) ? null : request.BillingTownCity.Trim();
        var region = string.IsNullOrWhiteSpace(request.BillingRegionCode) ? null : request.BillingRegionCode.Trim();
        var country = string.IsNullOrWhiteSpace(request.BillingCountryCode) ? null : request.BillingCountryCode.Trim().ToUpperInvariant();

        if (givenName is null &&
            familyName is null &&
            email is null &&
            phone is null &&
            streetAndNumber is null &&
            streetAdditional is null &&
            postalCode is null &&
            city is null &&
            region is null &&
            country is null)
        {
            return null;
        }

        return new MollieAddress
        {
            GivenName = givenName,
            FamilyName = familyName,
            Email = email,
            Phone = phone,
            StreetAndNumber = streetAndNumber,
            StreetAdditional = streetAdditional,
            PostalCode = postalCode,
            City = city,
            Region = region,
            Country = country
        };
    }

    private static (string? GivenName, string? FamilyName) SplitCustomerName(string? customerName)
    {
        if (string.IsNullOrWhiteSpace(customerName))
        {
            return (null, null);
        }

        var trimmed = customerName.Trim();
        var spaceIndex = trimmed.IndexOf(' ');
        if (spaceIndex <= 0)
        {
            // Klarna requires both names, so a single name is used for each.
            return (trimmed, trimmed);
        }

        var givenName = trimmed[..spaceIndex].Trim();
        var familyName = trimmed[(spaceIndex + 1)..].Trim();
        return (
            string.IsNullOrEmpty(givenName) ? null : givenName,
            string.IsNullOrEmpty(familyName) ? null : familyName);
    }

    private static string BuildPaymentLinkDescription(string? rawDescription, Guid invoiceId)
    {
        if (string.IsNullOrWhiteSpace(rawDescription))
        {
            return TruncateDescription($"Invoice #{invoiceId}");
        }

        var trimmed = rawDescription.Trim();
        if (invoiceId == Guid.Empty || TryExtractInvoiceIdFromDescription(trimmed) == invoiceId)
        {
            return TruncateDescription(trimmed);
        }

        var suffix = $" [{invoiceId:N}]";
        var maxPrefixLength = 255 - suffix.Length;
        var prefix = trimmed.Length > maxPrefixLength
            ? trimmed[..maxPrefixLength].TrimEnd()
            : trimmed;
        return $"{prefix}{suffix}";
    }

    private static string TruncateDescription(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= 255 ? trimmed : trimmed[..255];
    }

    private static bool IsOAuthOrOrgAccessToken(string apiKey) =>
        !apiKey.StartsWith("test_", StringComparison.OrdinalIgnoreCase) &&
        !apiKey.StartsWith("live_", StringComparison.OrdinalIgnoreCase);

    private static string AppendTestModeQueryIfNeeded(string relativeUri, MollieConfiguration config)
    {
        if (!IsOAuthOrOrgAccessToken(config.ApiKey) || !config.IsTestMode)
        {
            return relativeUri;
        }

        var separator = relativeUri.Contains('?') ? "&" : "?";
        return $"{relativeUri}{separator}testmode=true";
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

    private static Guid? TryExtractInvoiceIdFromDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        try
        {
            var match = DescriptionGuidRegex.Match(description);
            if (match.Success && Guid.TryParse(match.Value, out var parsed))
            {
                return parsed;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Defensive timeout guard on untrusted descriptions
        }

        return null;
    }

    private static string? ExtractReason(JsonElement? reason)
    {
        if (reason is not { } element)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString()?.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            string? code = null;
            string? description = null;
            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                if (string.Equals(prop.Name, "code", StringComparison.OrdinalIgnoreCase))
                {
                    code = prop.Value.GetString()?.Trim();
                }
                else if (string.Equals(prop.Name, "description", StringComparison.OrdinalIgnoreCase))
                {
                    description = prop.Value.GetString()?.Trim();
                }
            }

            if (!string.IsNullOrEmpty(code) && !string.IsNullOrEmpty(description))
            {
                return $"{code}: {description}";
            }

            return !string.IsNullOrEmpty(description) ? description : code;
        }

        return null;
    }

    private static bool IsValidMolliePaymentId(string paymentId) =>
        IsValidMollieResourceId(paymentId, "tr_");

    private static bool IsValidMolliePaymentLinkId(string paymentLinkId) =>
        IsValidMollieResourceId(paymentLinkId, "pl_");

    private static bool IsValidMollieChargebackId(string chargebackId) =>
        IsValidMollieResourceId(chargebackId, "chb_");

    private static bool IsValidMollieResourceId(string resourceId, string prefix)
    {
        if (string.IsNullOrWhiteSpace(resourceId) ||
            !resourceId.StartsWith(prefix, StringComparison.Ordinal) ||
            resourceId.Length <= prefix.Length ||
            resourceId.Length > 64)
        {
            return false;
        }

        foreach (var ch in resourceId)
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
        if (string.IsNullOrWhiteSpace(signatureHeader))
        {
            return false;
        }

        var expectedHash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(signingSecret),
            Encoding.UTF8.GetBytes(payload));
        var expectedHex = Convert.ToHexString(expectedHash).ToLowerInvariant();

        var candidates = signatureHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var candidate in candidates)
        {
            var provided = candidate;
            if (provided.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
            {
                provided = provided["sha256=".Length..].Trim();
            }

            if (string.IsNullOrEmpty(provided))
            {
                continue;
            }

            if (FixedTimeEqualsUtf8(provided.ToLowerInvariant(), expectedHex))
            {
                return true;
            }
        }

        return false;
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

    /// <summary>
    /// Validates the signed Next-Gen body is JSON whose <c>createdAt</c> (when present) parses and is not implausibly
    /// far in the future. <c>createdAt</c> is the event creation time and never changes across Mollie's retries
    /// (10 attempts over ~26 hours), so its age is deliberately not limited: replays are stopped by event-id dedupe.
    /// </summary>
    private static bool IsValidJsonWithPlausibleTimestamp(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("createdAt", out var createdAtEl) &&
                createdAtEl.ValueKind == JsonValueKind.String)
            {
                var createdAtText = createdAtEl.GetString();
                if (!string.IsNullOrWhiteSpace(createdAtText))
                {
                    if (!DateTimeOffset.TryParse(
                            createdAtText,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                            out var createdAt))
                    {
                        return false;
                    }

                    if (createdAt - DateTimeOffset.UtcNow > MaxWebhookTimestampFutureSkew)
                    {
                        return false;
                    }
                }
            }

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
        string CaptureMode,
        bool IsTestMode);
}
