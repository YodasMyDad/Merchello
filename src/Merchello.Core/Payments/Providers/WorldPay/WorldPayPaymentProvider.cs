using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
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
/// </summary>
/// <remarks>
/// Configuration required:
/// - serviceKey: Basic Auth username (from Implementation Manager)
/// - clientKey: Basic Auth password (from Implementation Manager)
/// - merchantEntity: Entity for billing/reporting
/// - merchantId: AccessCheckoutIdentity for Checkout SDK
/// - captureMode: automatic (default) or manual
/// - appleMerchantId / applePayMerchantCertPem / applePayMerchantKeyPem: (Optional) Apple Pay mTLS setup
/// - googleMerchantId / googlePayBusinessMerchantId: (Optional) Google Pay setup
///
/// Webhook endpoint: /umbraco/merchello/webhooks/payments/worldpay
/// Required webhook events: authorized, sentForSettlement, sentForRefund, cancelled, refused, chargedBack, refundFailed
/// </remarks>
public class WorldPayPaymentProvider : PaymentProviderBase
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

    private const string PaymentsMediaType = "application/vnd.worldpay.payments-v7+json";
    private const string ThreeDsMediaType = "application/vnd.worldpay.verifications.customers-v3.hal+json";
    private const string WorldPayPaymentAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/worldpay-payment-adapter.js";
    private const string WorldPayExpressAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/worldpay-express-adapter.js";
    private const string ApiVersion = "2024-06-01";
    private const int MaxNarrativeLength = 25;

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
        string? CountryCode,
        bool IsTestMode)
    {
        public bool IsConfigured => BaseAddress is not null && !string.IsNullOrEmpty(BasicAuthCredentials);
        public bool IsManualCapture => string.Equals(CaptureMode, "manual", StringComparison.OrdinalIgnoreCase);
    }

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
               - `chargedBack` - Chargeback opened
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

            **Basic test cards** (any future expiry, any 3-digit CVV):

            | Card Number | Result |
            |-------------|--------|
            | `4444 3333 2222 1111` | Successful transaction |
            | `4444 3333 2222 1112` | Processor Declined |
            | `5555 5555 5555 4444` | Mastercard success |
            | `3434 343434 34343` | American Express success |

            **3D Secure test cards**:

            | Card Number | Result |
            |-------------|--------|
            | `4000 0000 0000 1091` | 3DS Challenge |
            | `4000 0000 0000 1000` | 3DS Frictionless |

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
                Key = "narrativeLine1",
                Label = "Statement Descriptor",
                Description = "Text that appears on customer's statement (max 25 chars)",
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

        try
        {
            // SECURITY: Never accept or deserialize client-supplied 3DS authentication data from request.Metadata.
            // Only accept a server-verified challenge reference or execute fresh 3DS authentication server-side.
            var challengeReference = request.Metadata?.GetValueOrDefault("threeDSChallengeReference")
                ?? request.Metadata?.GetValueOrDefault("challengeReference");

            WorldPay3DSAuthentication? threeDSAuth = null;

            if (!string.IsNullOrWhiteSpace(challengeReference))
            {
                var verifyResult = await Verify3DSChallengeAsync(
                    config,
                    request.InvoiceId.ToString(),
                    challengeReference.Trim(),
                    request.IdempotencyKey,
                    cancellationToken);

                if (!string.Equals(verifyResult.Outcome, "authenticated", StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Failed($"3DS verification failed: {verifyResult.Outcome}");
                }

                threeDSAuth = verifyResult.Authentication;
            }
            else
            {
                var authResult = await Authenticate3DSAsync(config, request, cancellationToken);

                switch (authResult.Outcome)
                {
                    case "authenticated":
                        threeDSAuth = authResult.Authentication;
                        break;

                    case "challenged":
                        return new PaymentResult
                        {
                            Success = false,
                            Status = PaymentResultStatus.RequiresAction,
                            ActionRequired = new PaymentActionRequired
                            {
                                Type = "3ds_challenge",
                                ChallengeUrl = authResult.Challenge?.Url,
                                ChallengeData = new Dictionary<string, string?>
                                {
                                    ["reference"] = authResult.Challenge?.Reference,
                                    ["jwt"] = authResult.Challenge?.Jwt,
                                    ["payload"] = authResult.Challenge?.Payload,
                                    ["sessionState"] = request.PaymentMethodToken
                                }
                            },
                            ErrorMessage = "3D Secure challenge required"
                        };

                    case "authenticationFailed":
                        _logger.LogWarning("WorldPay 3DS authentication failed for invoice {InvoiceId}.", request.InvoiceId);
                        return PaymentResult.Failed("3D Secure authentication failed.", "3ds_authentication_failed");

                    case "authenticationUnavailable":
                        // Card or issuer does not support 3DS; proceed without 3DS liability shift
                        _logger.LogWarning("3DS authentication unavailable: {Outcome}. Proceeding without 3DS.", authResult.Outcome);
                        break;

                    default:
                        return PaymentResult.Failed($"3DS authentication failed: {authResult.Outcome}");
                }
            }

            var currency = request.CurrencyCode.Trim().ToUpperInvariant();
            var amountMinorUnits = ToMinorUnits(request.Amount.Value, currency);
            var isManualCapture = config.IsManualCapture;

            var authRequest = new WorldPayAuthorizationRequest
            {
                TransactionReference = request.InvoiceId.ToString(),
                Merchant = new WorldPayMerchant
                {
                    Entity = string.IsNullOrWhiteSpace(config.MerchantEntity) ? "default" : config.MerchantEntity
                },
                Instruction = new WorldPayInstruction
                {
                    Narrative = new WorldPayNarrative
                    {
                        Line1 = SanitizeNarrative(config.NarrativeLine1)
                    },
                    Value = new WorldPayValue
                    {
                        Currency = currency,
                        Amount = amountMinorUnits
                    },
                    PaymentInstrument = new WorldPayPaymentInstrument
                    {
                        Type = "card/checkout",
                        SessionHref = request.PaymentMethodToken.Trim()
                    },
                    CustomerAuthentication = threeDSAuth is not null
                        ? new WorldPayCustomerAuthentication
                        {
                            Version = threeDSAuth.Version,
                            Eci = threeDSAuth.Eci,
                            AuthenticationValue = threeDSAuth.AuthenticationValue,
                            TransactionId = threeDSAuth.TransactionId
                        }
                        : null,
                    Settlement = new WorldPaySettlement
                    {
                        Auto = !isManualCapture
                    }
                },
                Channel = "ecom"
            };

            var json = JsonSerializer.Serialize(authRequest, WorldPayJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(
                config,
                HttpMethod.Post,
                "payments/authorizations",
                PaymentsMediaType,
                json,
                PaymentsMediaType,
                idempotencyKey: request.IdempotencyKey,
                correlationId: request.InvoiceId.ToString());
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("WorldPay authorization failed: {StatusCode} - {Response}",
                    response.StatusCode, TruncateForLog(responseBody));

                var errorResponse = TryDeserializeError(responseBody);
                return PaymentResult.Failed(
                    errorResponse?.Message ?? $"Payment failed with status {(int)response.StatusCode}",
                    errorResponse?.ErrorName);
            }

            var authResponse = TryDeserialize<WorldPayAuthorizationResponse>(responseBody);
            var outcome = authResponse?.Outcome?.Trim();
            var transactionId = ExtractTransactionIdFromResponse(authResponse)
                ?? $"wp_{request.InvoiceId:N}_{DateTime.UtcNow:yyyyMMddHHmmss}";
            var resolvedAmount = FromMinorUnits(amountMinorUnits, currency);

            if (string.Equals(outcome, "sentForSettlement", StringComparison.OrdinalIgnoreCase))
            {
                return PaymentResult.Completed(transactionId, resolvedAmount);
            }

            if (string.Equals(outcome, "authorized", StringComparison.OrdinalIgnoreCase))
            {
                return isManualCapture
                    ? PaymentResult.Authorized(transactionId, resolvedAmount)
                    : PaymentResult.Completed(transactionId, resolvedAmount);
            }

            return PaymentResult.Failed($"Payment {outcome ?? "failed"}");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "HTTP error calling WorldPay API");
            return PaymentResult.Failed($"Network error: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing WorldPay payment");
            return PaymentResult.Failed(ex.Message);
        }
    }

    private async Task<WorldPay3DSAuthResponse> Authenticate3DSAsync(
        WorldPayConfig config,
        ProcessPaymentRequest request,
        CancellationToken cancellationToken)
    {
        var currency = request.CurrencyCode!.Trim().ToUpperInvariant();

        var authRequest = new WorldPay3DSAuthRequest
        {
            TransactionReference = request.InvoiceId.ToString(),
            Merchant = new WorldPayMerchant
            {
                Entity = string.IsNullOrWhiteSpace(config.MerchantEntity) ? "default" : config.MerchantEntity
            },
            Instruction = new WorldPay3DSInstruction
            {
                PaymentInstrument = new WorldPay3DSPaymentInstrument
                {
                    Type = "card/checkout",
                    SessionHref = request.PaymentMethodToken!.Trim(),
                    CardHolderName = request.CustomerName,
                    BillingAddress = ExtractBillingAddress(request)
                },
                Value = new WorldPayValue
                {
                    Currency = currency,
                    Amount = ToMinorUnits(request.Amount!.Value, currency)
                }
            },
            DeviceData = ExtractDeviceData(request),
            Challenge = new WorldPay3DSChallenge
            {
                WindowSize = request.Metadata?.GetValueOrDefault("challengeWindowSize") ?? "390x400",
                Preference = "noPreference",
                ReturnUrl = SanitizeThreeDsReturnUrl(request.Metadata?.GetValueOrDefault("returnUrl") ?? request.ReturnUrl)
            },
            RiskData = new WorldPay3DSRiskData
            {
                Account = new WorldPay3DSAccount
                {
                    PreviousSuspiciousActivity = false,
                    Type = string.IsNullOrEmpty(request.CustomerEmail) ? "guest" : "registeredUser",
                    Email = request.CustomerEmail
                }
            }
        };

        var json = JsonSerializer.Serialize(authRequest, WorldPayJsonOptions.Default);

        using var httpRequest = CreateHttpRequest(
            config,
            HttpMethod.Post,
            "verifications/customers/3ds/authentication",
            ThreeDsMediaType,
            json,
            ThreeDsMediaType,
            idempotencyKey: null,
            correlationId: request.InvoiceId.ToString());

        using var response = await SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("WorldPay 3DS authentication failed: {StatusCode} - {Response}",
                response.StatusCode, TruncateForLog(responseBody));

            return new WorldPay3DSAuthResponse { Outcome = "authenticationFailed" };
        }

        var authResponse = TryDeserialize<WorldPay3DSAuthResponse>(responseBody);
        return authResponse ?? new WorldPay3DSAuthResponse { Outcome = "authenticationFailed" };
    }

    private async Task<WorldPay3DSAuthResponse> Verify3DSChallengeAsync(
        WorldPayConfig config,
        string transactionReference,
        string challengeReference,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var verifyRequest = new WorldPay3DSVerifyRequest
        {
            TransactionReference = transactionReference,
            Merchant = new WorldPayMerchant
            {
                Entity = string.IsNullOrWhiteSpace(config.MerchantEntity) ? "default" : config.MerchantEntity
            },
            Challenge = new WorldPay3DSChallengeVerify
            {
                Reference = challengeReference
            }
        };

        var json = JsonSerializer.Serialize(verifyRequest, WorldPayJsonOptions.Default);

        using var httpRequest = CreateHttpRequest(
            config,
            HttpMethod.Post,
            "verifications/customers/3ds/verification",
            ThreeDsMediaType,
            json,
            ThreeDsMediaType,
            idempotencyKey: idempotencyKey,
            correlationId: transactionReference);

        using var response = await SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("WorldPay 3DS verification failed: {StatusCode} - {Response}",
                response.StatusCode, TruncateForLog(responseBody));

            return new WorldPay3DSAuthResponse { Outcome = "verificationFailed" };
        }

        var verifyResponse = TryDeserialize<WorldPay3DSAuthResponse>(responseBody);
        return verifyResponse ?? new WorldPay3DSAuthResponse { Outcome = "verificationFailed" };
    }

    private static WorldPay3DSDeviceData? ExtractDeviceData(ProcessPaymentRequest request)
    {
        if (request.Metadata is null)
            return null;

        return new WorldPay3DSDeviceData
        {
            CollectionReference = request.Metadata.GetValueOrDefault("ddcCollectionReference"),
            AcceptHeader = request.Metadata.GetValueOrDefault("acceptHeader") ?? "text/html",
            UserAgentHeader = request.Metadata.GetValueOrDefault("userAgent"),
            BrowserLanguage = request.Metadata.GetValueOrDefault("browserLanguage") ?? "en-GB",
            IpAddress = request.Metadata.GetValueOrDefault("ipAddress"),
            BrowserScreenHeight = int.TryParse(request.Metadata.GetValueOrDefault("screenHeight"), out var h) ? h : null,
            BrowserScreenWidth = int.TryParse(request.Metadata.GetValueOrDefault("screenWidth"), out var w) ? w : null,
            BrowserColorDepth = NormalizeEmvColorDepth(request.Metadata.GetValueOrDefault("colorDepth")),
            TimeZone = request.Metadata.GetValueOrDefault("timeZone"),
            BrowserJavaEnabled = false,
            BrowserJavascriptEnabled = true
        };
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

    private static WorldPay3DSBillingAddress? ExtractBillingAddress(ProcessPaymentRequest request)
    {
        if (request.Metadata is null)
            return null;

        var address1 = request.Metadata.GetValueOrDefault("billingAddress1");
        if (string.IsNullOrEmpty(address1))
            return null;

        return new WorldPay3DSBillingAddress
        {
            Address1 = address1,
            Address2 = request.Metadata.GetValueOrDefault("billingAddress2"),
            City = request.Metadata.GetValueOrDefault("billingCity"),
            PostalCode = request.Metadata.GetValueOrDefault("billingPostalCode"),
            CountryCode = request.Metadata.GetValueOrDefault("billingCountryCode") ?? "GB"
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
                ["displayName"] = SanitizeNarrative(config.NarrativeLine1, "Store")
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
                    ? SanitizeNarrative(config.NarrativeLine1, "Store")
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

        try
        {
            var instrumentType = request.MethodAlias?.Trim().ToLowerInvariant() switch
            {
                "applepay" => "card/wallet+applepay",
                "googlepay" => "card/wallet+googlepay",
                _ => "card/wallet"
            };

            var currency = request.Currency.Trim().ToUpperInvariant();
            var amountMinorUnits = ToMinorUnits(request.Amount, currency);
            var expressTransactionRef = request.ProviderData?.TryGetValue("invoiceId", out var invoiceIdStr) == true &&
                                        Guid.TryParse(invoiceIdStr, out var expressInvoiceGuid) &&
                                        expressInvoiceGuid != Guid.Empty
                ? expressInvoiceGuid.ToString()
                : $"exp_{Guid.NewGuid():N}"[..20];
            var isManualCapture = config.IsManualCapture;

            var authRequest = new WorldPayAuthorizationRequest
            {
                TransactionReference = expressTransactionRef,
                Merchant = new WorldPayMerchant
                {
                    Entity = string.IsNullOrWhiteSpace(config.MerchantEntity) ? "default" : config.MerchantEntity
                },
                Instruction = new WorldPayInstruction
                {
                    Narrative = new WorldPayNarrative
                    {
                        Line1 = SanitizeNarrative(config.NarrativeLine1)
                    },
                    Value = new WorldPayValue
                    {
                        Currency = currency,
                        Amount = amountMinorUnits
                    },
                    PaymentInstrument = new WorldPayPaymentInstrument
                    {
                        Type = instrumentType,
                        WalletToken = request.PaymentToken
                    },
                    Settlement = new WorldPaySettlement
                    {
                        Auto = !isManualCapture
                    }
                },
                Channel = "ecom"
            };

            var idempotencyKey = request.ProviderData?.GetValueOrDefault("idempotencyKey");
            var json = JsonSerializer.Serialize(authRequest, WorldPayJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(
                config,
                HttpMethod.Post,
                "payments/authorizations",
                PaymentsMediaType,
                json,
                PaymentsMediaType,
                idempotencyKey: idempotencyKey,
                correlationId: expressTransactionRef);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("WorldPay express checkout failed: {StatusCode} - {Response}",
                    response.StatusCode, TruncateForLog(responseBody));

                var errorResponse = TryDeserializeError(responseBody);
                return ExpressCheckoutResult.Failed(
                    errorResponse?.Message ?? $"Payment failed with status {(int)response.StatusCode}",
                    errorResponse?.ErrorName);
            }

            var authResponse = TryDeserialize<WorldPayAuthorizationResponse>(responseBody);
            var outcome = authResponse?.Outcome?.Trim();
            var transactionId = ExtractTransactionIdFromResponse(authResponse)
                ?? $"wp_exp_{DateTime.UtcNow:yyyyMMddHHmmss}";
            var resolvedAmount = FromMinorUnits(amountMinorUnits, currency);

            if (string.Equals(outcome, "sentForSettlement", StringComparison.OrdinalIgnoreCase))
            {
                return ExpressCheckoutResult.Completed(transactionId, resolvedAmount);
            }

            if (string.Equals(outcome, "authorized", StringComparison.OrdinalIgnoreCase))
            {
                return new ExpressCheckoutResult
                {
                    Success = true,
                    Status = isManualCapture ? PaymentResultStatus.Authorized : PaymentResultStatus.Completed,
                    TransactionId = transactionId,
                    Amount = resolvedAmount
                };
            }

            return ExpressCheckoutResult.Failed($"Payment {outcome ?? "failed"}");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "HTTP error calling WorldPay API for express checkout");
            return ExpressCheckoutResult.Failed($"Network error: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing WorldPay express checkout");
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
    public override async Task<PaymentCaptureResult> CapturePaymentAsync(
        string transactionId,
        decimal? amount,
        string? currencyCode,
        CancellationToken cancellationToken = default)
    {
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
            var escapedLinkData = Uri.EscapeDataString(transactionId.Trim());
            string settleUrl;
            string? jsonBody;

            if (amount.HasValue)
            {
                var normalizedCurrency = currencyCode!.Trim().ToUpperInvariant();
                settleUrl = $"payments/settlements/partials/{escapedLinkData}";

                var partialRequest = new
                {
                    value = new
                    {
                        currency = normalizedCurrency,
                        amount = ToMinorUnits(amount.Value, normalizedCurrency)
                    },
                    reference = BuildActionReference("ps", transactionId),
                    sequence = new
                    {
                        number = 1,
                        total = 1
                    }
                };
                jsonBody = JsonSerializer.Serialize(partialRequest, WorldPayJsonOptions.Default);
            }
            else
            {
                settleUrl = $"payments/settlements/full/{escapedLinkData}";
                jsonBody = null;
            }

            using var httpRequest = CreateHttpRequest(
                config,
                HttpMethod.Post,
                settleUrl,
                PaymentsMediaType,
                jsonBody,
                jsonBody is not null ? PaymentsMediaType : null,
                idempotencyKey: null,
                correlationId: transactionId);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("WorldPay capture failed: {StatusCode} - {Response}",
                    response.StatusCode, TruncateForLog(responseBody));

                var errorResponse = TryDeserializeError(responseBody);
                return PaymentCaptureResult.Failure(
                    errorResponse?.Message ?? $"Capture failed with status {(int)response.StatusCode}",
                    errorResponse?.ErrorName);
            }

            var resolvedAmount = amount ?? TryExtractResponseAmount(responseBody, currencyCode ?? config.DefaultCurrency) ?? 0m;
            return PaymentCaptureResult.Successful(
                transactionId: transactionId,
                amount: resolvedAmount);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error capturing WorldPay payment");
            return PaymentCaptureResult.Failure(ex.Message);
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
            var escapedLinkData = Uri.EscapeDataString(transactionId.Trim());
            var cancelUrl = $"payments/authorizations/cancellations/{escapedLinkData}";

            using var httpRequest = CreateHttpRequest(
                config,
                HttpMethod.Post,
                cancelUrl,
                PaymentsMediaType,
                jsonBody: null,
                contentMediaType: null,
                idempotencyKey: null,
                correlationId: transactionId);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("WorldPay void/cancellation failed: {StatusCode} - {Response}",
                    response.StatusCode, TruncateForLog(responseBody));

                var errorResponse = TryDeserializeError(responseBody);
                return PaymentVoidResult.Failure(
                    errorResponse?.Message ?? $"Void failed with status {(int)response.StatusCode}",
                    errorResponse?.ErrorName);
            }

            var resolvedId = TryExtractCommandOrPaymentId(responseBody) ?? transactionId;
            return PaymentVoidResult.Successful(resolvedId);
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
            return RefundResult.Failure("WorldPay is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Failure("Transaction ID is required for WorldPay refund.");
        }

        if (request.Amount.HasValue && request.Amount.Value <= 0m)
        {
            return RefundResult.Failure("Refund amount must be greater than zero.");
        }

        try
        {
            var escapedLinkData = Uri.EscapeDataString(request.TransactionId.Trim());

            var isFullRefund = !request.Amount.HasValue ||
                               (!request.IsPartialRefund &&
                                request.OriginalAmount.HasValue &&
                                request.Amount.Value >= request.OriginalAmount.Value);

            if (!isFullRefund)
            {
                if (string.IsNullOrWhiteSpace(request.CurrencyCode))
                {
                    return RefundResult.Failure("Currency code is required for WorldPay partial refund.");
                }

                var currency = request.CurrencyCode.Trim().ToUpperInvariant();
                var partialUrl = $"payments/settlements/refunds/partials/{escapedLinkData}";
                var partialBody = new
                {
                    value = new
                    {
                        currency,
                        amount = ToMinorUnits(request.Amount!.Value, currency)
                    },
                    reference = BuildActionReference("pr", request.TransactionId, request.IdempotencyKey)
                };

                var json = JsonSerializer.Serialize(partialBody, WorldPayJsonOptions.Default);
                using var httpRequest = CreateHttpRequest(
                    config,
                    HttpMethod.Post,
                    partialUrl,
                    PaymentsMediaType,
                    json,
                    PaymentsMediaType,
                    idempotencyKey: request.IdempotencyKey,
                    correlationId: request.PaymentId.ToString());
                using var response = await SendAsync(httpRequest, cancellationToken);
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("WorldPay partial refund failed: {StatusCode} - {Response}",
                        response.StatusCode, TruncateForLog(responseBody));

                    var errorResponse = TryDeserializeError(responseBody);
                    return RefundResult.Failure(
                        errorResponse?.Message ?? $"Partial refund failed with status {(int)response.StatusCode}",
                        errorResponse?.ErrorName);
                }

                var refundTxId = TryExtractCommandId(responseBody)
                    ?? Guid.NewGuid().ToString("N");
                return RefundResult.Successful(refundTxId, request.Amount.Value);
            }

            // Full refund: call payments/settlements/refunds/full/{linkData} first
            var fullRefundUrl = $"payments/settlements/refunds/full/{escapedLinkData}";
            using var fullRefundRequest = CreateHttpRequest(
                config,
                HttpMethod.Post,
                fullRefundUrl,
                PaymentsMediaType,
                jsonBody: null,
                contentMediaType: null,
                idempotencyKey: request.IdempotencyKey,
                correlationId: request.PaymentId.ToString());
            using var fullRefundResponse = await SendAsync(fullRefundRequest, cancellationToken);
            var fullRefundBody = await fullRefundResponse.Content.ReadAsStringAsync(cancellationToken);

            if (fullRefundResponse.IsSuccessStatusCode)
            {
                var refundTxId = TryExtractCommandId(fullRefundBody)
                    ?? Guid.NewGuid().ToString("N");
                var refundedAmount = request.Amount
                    ?? request.OriginalAmount
                    ?? TryExtractResponseAmount(fullRefundBody, request.CurrencyCode ?? config.DefaultCurrency)
                    ?? 0m;
                return RefundResult.Successful(refundTxId, refundedAmount);
            }

            var fullRefundError = TryDeserializeError(fullRefundBody);

            // Fall back to authorization cancellation ONLY if the payment appears unsettled
            if (IsPotentiallyUnsettledError(fullRefundResponse.StatusCode, fullRefundError, fullRefundBody))
            {
                var cancelUrl = $"payments/authorizations/cancellations/{escapedLinkData}";
                using var cancelRequest = CreateHttpRequest(
                    config,
                    HttpMethod.Post,
                    cancelUrl,
                    PaymentsMediaType,
                    jsonBody: null,
                    contentMediaType: null,
                    idempotencyKey: request.IdempotencyKey,
                    correlationId: request.PaymentId.ToString());
                using var cancelResponse = await SendAsync(cancelRequest, cancellationToken);
                var cancelBody = await cancelResponse.Content.ReadAsStringAsync(cancellationToken);

                if (cancelResponse.IsSuccessStatusCode)
                {
                    var cancelTxId = TryExtractCommandId(cancelBody)
                        ?? Guid.NewGuid().ToString("N");
                    return RefundResult.Successful(
                        cancelTxId,
                        request.Amount ?? request.OriginalAmount ?? 0m);
                }

                _logger.LogWarning(
                    "WorldPay full refund ({RefundStatus}) and unsettled cancellation fallback ({CancelStatus}) both failed for {TransactionId}",
                    fullRefundResponse.StatusCode,
                    cancelResponse.StatusCode,
                    request.TransactionId);
            }
            else
            {
                _logger.LogWarning("WorldPay full refund failed: {StatusCode} - {Response}",
                    fullRefundResponse.StatusCode, TruncateForLog(fullRefundBody));
            }

            return RefundResult.Failure(
                fullRefundError?.Message ?? $"Refund failed with status {(int)fullRefundResponse.StatusCode}",
                fullRefundError?.ErrorName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error refunding WorldPay payment");
            return RefundResult.Failure(ex.Message);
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

            Guid? invoiceId = null;
            if (!string.IsNullOrWhiteSpace(txRef) && Guid.TryParse(txRef, out var parsedInvoiceId))
            {
                invoiceId = parsedInvoiceId;
            }

            var eventType = normalizedType switch
            {
                "authorized" => WebhookEventType.PaymentCompleted,
                "sentforsettlement" => WebhookEventType.PaymentCompleted,
                "sentforrefund" or "refunded" => WebhookEventType.RefundCompleted,
                "cancelled" or "sentforcancellation" => WebhookEventType.PaymentCancelled,
                "refused" => WebhookEventType.PaymentFailed,
                "chargedback" or "chargebackopened" => WebhookEventType.DisputeOpened,
                "refundfailed" => WebhookEventType.Unknown,
                _ => WebhookEventType.Unknown
            };

            string? originalTransactionId = null;
            string transactionId;

            if (eventType is WebhookEventType.RefundCompleted or WebhookEventType.DisputeOpened)
            {
                originalTransactionId = !string.IsNullOrWhiteSpace(paymentId) ? paymentId : txRef;
                transactionId = !string.IsNullOrWhiteSpace(commandId)
                    ? commandId
                    : (!string.IsNullOrWhiteSpace(paymentId)
                        ? paymentId
                        : (txRef ?? $"wp_webhook_{DateTime.UtcNow:yyyyMMddHHmmss}"));
            }
            else
            {
                transactionId = !string.IsNullOrWhiteSpace(paymentId)
                    ? paymentId
                    : (txRef ?? $"wp_webhook_{DateTime.UtcNow:yyyyMMddHHmmss}");
            }

            if (normalizedType == "refundfailed")
            {
                _logger.LogWarning(
                    "WorldPay refundFailed webhook received for transaction {TransactionId} (invoice {InvoiceId}). " +
                    "Ignoring without altering original payment status.",
                    transactionId,
                    invoiceId);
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

            return Task.FromResult(WebhookProcessingResult.Successful(
                eventType: eventType,
                transactionId: transactionId,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                currencyCode: webhookCurrency,
                originalTransactionId: originalTransactionId,
                isAuthorizedOnly: string.Equals(normalizedType, "authorized", StringComparison.Ordinal)));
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
                EventType = "chargedBack",
                DisplayName = "Charged Back",
                Description = "Fired when a chargeback/dispute is opened against a payment.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeOpened
            },
            new()
            {
                EventType = "refundFailed",
                DisplayName = "Refund Failed",
                Description = "Fired when a refund fails (logged without failing the original payment).",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.Unknown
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
                || string.Equals(parameters.EventType, "refunded", StringComparison.OrdinalIgnoreCase);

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
        string acceptMediaType,
        string? jsonBody = null,
        string? contentMediaType = null,
        string? idempotencyKey = null,
        string? correlationId = null)
    {
        var request = new HttpRequestMessage(method, new Uri(config.BaseAddress!, relativeUri));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", config.BasicAuthCredentials);
        request.Headers.Add("WP-Api-Version", ApiVersion);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(acceptMediaType));

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey.Trim());
        }

        var effectiveCorrelationId = !string.IsNullOrWhiteSpace(correlationId)
            ? correlationId.Trim()
            : (!string.IsNullOrWhiteSpace(idempotencyKey) ? idempotencyKey.Trim() : null);
        if (!string.IsNullOrWhiteSpace(effectiveCorrelationId))
        {
            request.Headers.TryAddWithoutValidation("WP-CorrelationId", effectiveCorrelationId);
        }

        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, contentMediaType ?? PaymentsMediaType);
        }

        return request;
    }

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
            try
            {
                using var scope = _serviceScopeFactory.CreateScope();
                var scopedSettingsService = scope.ServiceProvider.GetService<IMerchelloStoreSettingsService>();
                if (scopedSettingsService is not null)
                {
                    return (await scopedSettingsService.GetRuntimeSettingsAsync(ct)).Merchello;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to resolve runtime store settings via scope in WorldPayPaymentProvider; falling back.");
            }
        }
        else if (_storeSettingsService is not null)
        {
            try
            {
                return (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to resolve runtime store settings in WorldPayPaymentProvider; falling back to appsettings.");
            }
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

    private static string SanitizeNarrative(string? rawNarrative, string fallback = "Payment")
    {
        if (string.IsNullOrWhiteSpace(rawNarrative))
        {
            return fallback;
        }

        var builder = new StringBuilder(Math.Min(rawNarrative.Length, MaxNarrativeLength));
        foreach (var ch in rawNarrative.Trim())
        {
            if (char.IsControl(ch))
            {
                continue;
            }

            builder.Append(ch);
            if (builder.Length == MaxNarrativeLength)
            {
                break;
            }
        }

        var sanitized = builder.ToString().Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? fallback : sanitized;
    }

    private static string BuildActionReference(string prefix, string transactionId, string? idempotencyKey = null)
    {
        var seed = !string.IsNullOrWhiteSpace(idempotencyKey)
            ? idempotencyKey.Trim()
            : $"{transactionId}:{Guid.NewGuid():N}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed))).ToLowerInvariant();
        return $"{prefix}-{hash[..24]}";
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

    private static WorldPayErrorResponse? TryDeserializeError(string responseBody) =>
        TryDeserialize<WorldPayErrorResponse>(responseBody);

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

    private static string? TryExtractCommandId(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (doc.RootElement.TryGetProperty("commandId", out var cmdProp) &&
                cmdProp.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(cmdProp.GetString()))
            {
                return cmdProp.GetString();
            }
        }
        catch (JsonException)
        {
            // Ignore non-JSON or empty responses
        }

        return null;
    }

    private static string? TryExtractCommandOrPaymentId(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (doc.RootElement.TryGetProperty("commandId", out var cmdProp) &&
                cmdProp.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(cmdProp.GetString()))
            {
                return cmdProp.GetString();
            }

            if (doc.RootElement.TryGetProperty("paymentId", out var payProp) &&
                payProp.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(payProp.GetString()))
            {
                return payProp.GetString();
            }
        }
        catch (JsonException)
        {
            // Ignore non-JSON or empty responses
        }

        return null;
    }

    private decimal? TryExtractResponseAmount(string responseBody, string currencyCode)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (doc.RootElement.TryGetProperty("value", out var valueEl) &&
                valueEl.ValueKind == JsonValueKind.Object &&
                valueEl.TryGetProperty("amount", out var amountEl) &&
                amountEl.TryGetInt64(out var minorUnits))
            {
                var currency = valueEl.TryGetProperty("currency", out var currEl) && currEl.ValueKind == JsonValueKind.String
                    ? currEl.GetString() ?? currencyCode
                    : currencyCode;
                return FromMinorUnits(minorUnits, currency);
            }
        }
        catch (JsonException)
        {
            // Ignore non-JSON response
        }

        return null;
    }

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

    private static string? ExtractTransactionIdFromResponse(WorldPayAuthorizationResponse? response)
    {
        if (response is null)
        {
            return null;
        }

        string?[] candidateHrefs =
        [
            response.Links?.Settle?.Href,
            response.Links?.PartialSettle?.Href,
            response.Links?.Refund?.Href,
            response.Links?.PartialRefund?.Href,
            response.Links?.Cancel?.Href,
            response.Links?.Events?.Href
        ];

        foreach (var href in candidateHrefs)
        {
            var extracted = ExtractLastPathSegment(href);
            if (!string.IsNullOrWhiteSpace(extracted))
            {
                return extracted;
            }
        }

        return !string.IsNullOrWhiteSpace(response.PaymentId)
            ? response.PaymentId.Trim()
            : null;
    }

    private static string? ExtractLastPathSegment(string? href)
    {
        if (string.IsNullOrWhiteSpace(href))
        {
            return null;
        }

        var withoutQuery = href.Split('?', '#')[0].TrimEnd('/');
        var lastSlash = withoutQuery.LastIndexOf('/');
        var segment = lastSlash >= 0 ? withoutQuery[(lastSlash + 1)..] : withoutQuery;
        return string.IsNullOrWhiteSpace(segment) ? null : segment;
    }
}
