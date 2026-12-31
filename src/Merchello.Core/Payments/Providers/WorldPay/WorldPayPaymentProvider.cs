using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Providers.WorldPay.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Payments.Providers.WorldPay;

/// <summary>
/// WorldPay payment provider using the Access Worldpay platform (REST API).
/// Supports credit cards via Checkout SDK (hosted fields) with 3D Secure 2, Apple Pay, and Google Pay.
/// See: https://docs.worldpay.com/access/products/payments
/// </summary>
/// <remarks>
/// Configuration required:
/// - serviceKey: Basic Auth username (from Implementation Manager)
/// - clientKey: Basic Auth password (from Implementation Manager)
/// - merchantEntity: Entity for billing/reporting
/// - merchantId: AccessCheckoutIdentity for Checkout SDK
/// - captureMode: automatic (default) or manual
/// - mismatchAction: accept (default), cancelSecurityCode or cancelAny, for automatic capture
/// - appleMerchantId / applePayMerchantCertPem / applePayMerchantKeyPem: (Optional) Apple Pay mTLS setup
/// - googleMerchantId / googlePayBusinessMerchantId: (Optional) Google Pay setup
///
/// Webhook endpoint: /umbraco/merchello/webhooks/payments/worldpay
/// Required webhook events: authorized, sentForSettlement, sentForRefund, cancelled, refused, error, expired, chargedBack, refundFailed
/// </remarks>
public partial class WorldPayPaymentProvider : PaymentProviderBase
{
    private static readonly Lazy<HttpClient> FallbackHttpClient = new(() => new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        UseProxy = false,
        Proxy = null,
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    });

    private const string JsonMediaType = "application/json";
    private const string PaymentsPath = "api/payments";
    private const string PaymentQueriesPath = "paymentQueries/payments";
    private const string PaymentQueriesMediaType = "application/vnd.worldpay.payment-queries-v1.hal+json";
    private const string DeviceDataStep = "3dsDeviceData";
    private const string ChallengeStep = "3dsChallenges";
    private const string DefaultChallengeWindowSize = "390x400";
    private const string WorldPayPaymentAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/worldpay-payment-adapter.js";
    private const string WorldPayExpressAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/worldpay-express-adapter.js";
    private const string ApiVersion = "2024-06-01";
    private const int MaxNarrativeLength = 24;
    private const string UnknownRefundMessage =
        "WorldPay did not confirm the refund, but may have made it. Check the payment in WorldPay before you try again.";
    private const string NoLinkMessage =
        "WorldPay did not give Merchello access to this payment, and nothing was changed. Try again in a few minutes, or use the WorldPay dashboard and record it here by hand.";

    private static readonly TimeSpan PaymentQueryTimeout = TimeSpan.FromSeconds(10);

    // Clock-skew allowance for the far-future sanity check on a signed webhook's eventTimestamp.
    private static readonly TimeSpan MaxWebhookTimestampFutureSkew = TimeSpan.FromMinutes(15);

    private const string CardIconSvg = """<svg viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg"><rect x="2" y="5" width="20" height="14" rx="2" stroke="currentColor" stroke-width="1.5"/><path d="M2 9h20" stroke="currentColor" stroke-width="1.5"/><rect x="5" y="13" width="5" height="2" rx="0.5" fill="currentColor" opacity="0.5"/></svg>""";

    private readonly ILogger<WorldPayPaymentProvider> _logger;
    private readonly ICurrencyService? _currencyService;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly IOptions<MerchelloSettings>? _merchelloSettings;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService;
    private readonly IServiceScopeFactory? _serviceScopeFactory;

    private sealed record WorldPayConfig(
        Uri? BaseAddress,
        string? BasicAuthCredentials,
        string? WebhookSecret,
        string? MerchantEntity,
        string? MerchantId,
        string? AppleMerchantId,
        string? AppleMerchantDomain,
        string? ApplePayMerchantCertPem,
        string? ApplePayMerchantKeyPem,
        string? GoogleMerchantId,
        string? GooglePayBusinessMerchantId,
        string? NarrativeLine1,
        string DefaultCurrency,
        string CaptureMode,
        string? MismatchAction,
        string? CountryCode,
        bool IsTestMode)
    {
        public bool IsConfigured => BaseAddress is not null && !string.IsNullOrEmpty(BasicAuthCredentials);
        public bool IsManualCapture => string.Equals(CaptureMode, "manual", StringComparison.OrdinalIgnoreCase);
        public bool CancelsOnAddressMismatch => string.Equals(MismatchAction, "cancelAny", StringComparison.OrdinalIgnoreCase);
        public bool CancelsOnSecurityCodeMismatch =>
            CancelsOnAddressMismatch || string.Equals(MismatchAction, "cancelSecurityCode", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Outcome of a call that can charge the shopper. <see cref="ErrorMessage"/> is null only when the payment
    /// succeeded or needs another 3DS step.
    /// </summary>
    private sealed record PaymentCallResult(
        WorldPayPaymentResponse? Payment,
        string? ErrorMessage = null,
        string? ErrorCode = null,
        bool IsOutcomeUnknown = false,
        bool IsDefinitive = false);

    private volatile WorldPayConfig? _config;

    /// <summary>
    /// Optional internal test seam for creating the mTLS HttpClient used in Apple Pay merchant validation.
    /// </summary>
    internal Func<X509Certificate2, HttpClient>? ApplePayMtlsClientFactory { get; set; }

    [ActivatorUtilitiesConstructor]
    public WorldPayPaymentProvider(
        ILogger<WorldPayPaymentProvider> logger,
        ICurrencyService? currencyService = null,
        IHttpClientFactory? httpClientFactory = null,
        IOptions<MerchelloSettings>? merchelloSettings = null,
        IServiceScopeFactory? serviceScopeFactory = null)
    {
        _logger = logger;
        _currencyService = currencyService;
        _httpClientFactory = httpClientFactory;
        _merchelloSettings = merchelloSettings;
        _serviceScopeFactory = serviceScopeFactory;
    }

    public WorldPayPaymentProvider(
        ILogger<WorldPayPaymentProvider> logger,
        ICurrencyService? currencyService,
        IHttpClientFactory? httpClientFactory,
        IOptions<MerchelloSettings>? merchelloSettings,
        IMerchelloStoreSettingsService? storeSettingsService,
        IServiceScopeFactory? serviceScopeFactory = null)
    {
        _logger = logger;
        _currencyService = currencyService;
        _httpClientFactory = httpClientFactory;
        _merchelloSettings = merchelloSettings;
        _storeSettingsService = storeSettingsService;
        _serviceScopeFactory = serviceScopeFactory;
    }

    /// <summary>
    /// Whether the provider is configured in test mode.
    /// </summary>
    public bool IsTestMode => _config?.IsTestMode ?? Configuration?.IsTestMode ?? true;

    /// <inheritdoc />
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = "worldpay",
        DisplayName = "WorldPay",
        Icon = "icon-credit-card",
        IconHtml = ProviderBrandLogoCatalog.WorldPay,
        Description = "Accept payments via WorldPay. Supports credit cards with 3D Secure, Apple Pay, and Google Pay.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SetupInstructions = """
            ## WorldPay Setup Instructions

            ### 1. Contact WorldPay

            1. Contact your WorldPay Implementation Manager to get Access Worldpay credentials
            2. You will receive:
               - **Service Key** (username for API authentication)
               - **Client Key** (password for API authentication)
               - **Merchant Entity** (for billing and reporting)
               - **AccessCheckoutIdentity** (Merchant ID for the Checkout SDK)

            ### 2. Configure API Credentials

            Enter the credentials provided by your Implementation Manager:
            - **Service Key**: Your API username
            - **Client Key**: Your API password (sensitive)
            - **Merchant Entity**: Your entity for billing/reporting (e.g., "default")
            - **Merchant ID**: Your AccessCheckoutIdentity for the Checkout SDK
            - **Capture Mode**: Automatic (Authorize & Settle) or Manual (Authorize Only)

            Ask your Implementation Manager to confirm that your account can use the **Payments API** (`/api/payments`, version `2024-06-01`) with integrated 3D Secure.

            Automatic capture takes a payment the bank approved even when the security code or address does not match, as WorldPay recommends. To cancel those payments instead, change **If Card Details Do Not Match**. Address checks often fail for genuine shoppers, especially outside the UK and US.

            ### 3. Configure Webhooks

            Contact your Implementation Manager to configure webhooks:
            1. Provide your webhook URL:
               ```
               https://your-site.com/umbraco/merchello/webhooks/payments/worldpay
               ```
            2. Request these events be enabled:
               - `authorized` - Payment authorized
               - `sentForSettlement` - Payment submitted for settlement
               - `sentForRefund` - Refund submitted
               - `cancelled` - Authorization cancelled
               - `refused` - Payment declined
               - `error` - Payment not completed
               - `expired` - Authorization expired before it was captured
               - `chargedBack` - Payment charged back: the money went back to the shopper
               - `refundFailed` - Refund unsuccessful
            3. Enter your **Webhook Secret** for `Event-Signature` (`{keyId}/SHA256/{hex}`) HMAC verification

            ### 4. Enable Apple Pay (Optional)

            Apple Pay requires direct mTLS merchant session validation with Apple:
            1. Create an Apple Merchant ID at developer.apple.com
            2. Create a Payment Processing Certificate using the CSR from your WorldPay Implementation Manager
            3. Create an Apple Pay Merchant Identity Certificate and export both certificate and private key in PEM format
            4. Register and verify your domain with Apple
            5. Enter your **Apple Pay Merchant ID**, **Apple Pay Merchant Domain**, **Merchant Identity Certificate (PEM)**, and **Private Key (PEM)**

            ### 5. Enable Google Pay (Optional)

            Google Pay setup:
            1. Request Google Pay enablement from your Implementation Manager to receive your **Google Pay Gateway Merchant ID**
            2. For production, register in the Google Pay & Wallet Console and enter your **Google Pay Business Merchant ID**

            ### 6. DNS Whitelisting

            Whitelist the following URLs (NOT IP addresses):
            - Testing: `https://try.access.worldpay.com/`
            - Production: `https://access.worldpay.com/`

            ### 7. Test Card Numbers

            Every card payment goes through 3D Secure. Use any future expiry date and any 3-digit security code:

            | Card Number | Result |
            |-------------|--------|
            | `4000 0000 0000 2701` | Visa, paid without a 3D Secure challenge |
            | `5200 0000 0000 2235` | Mastercard, paid without a 3D Secure challenge |
            | `4000 0000 0000 2503` | Visa, 3D Secure challenge, then paid |
            | `4000 0000 0000 2925` | Visa, 3D Secure fails without a challenge |
            | `4000 0000 0000 2370` | Visa, 3D Secure challenge fails |
            | `4000 0000 0000 2990` | Visa, 3D Secure unavailable |

            To test a card the bank declines, use `4000 0000 0000 2701` with the billing name `REFUSED`.

            ### 8. Going Live

            1. Get production credentials from your Implementation Manager
            2. Create a new webhook endpoint for your production URL
            3. Update the configuration with production keys
            4. Uncheck **Test Mode** in the provider settings
            """
    };

    /// <inheritdoc />
    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "cards",
            DisplayName = "Credit/Debit Card",
            Icon = "icon-credit-card",
            IconHtml = CardIconSvg,
            CheckoutIconHtml = """<svg class="w-6 h-6" viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg"><rect x="2" y="5" width="20" height="14" rx="2" stroke="currentColor" stroke-width="1.5"/><path d="M2 9h20" stroke="currentColor" stroke-width="1.5"/><rect x="5" y="13" width="5" height="2" rx="0.5" fill="currentColor" opacity="0.5"/></svg>""",
            Description = "Pay with Visa, Mastercard, American Express, Discover, and more.",
            IntegrationType = PaymentIntegrationType.HostedFields,
            IsExpressCheckout = false,
            DefaultSortOrder = 10,
            MethodType = PaymentMethodTypes.Cards
        },
        new PaymentMethodDefinition
        {
            Alias = "applepay",
            DisplayName = "Apple Pay",
            Icon = "icon-apple",
            IconHtml = ProviderBrandLogoCatalog.ApplePay,
            Description = "Fast, secure checkout with Apple Pay.",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = true,
            DefaultSortOrder = 0,
            MethodType = PaymentMethodTypes.ApplePay
        },
        new PaymentMethodDefinition
        {
            Alias = "googlepay",
            DisplayName = "Google Pay",
            Icon = "icon-google",
            IconHtml = ProviderBrandLogoCatalog.GooglePay,
            Description = "Fast, secure checkout with Google Pay.",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = true,
            DefaultSortOrder = 1,
            MethodType = PaymentMethodTypes.GooglePay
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
                Key = "serviceKey",
                Label = "Service Key",
                Description = "Your API username provided by WorldPay Implementation Manager",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Your service key"
            },
            new()
            {
                Key = "clientKey",
                Label = "Client Key",
                Description = "Your API password provided by WorldPay Implementation Manager",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Your client key"
            },
            new()
            {
                Key = "merchantEntity",
                Label = "Merchant Entity",
                Description = "Your entity for billing and reporting",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "default"
            },
            new()
            {
                Key = "merchantId",
                Label = "Merchant ID (AccessCheckoutIdentity)",
                Description = "Your AccessCheckoutIdentity for the Checkout SDK",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "Your merchant ID"
            },
            new()
            {
                Key = "captureMode",
                Label = "Capture Mode",
                Description = "Whether payments settle automatically upon authorization or wait for manual capture",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "automatic",
                Options =
                [
                    new SelectOption { Value = "automatic", Label = "Automatic (Authorize & Settle)" },
                    new SelectOption { Value = "manual", Label = "Manual (Authorize Only)" }
                ]
            },
            new()
            {
                Key = "mismatchAction",
                Label = "If Card Details Do Not Match",
                Description = "What automatic capture does when the bank approves a payment but reports a wrong security code or address",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "accept",
                Options =
                [
                    new SelectOption { Value = "accept", Label = "Take the payment (recommended by WorldPay)" },
                    new SelectOption { Value = "cancelSecurityCode", Label = "Cancel if the security code is wrong" },
                    new SelectOption { Value = "cancelAny", Label = "Cancel if the security code or address is wrong" }
                ]
            },
            new()
            {
                Key = "narrativeLine1",
                Label = "Statement Descriptor",
                Description = "Text that appears on customer's statement (max 24 chars)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "Your Store Name"
            },
            new()
            {
                Key = "countryCode",
                Label = "Merchant Country Code",
                Description = "Optional ISO 3166-1 alpha-2 country override for wallets (e.g., GB, US)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "GB"
            },
            new()
            {
                Key = "appleMerchantId",
                Label = "Apple Pay Merchant ID",
                Description = "Optional: Your Apple Pay Merchant ID for Apple Pay support",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "merchant.com.yourcompany"
            },
            new()
            {
                Key = "appleMerchantDomain",
                Label = "Apple Pay Merchant Domain",
                Description = "Optional: Verified storefront domain for Apple Pay (defaults to Store WebsiteUrl host)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "shop.yourcompany.com"
            },
            new()
            {
                Key = "applePayMerchantCertPem",
                Label = "Apple Pay Merchant Identity Certificate (PEM)",
                Description = "Optional: PEM-encoded Apple Pay Merchant Identity Certificate for direct mTLS validation with Apple",
                FieldType = ConfigurationFieldType.Textarea,
                IsSensitive = true,
                IsRequired = false,
                Placeholder = "-----BEGIN CERTIFICATE-----"
            },
            new()
            {
                Key = "applePayMerchantKeyPem",
                Label = "Apple Pay Merchant Identity Private Key (PEM)",
                Description = "Optional: PEM-encoded private key matching the Apple Pay Merchant Identity Certificate",
                FieldType = ConfigurationFieldType.Textarea,
                IsSensitive = true,
                IsRequired = false,
                Placeholder = "-----BEGIN PRIVATE KEY-----"
            },
            new()
            {
                Key = "googleMerchantId",
                Label = "Google Pay Gateway Merchant ID",
                Description = "Optional: Your WorldPay Gateway Merchant ID for Google Pay tokenization",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "Your WorldPay Gateway Merchant ID"
            },
            new()
            {
                Key = "googlePayBusinessMerchantId",
                Label = "Google Pay Business Merchant ID",
                Description = "Optional: Your Google Pay & Wallet Console Merchant ID (required for PRODUCTION Google Pay)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "BCR2DN..."
            },
            new()
            {
                Key = "webhookSecret",
                Label = "Webhook Secret",
                Description = "Shared HMAC signing key used to authenticate incoming WorldPay Event-Signature webhooks",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = false,
                Placeholder = "Your webhook secret"
            },
            new()
            {
                Key = "defaultCurrency",
                Label = "Default Currency",
                Description = "Default currency code for payments (e.g., GBP, USD, EUR)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "GBP",
                Placeholder = "GBP"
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

        var serviceKey = configuration.GetValue("serviceKey")?.Trim();
        var clientKey = configuration.GetValue("clientKey")?.Trim();
        var webhookSecret = configuration.GetValue("webhookSecret")?.Trim();
        var isTestMode = configuration.IsTestMode;

        Uri? baseAddress = null;
        string? basicAuthCredentials = null;
        if (!string.IsNullOrEmpty(serviceKey) && !string.IsNullOrEmpty(clientKey))
        {
            baseAddress = new Uri(isTestMode
                ? "https://try.access.worldpay.com/"
                : "https://access.worldpay.com/");
            basicAuthCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{serviceKey}:{clientKey}"));
        }

        if (baseAddress is null && string.IsNullOrWhiteSpace(webhookSecret))
        {
            _config = null;
            return;
        }

        var defaultCurrency = configuration.GetValue("defaultCurrency")?.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(defaultCurrency))
        {
            defaultCurrency = "GBP";
        }

        var captureMode = configuration.GetValue("captureMode")?.Trim();
        if (string.IsNullOrWhiteSpace(captureMode))
        {
            captureMode = "automatic";
        }

        _config = new WorldPayConfig(
            BaseAddress: baseAddress,
            BasicAuthCredentials: basicAuthCredentials,
            WebhookSecret: webhookSecret,
            MerchantEntity: configuration.GetValue("merchantEntity")?.Trim(),
            MerchantId: configuration.GetValue("merchantId")?.Trim(),
            AppleMerchantId: configuration.GetValue("appleMerchantId")?.Trim(),
            AppleMerchantDomain: configuration.GetValue("appleMerchantDomain")?.Trim(),
            ApplePayMerchantCertPem: NormalizePem(configuration.GetValue("applePayMerchantCertPem")),
            ApplePayMerchantKeyPem: NormalizePem(configuration.GetValue("applePayMerchantKeyPem")),
            GoogleMerchantId: configuration.GetValue("googleMerchantId")?.Trim(),
            GooglePayBusinessMerchantId: configuration.GetValue("googlePayBusinessMerchantId")?.Trim(),
            NarrativeLine1: configuration.GetValue("narrativeLine1")?.Trim(),
            DefaultCurrency: defaultCurrency,
            CaptureMode: captureMode,
            MismatchAction: configuration.GetValue("mismatchAction")?.Trim(),
            CountryCode: configuration.GetValue("countryCode")?.Trim().ToUpperInvariant(),
            IsTestMode: isTestMode);
    }

    // =====================================================
    // Payment Flow
    // =====================================================

    /// <inheritdoc />
    public override Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is not { IsConfigured: true } || string.IsNullOrEmpty(config.MerchantId))
        {
            return Task.FromResult(PaymentSessionResult.Failed(
                "WorldPay is not configured. Please add your API credentials."));
        }

        if (request.Amount <= 0m)
        {
            return Task.FromResult(PaymentSessionResult.Failed("Payment amount must be greater than zero."));
        }

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return Task.FromResult(PaymentSessionResult.Failed("Currency code is required for WorldPay payment."));
        }

        var methodAlias = (request.MethodAlias ?? "cards").Trim().ToLowerInvariant();

        if (methodAlias is "applepay" or "googlepay")
        {
            return Task.FromResult(PaymentSessionResult.Failed(
                $"WorldPay '{methodAlias}' is an express-only wallet method and must be initiated via express checkout."));
        }

        if (methodAlias != "cards")
        {
            return Task.FromResult(PaymentSessionResult.Failed($"Unsupported WorldPay payment method: '{methodAlias}'."));
        }

        return Task.FromResult(PaymentSessionResult.HostedFields(
            providerAlias: Metadata.Alias,
            methodAlias: methodAlias,
            adapterUrl: WorldPayPaymentAdapterUrl,
            jsSdkUrl: config.IsTestMode
                ? "https://try.access.worldpay.com/access-checkout/v2/checkout.js"
                : "https://access.worldpay.com/access-checkout/v2/checkout.js",
            sdkConfig: new Dictionary<string, object>
            {
                ["merchantId"] = config.MerchantId,
                ["isTestMode"] = config.IsTestMode,
                ["amount"] = request.Amount,
                ["currency"] = request.Currency.Trim().ToUpperInvariant(),
                ["invoiceId"] = request.InvoiceId.ToString()
            },
            sessionId: request.InvoiceId.ToString()));
    }

    /// <inheritdoc />
    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            return PaymentResult.Failed("WorldPay is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.PaymentMethodToken))
        {
            return PaymentResult.Failed("Payment session href is required.");
        }

        if (!request.Amount.HasValue || request.Amount.Value <= 0m)
        {
            return PaymentResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.CurrencyCode))
        {
            return PaymentResult.Failed("Currency code is required for WorldPay payment.");
        }

        var isSent = false;
        try
        {
            var currency = request.CurrencyCode.Trim().ToUpperInvariant();
            var amountMinorUnits = ToMinorUnits(request.Amount.Value, currency);
            var chargedAmount = FromMinorUnits(amountMinorUnits, currency);
            var continuation = request.Metadata?.GetValueOrDefault("threeDSContinuation")?.Trim();

            PaymentCallResult call;
            string? transactionReference;
            if (!string.IsNullOrEmpty(continuation))
            {
                if (!TryReadContinuation(config, continuation, request.InvoiceId, amountMinorUnits, currency, out var step, out var linkData, out transactionReference))
                {
                    _logger.LogWarning("Rejected a WorldPay 3DS continuation that does not match invoice {InvoiceId}.", request.InvoiceId);
                    return PaymentResult.Failed("Your order changed during card verification. Please try again.", "3ds_continuation_invalid");
                }

                isSent = true;
                call = await SendPaymentCallAsync(
                    config,
                    BuildActionUrl(linkData, step),
                    step == DeviceDataStep
                        ? new { collectionReference = NullIfWhiteSpace(request.Metadata?.GetValueOrDefault("ddcCollectionReference")) }
                        : null,
                    request.InvoiceId,
                    transactionReference,
                    amountMinorUnits,
                    currency,
                    cancellationToken);
                // The link names the payment, so a refusal is about that very payment
                call = call with { IsDefinitive = call.IsDefinitive || call is { Payment: not null, IsOutcomeUnknown: false } };
            }
            else
            {
                var challengeReturnUrl = SanitizeThreeDsReturnUrl(request.Metadata?.GetValueOrDefault("returnUrl") ?? request.ReturnUrl);
                if (string.IsNullOrEmpty(challengeReturnUrl))
                {
                    _logger.LogWarning("WorldPay 3D Secure needs an HTTPS checkout URL. None could be resolved for invoice {InvoiceId}.", request.InvoiceId);
                    return PaymentResult.Failed("Card verification is not available on this site.", "3ds_return_url_missing");
                }

                transactionReference = BuildTransactionReference(request.InvoiceId, request.IdempotencyKey);
                isSent = true;
                call = await SendPaymentCallAsync(
                    config,
                    PaymentsPath,
                    CreatePaymentRequest(
                        config,
                        request.InvoiceId,
                        transactionReference,
                        method: "card",
                        new WorldPayPaymentInstrument
                        {
                            Type = "checkout",
                            SessionHref = request.PaymentMethodToken.Trim(),
                            CardHolderName = NullIfWhiteSpace(request.CustomerName) is { } name ? Truncate(name, 255) : null,
                            BillingAddress = ExtractBillingAddress(request)
                        },
                        amountMinorUnits,
                        currency,
                        request.CustomerEmail,
                        request.Metadata?.GetValueOrDefault("ipAddress"),
                        new WorldPayThreeDS
                        {
                            Type = "integrated",
                            Mode = "always",
                            DeviceData = ExtractDeviceData(request),
                            Challenge = new WorldPayChallengeOptions
                            {
                                WindowSize = request.Metadata?.GetValueOrDefault("challengeWindowSize") is
                                    "250x400" or "390x400" or "600x400" or "500x600" or "fullPage"
                                        ? request.Metadata["challengeWindowSize"]
                                        : DefaultChallengeWindowSize,
                                Preference = "noPreference",
                                ReturnUrl = challengeReturnUrl
                            }
                        }),
                    request.InvoiceId,
                    transactionReference,
                    amountMinorUnits,
                    currency,
                    cancellationToken);
            }

            if (call.ErrorMessage is not null)
            {
                return new PaymentResult
                {
                    Success = false,
                    Status = PaymentResultStatus.Failed,
                    ErrorMessage = call.ErrorMessage,
                    ErrorCode = call.ErrorCode,
                    IsTransientFailure = call.IsOutcomeUnknown,
                    IsDefinitive = call.IsDefinitive,
                    GatewayReference = transactionReference
                };
            }

            var payment = call.Payment!;
            transactionReference ??= NullIfWhiteSpace(payment.TransactionReference);
            return NormalizeOutcome(payment.Outcome) switch
            {
                "3dsdevicedatarequired" => CreateThreeDsAction(
                    config,
                    request.InvoiceId,
                    amountMinorUnits,
                    currency,
                    DeviceDataStep,
                    transactionReference,
                    payment.Actions?.GetValueOrDefault("supply3dsDeviceData"),
                    "3ds_device_data",
                    payment.DeviceDataCollection?.Url,
                    new Dictionary<string, string?>
                    {
                        ["jwt"] = payment.DeviceDataCollection?.Jwt,
                        ["bin"] = payment.DeviceDataCollection?.Bin
                    }),
                "3dschallenged" => CreateThreeDsAction(
                    config,
                    request.InvoiceId,
                    amountMinorUnits,
                    currency,
                    ChallengeStep,
                    transactionReference,
                    payment.Actions?.GetValueOrDefault("complete3dsChallenge"),
                    "3ds_challenge",
                    payment.Challenge?.Url,
                    new Dictionary<string, string?>
                    {
                        ["jwt"] = payment.Challenge?.Jwt,
                        ["reference"] = payment.Challenge?.Reference
                    }),
                var outcome => new PaymentResult
                {
                    Success = true,
                    Status = outcome == "authorized" ? PaymentResultStatus.Authorized : PaymentResultStatus.Completed,
                    TransactionId = ResolveTransactionId(payment, request.InvoiceId),
                    GatewayReference = transactionReference,
                    Amount = chargedAmount
                }
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing WorldPay payment for invoice {InvoiceId}", request.InvoiceId);
            return isSent ? PaymentResult.TransientFailure(ex.Message) : PaymentResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Sends a call that can charge the shopper, and asks WorldPay what became of the payment when the answer does not
    /// say. Never throws. The token ends when the time for the whole payment is over, not when the shopper leaves.
    /// </summary>
    private async Task<PaymentCallResult> SendPaymentCallAsync(
        WorldPayConfig config,
        string relativeUri,
        object? body,
        Guid invoiceId,
        string? transactionReference,
        long amountMinorUnits,
        string currency,
        CancellationToken cancellationToken)
    {
        var call = await SendPaymentCallCoreAsync(config, relativeUri, body, invoiceId, cancellationToken);
        return call.IsOutcomeUnknown && transactionReference is not null
            ? await QueryPaymentOutcomeAsync(config, transactionReference, amountMinorUnits, currency, cancellationToken) ?? call
            : call;
    }

    /// <summary>
    /// Looks up a payment by our reference. See: https://docs.worldpay.com/access/products/payment-queries/query-by-trans-ref
    /// </summary>
    /// <returns>
    /// Null when WorldPay does not know yet: a payment can take 60 seconds to appear. The webhook settles it later.
    /// </returns>
    private async Task<PaymentCallResult?> QueryPaymentOutcomeAsync(
        WorldPayConfig config,
        string transactionReference,
        long amountMinorUnits,
        string currency,
        CancellationToken cancellationToken)
    {
        var response = await GetPaymentQueryAsync<WorldPayPaymentQueryResponse>(
            config,
            $"{PaymentQueriesPath}?transactionReference={Uri.EscapeDataString(transactionReference)}",
            cancellationToken);
        if (response?.Embedded?.Payments is not [var found] ||
            !string.Equals(found.TransactionReference, transactionReference, StringComparison.Ordinal))
        {
            return null;
        }

        if (found.Value is null || found.Value.Amount != amountMinorUnits ||
            !string.Equals(found.Value.Currency, currency, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError(
                "WorldPay has transaction {TransactionReference} with another amount than {Amount} {Currency}. Staff must check it.",
                transactionReference,
                amountMinorUnits,
                currency);
            return null;
        }

        var outcome = NormalizeOutcome(found.LastEvent) switch
        {
            "salesucceeded" or "settlementrequested" or "settlementrequestsubmitted" => "sentForSettlement",
            // With automatic settlement WorldPay may still cancel this payment, so only the next event settles it
            "authorizationsucceeded" when config.IsManualCapture || !config.CancelsOnSecurityCodeMismatch => "authorized",
            "authorizationrefused" or "authorizationfailed" or "salerefused" or "salefailed" => "refused",
            "cancellationrequested" or "cancellationrequestsubmitted" or "reversalrequested" or "reversalrequestsubmitted" => "sentForCancellation",
            _ => null
        };
        _logger.LogInformation(
            "WorldPay reports {LastEvent} for transaction {TransactionReference} after an unclear response.",
            found.LastEvent,
            transactionReference);
        return outcome is null
            ? null
            : ClassifyPayment(new WorldPayPaymentResponse
            {
                Outcome = outcome,
                TransactionReference = transactionReference,
                PaymentId = found.PaymentId
            }) with { IsDefinitive = true };
    }

    private async Task<T?> GetPaymentQueryAsync<T>(WorldPayConfig config, string relativeUri, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(PaymentQueryTimeout);
            using var httpRequest = new HttpRequestMessage(HttpMethod.Get, new Uri(config.BaseAddress!, relativeUri));
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Basic", config.BasicAuthCredentials);
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(PaymentQueriesMediaType));
            using var response = await SendAsync(httpRequest, timeout.Token);
            var responseBody = await response.Content.ReadAsStringAsync(timeout.Token);
            if (response.IsSuccessStatusCode)
            {
                return TryDeserialize<T>(responseBody);
            }

            LogFailedResponse("payment query", response, responseBody);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The WorldPay payment query failed.");
        }

        return null;
    }

    private async Task<PaymentCallResult> SendPaymentCallCoreAsync(
        WorldPayConfig config,
        string relativeUri,
        object? body,
        Guid invoiceId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var httpRequest = CreateHttpRequest(config, HttpMethod.Post, relativeUri, body);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                LogFailedResponse("payment", response, responseBody);

                var error = TryDeserialize<WorldPayErrorResponse>(responseBody);
                return new PaymentCallResult(
                    Payment: null,
                    error?.Message ?? $"Payment failed with status {(int)response.StatusCode}",
                    error?.ErrorName,
                    IsOutcomeUnknown(response.StatusCode, error?.ErrorName));
            }

            var payment = TryDeserialize<WorldPayPaymentResponse>(responseBody);
            if (payment is not null &&
                !string.IsNullOrWhiteSpace(payment.TransactionReference) &&
                ParseInvoiceId(payment.TransactionReference) != invoiceId)
            {
                _logger.LogError(
                    "WorldPay answered for transaction {TransactionReference} instead of invoice {InvoiceId}.",
                    payment.TransactionReference,
                    invoiceId);
                return new PaymentCallResult(payment, "WorldPay returned a different payment.", IsOutcomeUnknown: true);
            }

            var call = ClassifyPayment(payment);
            if (call.ErrorMessage is null)
            {
                return call;
            }

            _logger.LogWarning(
                "WorldPay payment for invoice {InvoiceId} ended with outcome {Outcome} ({RefusalCode} {RefusalDescription}).",
                invoiceId,
                payment?.Outcome ?? "none",
                payment?.RefusalCode,
                payment?.RefusalDescription);

            return call;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error calling the WorldPay Payments API for invoice {InvoiceId}", invoiceId);

            // A connection that was never established cannot have carried the payment
            var neverSent = ex is HttpRequestException
            {
                HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError
            };
            return new PaymentCallResult(Payment: null, $"Network error: {ex.Message}", IsOutcomeUnknown: !neverSent);
        }
    }

    private static PaymentCallResult ClassifyPayment(WorldPayPaymentResponse? payment)
    {
        (string? errorMessage, bool isUnknown) = NormalizeOutcome(payment?.Outcome) switch
        {
            "authorized" or "sentforsettlement" or "3dsdevicedatarequired" or "3dschallenged" => (null, false),
            "refused" or "fraudhighrisk" => ("Your card was declined.", false),
            "3dsauthenticationfailed" => ("Your bank could not verify this card.", false),
            "3dsunavailable" => ("Card verification is unavailable. Please try again or use another card.", false),
            "sentforcancellation" => ("The payment was cancelled because the card details did not match.", false),
            _ => ($"Unexpected WorldPay payment outcome: {payment?.Outcome ?? "none"}", true)
        };
        return errorMessage is null
            ? new PaymentCallResult(payment)
            : new PaymentCallResult(payment, errorMessage, payment?.Outcome, isUnknown);
    }

    private WorldPayPaymentRequest CreatePaymentRequest(
        WorldPayConfig config,
        Guid invoiceId,
        string transactionReference,
        string method,
        WorldPayPaymentInstrument paymentInstrument,
        long amountMinorUnits,
        string currency,
        string? email,
        string? ipAddress,
        WorldPayThreeDS? threeDS) => new()
        {
            TransactionReference = transactionReference,
            OrderReference = invoiceId.ToString(),
            Merchant = new WorldPayMerchant
            {
                Entity = string.IsNullOrWhiteSpace(config.MerchantEntity) ? "default" : config.MerchantEntity
            },
            Instruction = new WorldPayInstruction
            {
                Method = method,
                PaymentInstrument = paymentInstrument,
                ThreeDS = threeDS,
                Customer = CreateCustomer(email, ipAddress),
                Narrative = new WorldPayNarrative { Line1 = SanitizeNarrative(config.NarrativeLine1) },
                Value = new WorldPayValue { Currency = currency, Amount = amountMinorUnits },
                Settlement = new WorldPaySettlement
                {
                    Auto = !config.IsManualCapture,
                    // Always explicit, because WorldPay's default is to cancel and a later API version changes it
                    CancelOn = config.IsManualCapture
                        ? null
                        : new WorldPaySettlementCancelOn
                        {
                            CvcNotMatched = config.CancelsOnSecurityCodeMismatch ? "enabled" : "disabled",
                            AvsNotMatched = config.CancelsOnAddressMismatch ? "enabled" : "disabled"
                        }
                }
            },
            Channel = "ecom"
        };

    /// <summary>
    /// WorldPay needs a unique reference per payment, so each attempt adds a suffix to the invoice ID. The same
    /// idempotency key gives the same reference.
    /// </summary>
    private static string BuildTransactionReference(Guid invoiceId, string? idempotencyKey) =>
        BuildActionReference(invoiceId.ToString(), idempotencyKey, hashLength: 16);

    private static Guid? ParseInvoiceId(string? transactionReference)
    {
        const int guidLength = 36;
        var reference = transactionReference?.Trim();
        return reference?.Length >= guidLength &&
               Guid.TryParse(reference[..guidLength], out var invoiceId) &&
               (reference.Length == guidLength || reference[guidLength] == '-')
            ? invoiceId
            : null;
    }

    private static WorldPayCustomer? CreateCustomer(string? email, string? ipAddress)
    {
        var validEmail = NullIfWhiteSpace(email) is { Length: <= 128 } trimmed && trimmed.IndexOf('@') is > 0 and var at && at < trimmed.Length - 1
            ? trimmed
            : null;
        string? validIp = null;
        if (IPAddress.TryParse(ipAddress?.Trim(), out var ip))
        {
            validIp = (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
        }

        return validEmail is null && validIp is null
            ? null
            : new WorldPayCustomer { Email = validEmail, IpAddress = validIp };
    }

    private PaymentResult CreateThreeDsAction(
        WorldPayConfig config,
        Guid invoiceId,
        long amountMinorUnits,
        string currency,
        string step,
        string? transactionReference,
        WorldPayLink? nextAction,
        string actionType,
        string? url,
        Dictionary<string, string?> data)
    {
        // Nothing is charged until the next step is called, so a response without its link is a definite failure
        var linkData = ExtractLinkData(nextAction?.Href);
        if (linkData is null)
        {
            _logger.LogError("WorldPay asked for 3DS step {Step} on invoice {InvoiceId} without a link to continue.", step, invoiceId);
            return PaymentResult.Failed("Card verification could not be started. Please try again.", "3ds_link_missing");
        }

        data["continuation"] = CreateContinuation(
            config,
            step,
            transactionReference is null ? linkData : $"{linkData}.{transactionReference}",
            invoiceId,
            amountMinorUnits,
            currency);
        return new PaymentResult
        {
            Success = false,
            Status = PaymentResultStatus.RequiresAction,
            ErrorMessage = "3D Secure verification required",
            ActionRequired = new PaymentActionRequired
            {
                Type = actionType,
                ChallengeUrl = url,
                ChallengeData = data
            }
        };
    }

    // SECURITY: the browser carries the link of the paused payment between 3DS steps. It is signed together with the
    // invoice, amount and currency so a link cannot be swapped to another payment or used after the total changes.
    private static string CreateContinuation(
        WorldPayConfig config,
        string step,
        string linkData,
        Guid invoiceId,
        long amountMinorUnits,
        string currency) =>
        $"{step}.{linkData}.{SignContinuation(config, step, linkData, invoiceId, amountMinorUnits, currency)}";

    private static bool TryReadContinuation(
        WorldPayConfig config,
        string continuation,
        Guid invoiceId,
        long amountMinorUnits,
        string currency,
        out string step,
        out string linkData,
        out string? transactionReference)
    {
        step = string.Empty;
        linkData = string.Empty;
        transactionReference = null;

        var stepEnd = continuation.IndexOf('.');
        var linkEnd = continuation.LastIndexOf('.');
        if (stepEnd <= 0 || linkEnd <= stepEnd + 1)
        {
            return false;
        }

        step = continuation[..stepEnd];
        linkData = continuation[(stepEnd + 1)..linkEnd];
        if (step is not (DeviceDataStep or ChallengeStep) ||
            !FixedTimeEqualsUtf8(
                continuation[(linkEnd + 1)..],
                SignContinuation(config, step, linkData, invoiceId, amountMinorUnits, currency)))
        {
            return false;
        }

        // A verification started before an update has no transaction reference
        var referenceStart = linkData.LastIndexOf('.');
        if (referenceStart > 0 && ParseInvoiceId(linkData[(referenceStart + 1)..]) == invoiceId)
        {
            transactionReference = linkData[(referenceStart + 1)..];
            linkData = linkData[..referenceStart];
        }

        return true;
    }

    private static string SignContinuation(
        WorldPayConfig config,
        string step,
        string linkData,
        Guid invoiceId,
        long amountMinorUnits,
        string currency)
    {
        var key = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(config.BasicAuthCredentials!),
            "merchello-worldpay-3ds-continuation"u8);
        var message = string.Create(CultureInfo.InvariantCulture, $"{step}\n{linkData}\n{invoiceId:N}\n{amountMinorUnits}\n{currency}");
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(message)));
    }

    private static WorldPayDeviceData ExtractDeviceData(ProcessPaymentRequest request)
    {
        var metadata = request.Metadata ?? [];
        var timeZone = metadata.GetValueOrDefault("timeZone")?.Trim();

        return new WorldPayDeviceData
        {
            AcceptHeader = Truncate(NullIfWhiteSpace(metadata.GetValueOrDefault("acceptHeader")) ?? "text/html", 2048),
            UserAgentHeader = Truncate(NullIfWhiteSpace(metadata.GetValueOrDefault("userAgent")) ?? "Mozilla/5.0", 2048),
            BrowserLanguage = NormalizeBrowserLanguage(metadata.GetValueOrDefault("browserLanguage")),
            BrowserScreenHeight = int.TryParse(metadata.GetValueOrDefault("screenHeight"), out var h) ? h : null,
            BrowserScreenWidth = int.TryParse(metadata.GetValueOrDefault("screenWidth"), out var w) ? w : null,
            BrowserColorDepth = NormalizeEmvColorDepth(metadata.GetValueOrDefault("colorDepth")),
            TimeZone = int.TryParse(timeZone, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var offset) && offset is > -10000 and < 10000
                ? offset.ToString(CultureInfo.InvariantCulture)
                : null,
            BrowserJavaEnabled = false,
            BrowserJavascriptEnabled = true,
            Channel = "browser"
        };
    }

    // WorldPay rejects language tags over 8 characters (e.g. zh-Hans-CN)
    private static string NormalizeBrowserLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return "en-GB";
        }

        var trimmed = language.Trim();
        return trimmed.Length <= 8 ? trimmed : Truncate(trimmed.Split('-')[0], 8);
    }

    private static string? NormalizeEmvColorDepth(string? rawColorDepth)
    {
        if (string.IsNullOrWhiteSpace(rawColorDepth) ||
            !int.TryParse(rawColorDepth.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var depth))
        {
            return null;
        }

        int[] validDepths = [1, 4, 8, 15, 16, 24, 32, 48];
        var selected = 1;
        foreach (var candidate in validDepths)
        {
            if (candidate <= depth)
            {
                selected = candidate;
            }
            else
            {
                break;
            }
        }

        return selected.ToString(CultureInfo.InvariantCulture);
    }

    private static string SanitizeThreeDsReturnUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return string.Empty;
        }

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }

        return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
            ? uri.AbsoluteUri
            : string.Empty;
    }

    private static WorldPayBillingAddress? ExtractBillingAddress(ProcessPaymentRequest request)
    {
        if (request.Metadata is null)
            return null;

        var address1 = NullIfWhiteSpace(request.Metadata.GetValueOrDefault("billingAddress1"));
        var city = NullIfWhiteSpace(request.Metadata.GetValueOrDefault("billingCity"));
        var postalCode = NullIfWhiteSpace(request.Metadata.GetValueOrDefault("billingPostalCode"));
        var countryCode = NullIfWhiteSpace(request.Metadata.GetValueOrDefault("billingCountryCode"))?.ToUpperInvariant();

        // The address is optional, but WorldPay rejects the whole payment when it is incomplete. Only Ireland may omit the postcode.
        if (address1 is null || city is null || countryCode is not { Length: 2 } || (postalCode is null && countryCode != "IE"))
            return null;

        return new WorldPayBillingAddress
        {
            Address1 = Truncate(address1, 80),
            Address2 = NullIfWhiteSpace(request.Metadata.GetValueOrDefault("billingAddress2")) is { } address2 ? Truncate(address2, 80) : null,
            City = Truncate(city, 50),
            PostalCode = postalCode is null ? null : Truncate(postalCode, 15),
            CountryCode = countryCode
        };
    }

    // =====================================================
    // Express Checkout
    // =====================================================

    /// <inheritdoc />
    public override async Task<ExpressCheckoutClientConfig?> GetExpressCheckoutClientConfigAsync(
        string methodAlias,
        decimal amount,
        string currency,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is not { IsConfigured: true } || string.IsNullOrEmpty(config.MerchantId))
        {
            return null;
        }

        var method = GetAvailablePaymentMethods()
            .FirstOrDefault(m => string.Equals(m.Alias, methodAlias, StringComparison.OrdinalIgnoreCase));

        if (method is not { IsExpressCheckout: true })
        {
            return null;
        }

        var normalizedAlias = method.Alias.ToLowerInvariant();
        if (normalizedAlias == "applepay" && string.IsNullOrEmpty(config.AppleMerchantId))
        {
            return null;
        }

        if (normalizedAlias == "googlepay" && string.IsNullOrEmpty(config.GoogleMerchantId))
        {
            return null;
        }

        var countryCode = await ResolveMerchantCountryCodeAsync(config, cancellationToken);

        return new ExpressCheckoutClientConfig
        {
            ProviderAlias = Metadata.Alias,
            MethodAlias = method.Alias,
            MethodType = method.MethodType,
            SdkUrl = normalizedAlias == "googlepay"
                ? "https://pay.google.com/gp/p/js/pay.js"
                : null,
            CustomAdapterUrl = WorldPayExpressAdapterUrl,
            SdkConfig = new Dictionary<string, object>
            {
                ["merchantId"] = config.MerchantId,
                ["merchantEntity"] = config.MerchantEntity ?? "",
                ["appleMerchantId"] = config.AppleMerchantId ?? "",
                ["googleMerchantId"] = config.GoogleMerchantId ?? "",
                ["googlePayBusinessMerchantId"] = config.GooglePayBusinessMerchantId ?? "",
                ["isTestMode"] = config.IsTestMode,
                ["environment"] = config.IsTestMode ? "TEST" : "PRODUCTION",
                ["amount"] = amount,
                ["currency"] = currency.Trim().ToUpperInvariant(),
                ["countryCode"] = countryCode,
                ["displayName"] = ResolveWalletDisplayName(config)
            },
            IsAvailable = true
        };
    }

    /// <summary>
    /// Validates an Apple Pay merchant session directly with Apple using mutual TLS (mTLS)
    /// and the configured Apple Pay Merchant Identity Certificate and Private Key.
    /// </summary>
    public async Task<object?> ValidateApplePayMerchantAsync(
        string validationUrl,
        string displayName,
        CancellationToken cancellationToken = default,
        string? merchantDomain = null)
    {
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            _logger.LogWarning("WorldPay Apple Pay validation failed: Provider not configured.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(config.AppleMerchantId))
        {
            _logger.LogWarning("WorldPay Apple Pay validation failed: Apple Pay Merchant ID not configured.");
            return null;
        }

        if (!Uri.TryCreate(validationUrl, UriKind.Absolute, out var validationUri) ||
            !string.Equals(validationUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !IsAllowedApplePayValidationHost(validationUri.Host))
        {
            _logger.LogWarning("WorldPay Apple Pay validation rejected: invalid Apple validation URL '{Url}'.", validationUrl);
            return null;
        }

        if (string.IsNullOrWhiteSpace(config.ApplePayMerchantCertPem) ||
            string.IsNullOrWhiteSpace(config.ApplePayMerchantKeyPem))
        {
            _logger.LogError(
                "WorldPay Apple Pay merchant validation cannot proceed: Apple Pay Merchant Identity Certificate " +
                "('applePayMerchantCertPem') and Private Key ('applePayMerchantKeyPem') are not configured. " +
                "Access Worldpay does not proxy Apple Pay sessions; configure your Apple Pay Merchant Identity " +
                "PEM certificate and private key in WorldPay provider settings for direct mTLS validation with Apple.");
            return null;
        }

        var initiativeContext = await ResolveMerchantDomainAsync(config, merchantDomain, cancellationToken);
        if (string.IsNullOrWhiteSpace(initiativeContext))
        {
            _logger.LogWarning(
                "WorldPay Apple Pay validation failed: Merchant domain could not be resolved. Configure appleMerchantDomain or Store.WebsiteUrl.");
            return null;
        }

        try
        {
            using var ephemeralCert = X509Certificate2.CreateFromPem(
                config.ApplePayMerchantCertPem,
                config.ApplePayMerchantKeyPem);

            // Re-import via PKCS#12 so Windows Schannel and Linux OpenSSL can both present the private key in TLS mTLS
            using var clientCert = X509CertificateLoader.LoadPkcs12(
                ephemeralCert.Export(X509ContentType.Pkcs12),
                (string?)null);

            var payload = new
            {
                merchantIdentifier = config.AppleMerchantId,
                displayName = string.IsNullOrWhiteSpace(displayName)
                    ? ResolveWalletDisplayName(config)
                    : displayName.Trim(),
                initiative = "web",
                initiativeContext
            };

            var json = JsonSerializer.Serialize(payload, WorldPayJsonOptions.Default);

            HttpClient mtlsClient;
            var ownsClient = false;
            if (ApplePayMtlsClientFactory is not null)
            {
                mtlsClient = ApplePayMtlsClientFactory(clientCert);
            }
            else
            {
                var handler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseProxy = false,
                    Proxy = null,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2)
                };
                handler.SslOptions.ClientCertificates = new X509CertificateCollection { clientCert };
                mtlsClient = new HttpClient(handler, disposeHandler: true)
                {
                    Timeout = TimeSpan.FromSeconds(15)
                };
                ownsClient = true;
            }

            try
            {
                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, validationUri)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var response = await mtlsClient.SendAsync(httpRequest, cancellationToken);
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "Apple Pay mTLS merchant validation failed: {StatusCode} - {Response}",
                        response.StatusCode,
                        TruncateForLog(responseBody));
                    return null;
                }

                return JsonSerializer.Deserialize<JsonElement>(responseBody, WorldPayJsonOptions.Default);
            }
            finally
            {
                if (ownsClient)
                {
                    mtlsClient.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WorldPay Apple Pay mTLS merchant validation error.");
            return null;
        }
    }

    /// <inheritdoc />
    public override async Task<ExpressCheckoutResult> ProcessExpressCheckoutAsync(
        ExpressCheckoutRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            return ExpressCheckoutResult.Failed("WorldPay is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.PaymentToken))
        {
            return ExpressCheckoutResult.Failed("Wallet token is required.");
        }

        if (request.Amount <= 0m)
        {
            return ExpressCheckoutResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return ExpressCheckoutResult.Failed("Currency code is required for WorldPay express checkout.");
        }

        var method = request.MethodAlias?.Trim().ToLowerInvariant();
        if (method is not ("applepay" or "googlepay"))
        {
            return ExpressCheckoutResult.Failed($"Unsupported WorldPay wallet: '{request.MethodAlias}'.");
        }

        try
        {
            var currency = request.Currency.Trim().ToUpperInvariant();
            var amountMinorUnits = ToMinorUnits(request.Amount, currency);
            var chargedAmount = FromMinorUnits(amountMinorUnits, currency);
            var invoiceId = Guid.TryParse(request.ProviderData?.GetValueOrDefault("invoiceId"), out var parsedInvoiceId) && parsedInvoiceId != Guid.Empty
                ? parsedInvoiceId
                : Guid.NewGuid();

            var transactionReference = BuildTransactionReference(invoiceId, request.ProviderData?.GetValueOrDefault("idempotencyKey"));
            var call = await SendPaymentCallAsync(
                config,
                PaymentsPath,
                CreatePaymentRequest(
                    config,
                    invoiceId,
                    transactionReference,
                    method,
                    new WorldPayPaymentInstrument { Type = "encrypted", WalletToken = request.PaymentToken },
                    amountMinorUnits,
                    currency,
                    request.CustomerData.Email,
                    ipAddress: null,
                    threeDS: null),
                invoiceId,
                transactionReference,
                amountMinorUnits,
                currency,
                cancellationToken);

            if (call.ErrorMessage is not null)
            {
                return new ExpressCheckoutResult
                {
                    Success = false,
                    Status = PaymentResultStatus.Failed,
                    ErrorMessage = call.ErrorMessage,
                    ErrorCode = call.ErrorCode,
                    IsTransientFailure = call.IsOutcomeUnknown,
                    IsDefinitive = call.IsDefinitive,
                    GatewayReference = transactionReference
                };
            }

            var payment = call.Payment!;
            var isAuthorized = NormalizeOutcome(payment.Outcome) == "authorized";
            if (!isAuthorized && NormalizeOutcome(payment.Outcome) != "sentforsettlement")
            {
                // Express checkout has no 3DS step and nothing is charged before one, so this payment cannot continue
                return ExpressCheckoutResult.Failed("This card needs verification. Please pay by card instead.", payment.Outcome);
            }

            return new ExpressCheckoutResult
            {
                Success = true,
                Status = isAuthorized ? PaymentResultStatus.Authorized : PaymentResultStatus.Completed,
                TransactionId = ResolveTransactionId(payment, invoiceId),
                GatewayReference = transactionReference,
                Amount = chargedAmount
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error preparing WorldPay express checkout");
            return ExpressCheckoutResult.Failed(ex.Message);
        }
    }

    // =====================================================
    // Capture & Void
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
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            return PaymentCaptureResult.Failure("WorldPay is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentCaptureResult.Failure("Transaction ID is required for WorldPay capture.");
        }

        if (amount.HasValue)
        {
            if (amount.Value <= 0m)
            {
                return PaymentCaptureResult.Failure("Capture amount must be greater than zero.");
            }

            if (string.IsNullOrWhiteSpace(currencyCode))
            {
                return PaymentCaptureResult.Failure("Currency code is required for WorldPay partial capture.");
            }
        }

        try
        {
            if (await ResolveAddressAsync(config, transactionId, "settle", cancellationToken) is not { } address)
            {
                return PaymentCaptureResult.Failure(NoLinkMessage);
            }

            using var httpRequest = amount.HasValue
                ? CreateActionRequest(config, address, PartialSettleAction, transactionId, new
                {
                    reference = BuildActionReference("ps", request.IdempotencyKey),
                    value = CreateValue(amount.Value, currencyCode!),
                    sequence = new { number = 1, total = 1 }
                })
                : CreateActionRequest(config, address, SettleAction, transactionId);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                LogFailedResponse("capture", response, responseBody);

                var error = TryDeserialize<WorldPayErrorResponse>(responseBody);
                var message = DescribeFailure(address, response.StatusCode, error) ?? $"Capture failed with status {(int)response.StatusCode}";
                return IsOutcomeUnknown(response.StatusCode, error?.ErrorName)
                    ? CaptureFailure.Unclear(message)
                    : CaptureFailure.FromStatus((int)response.StatusCode, message, error?.ErrorName);
            }

            // Refunds follow the links of the settlement, so its link data replaces the authorization's
            var settledTransactionId = address.IsCardPayments
                ? ReadCardPaymentsRefundLink(responseBody)
                : MarkPaymentsApi(ExtractLinkData(TryDeserialize<WorldPayPaymentResponse>(responseBody)));
            return PaymentCaptureResult.Successful(
                settledTransactionId ?? transactionId,
                amount ?? 0m,
                replacePaymentTransactionId: settledTransactionId is not null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error capturing WorldPay payment");
            return CaptureFailure.FromException(ex, ex.Message);
        }
    }

    /// <inheritdoc />
    public override async Task<PaymentVoidResult> VoidPaymentAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            return PaymentVoidResult.Failure("WorldPay is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentVoidResult.Failure("Transaction ID is required to void a WorldPay authorization.");
        }

        try
        {
            if (await ResolveAddressAsync(config, transactionId, "cancel", cancellationToken) is not { } address)
            {
                return PaymentVoidResult.Failure(NoLinkMessage);
            }

            using var httpRequest = CreateActionRequest(config, address, CancelAction, transactionId);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                LogFailedResponse("void", response, responseBody);

                var error = TryDeserialize<WorldPayErrorResponse>(responseBody);
                return PaymentVoidResult.Failure(
                    DescribeFailure(address, response.StatusCode, error) ?? $"Void failed with status {(int)response.StatusCode}",
                    error?.ErrorName);
            }

            return PaymentVoidResult.Successful(transactionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error voiding WorldPay payment {TransactionId}", transactionId);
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
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            return RefundResult.Refused("WorldPay is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Refused("Transaction ID is required for WorldPay refund.");
        }

        if (request.Amount.HasValue && request.Amount.Value <= 0m)
        {
            return RefundResult.Refused("Refund amount must be greater than zero.");
        }

        var isSent = false;
        try
        {
            var isFullRefund = !request.Amount.HasValue ||
                               (!request.IsPartialRefund &&
                                request.OriginalAmount.HasValue &&
                                request.Amount.Value >= request.OriginalAmount.Value);

            if (!isFullRefund && string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                return RefundResult.Refused("Currency code is required for WorldPay partial refund.");
            }

            if (await ResolveAddressAsync(config, request.TransactionId, "refund", cancellationToken) is not { } address)
            {
                return RefundResult.Refused(NoLinkMessage);
            }

            var correlationId = request.PaymentId.ToString();

            if (!isFullRefund)
            {
                // WorldPay sends this reference back in the refund's webhooks, which is how they find the refund
                var reference = BuildActionReference("pr", request.IdempotencyKey);
                using var httpRequest = CreateActionRequest(config, address, PartialRefundAction, correlationId, new
                {
                    reference,
                    value = CreateValue(request.Amount!.Value, request.CurrencyCode!)
                }, request.IdempotencyKey);
                isSent = true;
                using var response = await SendAsync(httpRequest, cancellationToken);
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    LogFailedResponse("partial refund", response, responseBody);

                    var error = TryDeserialize<WorldPayErrorResponse>(responseBody);
                    if (IsOutcomeUnknown(response.StatusCode, error?.ErrorName))
                    {
                        return RefundResult.Failure(UnknownRefundMessage, error?.ErrorName);
                    }

                    return RefundResult.Refused(
                        DescribeFailure(address, response.StatusCode, error) ?? $"Partial refund failed with status {(int)response.StatusCode}",
                        error?.ErrorName);
                }

                return RefundResult.Successful(reference, request.Amount.Value);
            }

            using var fullRefundRequest = CreateActionRequest(config, address, RefundAction, correlationId, idempotencyKey: request.IdempotencyKey);
            isSent = true;
            using var fullRefundResponse = await SendAsync(fullRefundRequest, cancellationToken);
            var fullRefundBody = await fullRefundResponse.Content.ReadAsStringAsync(cancellationToken);
            var refundedAmount = request.Amount ?? request.OriginalAmount ?? 0m;

            if (fullRefundResponse.IsSuccessStatusCode)
            {
                return RefundResult.Successful(ResolveActionId(fullRefundBody), refundedAmount);
            }

            LogFailedResponse("refund", fullRefundResponse, fullRefundBody);
            var fullRefundError = TryDeserialize<WorldPayErrorResponse>(fullRefundBody);
            if (IsOutcomeUnknown(fullRefundResponse.StatusCode, fullRefundError?.ErrorName))
            {
                return RefundResult.Failure(UnknownRefundMessage, fullRefundError?.ErrorName);
            }

            // Fall back to authorization cancellation ONLY if the payment appears unsettled
            if (IsPotentiallyUnsettledError(fullRefundResponse.StatusCode, fullRefundError, fullRefundBody))
            {
                using var cancelRequest = CreateActionRequest(config, address, CancelAction, correlationId, idempotencyKey: request.IdempotencyKey);
                using var cancelResponse = await SendAsync(cancelRequest, cancellationToken);
                var cancelBody = await cancelResponse.Content.ReadAsStringAsync(cancellationToken);

                if (cancelResponse.IsSuccessStatusCode)
                {
                    return RefundResult.Successful(ResolveActionId(cancelBody), refundedAmount);
                }

                LogFailedResponse("cancellation in place of a refund", cancelResponse, cancelBody);
                if (IsOutcomeUnknown(cancelResponse.StatusCode, TryDeserialize<WorldPayErrorResponse>(cancelBody)?.ErrorName))
                {
                    return RefundResult.Failure(UnknownRefundMessage);
                }
            }

            return RefundResult.Refused(
                DescribeFailure(address, fullRefundResponse.StatusCode, fullRefundError) ?? $"Refund failed with status {(int)fullRefundResponse.StatusCode}",
                fullRefundError?.ErrorName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error refunding WorldPay payment");
            return RefundFailure.FromException(ex, UnknownRefundMessage, isSent);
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
        var webhookSecret = _config?.WebhookSecret;
        if (string.IsNullOrWhiteSpace(webhookSecret))
        {
            _logger.LogWarning("WorldPay webhook validation failed: webhookSecret is not configured.");
            return Task.FromResult(false);
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            _logger.LogWarning("WorldPay webhook validation failed: empty payload.");
            return Task.FromResult(false);
        }

        try
        {
            if (!VerifyWebhookAuthentication(payload, headers, webhookSecret))
            {
                _logger.LogWarning("WorldPay webhook validation failed: invalid or missing authentication signature/secret.");
                return Task.FromResult(false);
            }

            var webhookEvent = JsonSerializer.Deserialize<WorldPayWebhookEvent>(payload, WorldPayJsonOptions.Default);
            var rawEventType = webhookEvent?.EventDetails?.Type ?? webhookEvent?.EventType;
            if (string.IsNullOrWhiteSpace(rawEventType))
            {
                return Task.FromResult(false);
            }

            // Sanity-check eventTimestamp when supplied: it must parse and must not be implausibly far in the future.
            // It is the event's own date and never changes across Worldpay's retries (growing intervals for up to
            // a week), so its age is deliberately not limited: replays are stopped by event-id dedupe.
            if (!string.IsNullOrWhiteSpace(webhookEvent?.EventTimestamp))
            {
                if (!DateTimeOffset.TryParse(
                        webhookEvent.EventTimestamp.Trim(),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var parsedEventTs) ||
                    parsedEventTs - DateTimeOffset.UtcNow > MaxWebhookTimestampFutureSkew)
                {
                    _logger.LogWarning("WorldPay webhook validation failed: future-dated or invalid eventTimestamp '{EventTimestamp}'.", webhookEvent.EventTimestamp);
                    return Task.FromResult(false);
                }
            }

            return Task.FromResult(true);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "WorldPay webhook validation failed: Invalid JSON payload");
            return Task.FromResult(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WorldPay webhook validation failed: Unexpected error");
            return Task.FromResult(false);
        }
    }

    /// <inheritdoc />
    public override Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var webhookEvent = JsonSerializer.Deserialize<WorldPayWebhookEvent>(payload, WorldPayJsonOptions.Default);
            if (webhookEvent is null)
            {
                return Task.FromResult(WebhookProcessingResult.Failure("Invalid webhook payload."));
            }

            var rawEventType = webhookEvent.EventDetails?.Type ?? webhookEvent.EventType;
            var normalizedType = rawEventType?.Trim().ToLowerInvariant();
            var details = webhookEvent.EventDetails;
            var txRef = details?.TransactionReference;
            var paymentId = details?.PaymentId;
            var commandId = details?.CommandId;

            var invoiceId = ParseInvoiceId(txRef);

            var eventType = normalizedType switch
            {
                // WorldPay may still cancel this payment for a mismatch. Its next event says whether it did.
                "authorized" when _config is { IsManualCapture: false, CancelsOnSecurityCodeMismatch: true } => WebhookEventType.Unknown,
                "authorized" => WebhookEventType.PaymentCompleted,
                "sentforsettlement" => WebhookEventType.PaymentCompleted,
                "sentforrefund" or "refunded" => WebhookEventType.RefundCompleted,
                "cancelled" or "sentforcancellation" or "expired" => WebhookEventType.PaymentCancelled,
                "refused" => WebhookEventType.PaymentFailed,
                // Payouts have an event with the same name
                "error" when NormalizeOutcome(details?.Classification) is null or "payment" => WebhookEventType.PaymentFailed,
                // The money went back to the shopper
                "chargedback" => WebhookEventType.DisputeResolved,
                "chargebackopened" => WebhookEventType.DisputeOpened,
                // The shopper disputes the payment. Nothing is decided yet.
                "informationrequested" when NormalizeOutcome(details?.Classification) == "chargeback" => WebhookEventType.DisputeOpened,
                "refundfailed" => WebhookEventType.RefundFailed,
                _ => WebhookEventType.Unknown
            };

            string? originalTransactionId = null;
            string transactionId;

            var isDispute = eventType is WebhookEventType.DisputeOpened or WebhookEventType.DisputeResolved;
            if (isDispute || eventType is WebhookEventType.RefundCompleted or WebhookEventType.RefundFailed)
            {
                originalTransactionId = !string.IsNullOrWhiteSpace(paymentId) ? paymentId : txRef;
                transactionId = (isDispute ? null : NullIfWhiteSpace(details?.Reference))
                    ?? NullIfWhiteSpace(commandId)
                    ?? NullIfWhiteSpace(paymentId)
                    ?? txRef
                    ?? $"wp_webhook_{DateTime.UtcNow:yyyyMMddHHmmss}";
            }
            else
            {
                transactionId = !string.IsNullOrWhiteSpace(paymentId)
                    ? paymentId
                    : (txRef ?? $"wp_webhook_{DateTime.UtcNow:yyyyMMddHHmmss}");
            }

            var defaultCurrency = _config?.DefaultCurrency ?? "GBP";
            decimal? amount = null;
            string? webhookCurrency = null;

            if (details?.Amount is { } eventAmount)
            {
                webhookCurrency = !string.IsNullOrWhiteSpace(eventAmount.CurrencyCode)
                    ? eventAmount.CurrencyCode.Trim().ToUpperInvariant()
                    : null;
                if (eventAmount.Exponent.HasValue && eventAmount.Exponent.Value is >= 0 and <= 6)
                {
                    amount = eventAmount.Value / (decimal)Math.Pow(10, eventAmount.Exponent.Value);
                }
                else
                {
                    amount = FromMinorUnits(eventAmount.Value, webhookCurrency ?? defaultCurrency);
                }
            }
            else if (details?.Value is { } eventValue)
            {
                webhookCurrency = !string.IsNullOrWhiteSpace(eventValue.Currency)
                    ? eventValue.Currency.Trim().ToUpperInvariant()
                    : null;
                amount = FromMinorUnits(eventValue.Amount, webhookCurrency ?? defaultCurrency);
            }

            var eventId = !string.IsNullOrWhiteSpace(webhookEvent.EventId)
                ? webhookEvent.EventId
                : $"{rawEventType}:{transactionId}:{webhookEvent.EventTimestamp}";

            return Task.FromResult(new WebhookProcessingResult
            {
                Success = true,
                EventType = eventType,
                TransactionId = transactionId,
                GatewayReference = NullIfWhiteSpace(txRef),
                InvoiceId = invoiceId,
                Amount = amount,
                EventId = eventId,
                CurrencyCode = webhookCurrency,
                OriginalTransactionId = originalTransactionId,
                DisputeOutcome = eventType == WebhookEventType.DisputeResolved ? "lost" : null,
                // The events have no ID for the dispute, and a request for information can come before the chargeback
                IsUnnamedDispute = isDispute,
                OccurredAtUtc = isDispute &&
                    DateTime.TryParse(webhookEvent.EventTimestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var occurredAtUtc)
                        ? occurredAtUtc
                        : null,
                IsAuthorizedOnly = string.Equals(normalizedType, "authorized", StringComparison.Ordinal)
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing WorldPay webhook");
            return Task.FromResult(WebhookProcessingResult.Failure($"Error: {ex.Message}"));
        }
    }

    // =====================================================
    // Webhook Testing
    // =====================================================

    /// <inheritdoc />
    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        List<WebhookEventTemplate> templates =
        [
            new()
            {
                EventType = "authorized",
                DisplayName = "Payment Authorized",
                Description = "Fired when a payment is successfully authorized (manual capture hold).",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "sentForSettlement",
                DisplayName = "Sent for Settlement",
                Description = "Fired when a payment is submitted for settlement.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "sentForRefund",
                DisplayName = "Sent for Refund",
                Description = "Fired when a refund is submitted for settlement.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            },
            new()
            {
                EventType = "cancelled",
                DisplayName = "Authorization Cancelled",
                Description = "Fired when an authorized payment is cancelled/voided.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCancelled
            },
            new()
            {
                EventType = "refused",
                DisplayName = "Payment Refused",
                Description = "Fired when a payment is declined by the processor.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "error",
                DisplayName = "Payment Error",
                Description = "Fired when a payment wasn't completed and the customer may try again.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "expired",
                DisplayName = "Authorization Expired",
                Description = "Fired when an authorization ends before it was captured or cancelled.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCancelled
            },
            new()
            {
                EventType = "chargedBack",
                DisplayName = "Charged Back",
                Description = "Fired when a payment was charged back, so the money went back to the shopper.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeResolved
            },
            new()
            {
                EventType = "refundFailed",
                DisplayName = "Refund Failed",
                Description = "Fired when a refund could not be processed and the funds were returned to the merchant.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundFailed
            }
        ];

        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(templates);
    }

    /// <inheritdoc />
    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        string payload;

        if (!string.IsNullOrWhiteSpace(parameters.CustomPayload))
        {
            payload = parameters.CustomPayload;
        }
        else
        {
            var transactionReference = parameters.InvoiceId?.ToString()
                ?? parameters.TransactionId
                ?? Guid.NewGuid().ToString();
            var paymentId = parameters.TransactionId ?? $"wp_pay_{Guid.NewGuid():N}"[..20];
            var timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var currency = !string.IsNullOrWhiteSpace(parameters.Currency)
                ? parameters.Currency.Trim().ToUpperInvariant()
                : (config?.DefaultCurrency ?? "GBP");
            var exponent = _currencyService?.GetDecimalPlaces(currency) ?? 2;
            var isRefundEvent = string.Equals(parameters.EventType, "sentForRefund", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parameters.EventType, "refunded", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parameters.EventType, "refundFailed", StringComparison.OrdinalIgnoreCase);

            var webhookPayload = new
            {
                eventId = $"wp_evt_{Guid.NewGuid():N}",
                eventTimestamp = timestamp,
                eventDetails = new
                {
                    classification = "information",
                    type = parameters.EventType,
                    transactionReference,
                    paymentId,
                    commandId = isRefundEvent ? $"wp_cmd_{Guid.NewGuid():N}"[..20] : null,
                    amount = new
                    {
                        value = ToMinorUnits(parameters.Amount, currency),
                        currencyCode = currency,
                        exponent
                    }
                }
            };

            payload = JsonSerializer.Serialize(webhookPayload, WorldPayJsonOptions.Default);
        }

        var headers = new Dictionary<string, string>
        {
            ["Content-Type"] = "application/json"
        };

        if (!string.IsNullOrWhiteSpace(config?.WebhookSecret))
        {
            var mac = HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(config.WebhookSecret),
                Encoding.UTF8.GetBytes(payload));
            headers["Event-Signature"] = $"1/SHA256/{Convert.ToHexString(mac).ToLowerInvariant()}";
        }

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
    }

    // =====================================================
    // Helpers
    // =====================================================

    private HttpClient GetHttpClient() =>
        _httpClientFactory?.CreateClient("WorldPay") ?? FallbackHttpClient.Value;

    private static HttpRequestMessage CreateHttpRequest(
        WorldPayConfig config,
        HttpMethod method,
        string relativeUri,
        object? body = null,
        string mediaType = JsonMediaType)
    {
        var request = new HttpRequestMessage(method, new Uri(config.BaseAddress!, relativeUri));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", config.BasicAuthCredentials);
        request.Headers.Add("WP-Api-Version", ApiVersion);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));

        if (body is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(body, WorldPayJsonOptions.Default),
                Encoding.UTF8,
                mediaType);
        }

        return request;
    }

    /// <summary>
    /// Actions on a payment need its link data. A payment recorded from a webhook or a query only has the payment ID, and
    /// that is never sent in its place: the lookup gives the link data, or staff must use WorldPay's dashboard.
    /// See: https://docs.worldpay.com/access/products/payment-queries/retrieve-by-payment-id
    /// </summary>
    /// <param name="config">The provider settings.</param>
    /// <param name="transactionId">The recorded transaction ID.</param>
    /// <param name="actionName">Part of the link that is preferred, e.g. "refund".</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Null when WorldPay gives no link for this payment.</returns>
    private async Task<WorldPayPaymentAddress?> ResolveAddressAsync(
        WorldPayConfig config,
        string transactionId,
        string actionName,
        CancellationToken cancellationToken)
    {
        const int maxPaymentIdLength = 36;
        var id = transactionId.Trim();
        if (id.Length > maxPaymentIdLength || !id.StartsWith("pay", StringComparison.Ordinal))
        {
            return ReadAddress(id);
        }

        var payment = await GetPaymentQueryAsync<WorldPayQueriedPayment>(
            config,
            $"{PaymentQueriesPath}/{Uri.EscapeDataString(id)}",
            cancellationToken);
        var address = (payment?.Actions?.Values.Select(action => action?.Href) ?? [])
            .Concat(payment?.Links?.Values.Select(ReadHref) ?? [])
            .Select(href => href?.Split('?', '#')[0].TrimEnd('/'))
            .OfType<string>()
            .Where(href => href.Contains("/payments/", StringComparison.OrdinalIgnoreCase) &&
                           !href.Contains(PaymentQueriesPath, StringComparison.OrdinalIgnoreCase) &&
                           !href.Contains('{'))
            .OrderByDescending(IsLinkForAction)
            .Select(href => ExtractLinkData(href) is { } linkData
                ? new WorldPayPaymentAddress(linkData, IsCardPayments: false)
                : new WorldPayPaymentAddress(ReadLastSegment(href), IsCardPayments: true))
            .FirstOrDefault(candidate => candidate.LinkData.Length > 0 && candidate.LinkData != id);
        if (address is null)
        {
            _logger.LogWarning("WorldPay gave no link for payment {PaymentId}, so Merchello cannot change it.", id);
        }

        return address;

        // Refund links have "settlements" in their path as well
        bool IsLinkForAction(string href) =>
            href.Contains(actionName, StringComparison.OrdinalIgnoreCase) &&
            (actionName == "refund" || !href.Contains("refund", StringComparison.OrdinalIgnoreCase));
    }

    private static string? ReadHref(JsonElement link) =>
        link.ValueKind == JsonValueKind.Object &&
        link.TryGetProperty("href", out var href) &&
        href.ValueKind == JsonValueKind.String
            ? href.GetString()
            : null;

    private static string BuildActionUrl(string linkData, string action) =>
        $"{PaymentsPath}/{Uri.EscapeDataString(linkData.Trim())}/{action}";

    /// <summary>
    /// Whether a payment call that failed this way may still have charged the shopper.
    /// See: https://docs.worldpay.com/access/products/reference/worldpay-error-responses
    /// </summary>
    private static bool IsOutcomeUnknown(HttpStatusCode statusCode, string? errorName) =>
        statusCode == HttpStatusCode.RequestTimeout ||
        (int)statusCode >= 500 ||
        // The first attempt got through, and its result is not in this response
        errorName is "transactionReferenceIsADuplicate" or "transactionHasAlreadyBeenProcessed";

    private static string? NormalizeOutcome(string? outcome) => outcome?.Trim().ToLowerInvariant();

    private void LogFailedResponse(string operation, HttpResponseMessage response, string responseBody) =>
        _logger.LogWarning(
            "WorldPay {Operation} failed: {StatusCode} (WP-CorrelationId {CorrelationId}) - {Response}",
            operation,
            response.StatusCode,
            response.Headers.TryGetValues("WP-CorrelationId", out var values) ? values.FirstOrDefault() : null,
            TruncateForLog(responseBody));

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        GetHttpClient().SendAsync(request, cancellationToken);

    private long ToMinorUnits(decimal amount, string currencyCode)
    {
        if (_currencyService is not null)
        {
            return _currencyService.ToMinorUnits(amount, currencyCode);
        }

        return (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);
    }

    private WorldPayValue CreateValue(decimal amount, string currencyCode)
    {
        var currency = currencyCode.Trim().ToUpperInvariant();
        return new WorldPayValue { Currency = currency, Amount = ToMinorUnits(amount, currency) };
    }

    private decimal FromMinorUnits(long minorUnits, string currencyCode)
    {
        if (_currencyService is not null)
        {
            return _currencyService.FromMinorUnits(minorUnits, currencyCode);
        }

        return minorUnits / 100m;
    }

    private async Task<string> ResolveMerchantCountryCodeAsync(WorldPayConfig config, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(config.CountryCode))
        {
            return config.CountryCode;
        }

        var storeCountry = (await GetEffectiveMerchelloSettingsAsync(ct))?.DefaultShippingCountry;
        return !string.IsNullOrWhiteSpace(storeCountry)
            ? storeCountry.Trim().ToUpperInvariant()
            : "GB";
    }

    private async Task<string?> ResolveMerchantDomainAsync(
        WorldPayConfig config,
        string? explicitDomain,
        CancellationToken ct)
    {
        var candidate = !string.IsNullOrWhiteSpace(explicitDomain)
            ? explicitDomain
            : config.AppleMerchantDomain;

        if (!string.IsNullOrWhiteSpace(candidate))
        {
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var explicitUri))
            {
                return explicitUri.Host;
            }

            return candidate.Trim().TrimEnd('/');
        }

        var websiteUrl = (await GetEffectiveMerchelloSettingsAsync(ct))?.Store?.WebsiteUrl;
        if (!string.IsNullOrWhiteSpace(websiteUrl) &&
            Uri.TryCreate(websiteUrl, UriKind.Absolute, out var storeUri) &&
            !string.IsNullOrWhiteSpace(storeUri.Host))
        {
            return storeUri.Host;
        }

        return null;
    }

    private async Task<MerchelloSettings?> GetEffectiveMerchelloSettingsAsync(CancellationToken ct)
    {
        if (_serviceScopeFactory is not null)
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var scopedSettingsService = scope.ServiceProvider.GetService<IMerchelloStoreSettingsService>();
            if (scopedSettingsService is not null)
            {
                return (await scopedSettingsService.GetRuntimeSettingsAsync(ct)).Merchello;
            }
        }
        else if (_storeSettingsService is not null)
        {
            return (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello;
        }

        return _merchelloSettings?.Value;
    }

    private static bool VerifyWebhookAuthentication(
        string payload,
        IDictionary<string, string> headers,
        string configuredSecret)
    {
        var secretBytes = Encoding.UTF8.GetBytes(configuredSecret);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);

        // 1. Prioritize official Access Worldpay Event-Signature header:
        //    Format: {keyId}/{hashFunction}/{hexSignature} (comma-separated entries for key rotation)
        if (TryGetHeader(headers, "Event-Signature", out var eventSignatureHeader))
        {
            var expectedMac = HMACSHA256.HashData(secretBytes, payloadBytes);
            var entries = eventSignatureHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var entry in entries)
            {
                var parts = entry.Split('/', StringSplitOptions.TrimEntries);
                if (parts.Length != 3)
                {
                    continue;
                }

                var keyId = parts[0];
                var hashFunction = parts[1];
                var signatureHex = parts[2];

                if (string.IsNullOrWhiteSpace(keyId) ||
                    string.IsNullOrWhiteSpace(signatureHex) ||
                    (!string.Equals(hashFunction, "SHA256", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(hashFunction, "HMAC-SHA256", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                try
                {
                    var providedBytes = Convert.FromHexString(signatureHex);
                    if (providedBytes.Length == expectedMac.Length &&
                        CryptographicOperations.FixedTimeEquals(providedBytes, expectedMac))
                    {
                        return true;
                    }
                }
                catch (FormatException)
                {
                    // Ignore malformed hex entry and continue checking remaining rotated entries
                }
            }

            // Event-Signature header was present but no entry matched — do not fall back to legacy headers
            return false;
        }

        // 2. Legacy signature header fallback (ONLY when Event-Signature is absent)
        if (TryGetHeader(headers, "Worldpay-Signature", out var signature) ||
            TryGetHeader(headers, "X-Worldpay-Signature", out signature) ||
            TryGetHeader(headers, "X-Webhook-Signature", out signature))
        {
            var normalizedSig = signature.Trim();
            if (normalizedSig.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
            {
                normalizedSig = normalizedSig["sha256=".Length..].Trim();
            }

            var expectedMac = HMACSHA256.HashData(secretBytes, payloadBytes);
            var expectedHex = Convert.ToHexString(expectedMac);
            var expectedBase64 = Convert.ToBase64String(expectedMac);

            return FixedTimeEqualsUtf8(normalizedSig.ToUpperInvariant(), expectedHex) ||
                   FixedTimeEqualsUtf8(normalizedSig, expectedBase64);
        }

        if (TryGetHeader(headers, "X-Worldpay-Webhook-Secret", out var providedSecret) ||
            TryGetHeader(headers, "X-Webhook-Secret", out providedSecret))
        {
            return FixedTimeEqualsUtf8(providedSecret.Trim(), configuredSecret);
        }

        if (TryGetHeader(headers, "Authorization", out var authHeader) &&
            authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader["Bearer ".Length..].Trim();
            return FixedTimeEqualsUtf8(token, configuredSecret);
        }

        return false;
    }

    private static bool IsAllowedApplePayValidationHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        return host.Equals("apple-pay-gateway.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-nc-pod1.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-nc-pod2.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-nc-pod3.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-nc-pod4.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-nc-pod5.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-pr-pod1.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-pr-pod2.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-pr-pod3.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-pr-pod4.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-pr-pod5.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-sh-pod1.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-sh-pod2.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-sh-pod3.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-tj-pod1.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-tj-pod2.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-tj-pod3.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-cert.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-cert.apple.com", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveWalletDisplayName(WorldPayConfig config) =>
        NullIfWhiteSpace(config.NarrativeLine1) ?? "Store";

    // WorldPay accepts only unaccented letters, digits, spaces and , . / - in the statement text
    private static string SanitizeNarrative(string? rawNarrative)
    {
        var characters = (rawNarrative ?? string.Empty)
            .Normalize(NormalizationForm.FormD)
            .Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is ' ' or ',' or '.' or '/' or '-')
            .ToArray();

        return NullIfWhiteSpace(Truncate(new string(characters).Trim(), MaxNarrativeLength)) ?? "Payment";
    }

    /// <summary>
    /// Builds a reference that is the same for every retry with one idempotency key, and unique without a key.
    /// </summary>
    private static string BuildActionReference(string prefix, string? idempotencyKey = null, int hashLength = 24)
    {
        var seed = NullIfWhiteSpace(idempotencyKey) ?? Guid.NewGuid().ToString("N");
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seed)));
        return $"{prefix}-{hash[..hashLength]}";
    }

    private static string? NormalizePem(string? pem)
    {
        if (string.IsNullOrWhiteSpace(pem))
        {
            return null;
        }

        var trimmed = pem.Trim();
        if (trimmed.Contains("\\n", StringComparison.Ordinal) && !trimmed.Contains('\n'))
        {
            return trimmed.Replace("\\n", "\n", StringComparison.Ordinal);
        }

        return trimmed;
    }

    private static T? TryDeserialize<T>(string responseBody) where T : class
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(responseBody, WorldPayJsonOptions.Default);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The payment ID is shared by every action on a payment, so it never identifies a refund
    private static string ResolveActionId(string responseBody) =>
        NullIfWhiteSpace(TryDeserialize<WorldPayPaymentResponse>(responseBody)?.CommandId) ?? RefundTransactionIds.MakeUp();

    private static bool IsPotentiallyUnsettledError(
        HttpStatusCode statusCode,
        WorldPayErrorResponse? errorResponse,
        string responseBody)
    {
        if (statusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            return true;
        }

        var combined = $"{errorResponse?.ErrorName} {errorResponse?.Message} {responseBody}";
        return combined.Contains("settle", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("not available", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("not allowed", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("authorized", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static string TruncateForLog(string? value, int maxLength = 500)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value ?? string.Empty;
        }

        return value[..maxLength] + "...";
    }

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

    /// <summary>
    /// Later captures, voids and refunds need the link data. The payment ID only identifies the payment in webhooks.
    /// </summary>
    private static string ResolveTransactionId(WorldPayPaymentResponse payment, Guid invoiceId) =>
        MarkPaymentsApi(ExtractLinkData(payment)) ?? NullIfWhiteSpace(payment.PaymentId) ?? $"wp_{invoiceId:N}_{DateTime.UtcNow:yyyyMMddHHmmss}";

    private static string? ExtractLinkData(WorldPayPaymentResponse? payment) =>
        ExtractLinkData(payment?.Links?.Self?.Href)
        ?? payment?.Actions?.Values.Select(action => ExtractLinkData(action?.Href)).FirstOrDefault(linkData => linkData is not null);

    /// <summary>
    /// Reads the link data from <c>/api/payments/{linkData}[/{action}]</c>.
    /// </summary>
    private static string? ExtractLinkData(string? href)
    {
        const string marker = "/" + PaymentsPath + "/";
        var start = href?.IndexOf(marker, StringComparison.OrdinalIgnoreCase) ?? -1;
        if (start < 0)
        {
            return null;
        }

        var linkData = href![(start + marker.Length)..].Split('/', '?', '#')[0];
        return NullIfWhiteSpace(Uri.UnescapeDataString(linkData));
    }
}
