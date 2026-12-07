using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.WorldPay.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Payments.Providers.WorldPay;

/// <summary>
/// WorldPay payment provider using the Access Worldpay platform (REST API).
/// Supports credit cards via Checkout SDK (hosted fields), Apple Pay, and Google Pay.
/// </summary>
/// <remarks>
/// Configuration required:
/// - serviceKey: Basic Auth username (from Implementation Manager)
/// - clientKey: Basic Auth password (from Implementation Manager)
/// - merchantEntity: Entity for billing/reporting
/// - appleMerchantId: (Optional) Apple Pay Merchant ID
/// - googleMerchantId: (Optional) Google Pay Merchant ID
///
/// Webhook endpoint: /umbraco/merchello/webhooks/payments/worldpay
/// Required webhook events: authorized, sentForSettlement, refused, refundFailed
/// </remarks>
public class WorldPayPaymentProvider(
    ILogger<WorldPayPaymentProvider> logger,
    ICurrencyService? currencyService = null,
    IHttpClientFactory? httpClientFactory = null,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : PaymentProviderBase
{
    private static readonly Lazy<HttpClient> FallbackHttpClient = new(() => new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(30)
    });

    private const string PaymentsMediaType = "application/vnd.worldpay.payments-v7+json";
    private const string ThreeDsMediaType = "application/vnd.worldpay.verifications.customers-v3.hal+json";

    private Uri? _baseAddress;
    private string? _basicAuthCredentials;
    private string? _webhookSecret;
    private string? _merchantEntity;
    private string? _merchantId; // AccessCheckoutIdentity for SDK
    private string? _appleMerchantId;
    private string? _appleMerchantDomain;
    private string? _googleMerchantId;
    private string? _narrativeLine1; // Statement descriptor
    private string _defaultCurrency = "GBP"; // Default currency for payments

    private bool IsConfigured => _baseAddress != null && !string.IsNullOrEmpty(_basicAuthCredentials);

    /// <summary>
    /// URL to the WorldPay payment adapter script (cards).
    /// </summary>
    private const string WorldPayPaymentAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/worldpay-payment-adapter.js";

    /// <summary>
    /// URL to the WorldPay express checkout adapter script (Apple Pay, Google Pay).
    /// </summary>
    private const string WorldPayExpressAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/worldpay-express-adapter.js";

    /// <summary>
    /// API version header value for Access Worldpay.
    /// </summary>
    private const string ApiVersion = "2025-01-01";

    /// <summary>
    /// SVG icon for card payments.
    /// </summary>
    private const string CardIconSvg = """<svg viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg"><rect x="2" y="5" width="20" height="14" rx="2" stroke="currentColor" stroke-width="1.5"/><path d="M2 9h20" stroke="currentColor" stroke-width="1.5"/><rect x="5" y="13" width="5" height="2" rx="0.5" fill="currentColor" opacity="0.5"/></svg>""";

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

            ### 3. Configure Webhooks

            Contact your Implementation Manager to configure webhooks:
            1. Provide your webhook URL:
               ```
               https://your-site.com/umbraco/merchello/webhooks/payments/worldpay
               ```
            2. Request these events be enabled:
               - `authorized` - Payment authorized
               - `sentForSettlement` - Payment submitted for settlement
               - `refused` - Payment declined
               - `refundFailed` - Refund unsuccessful
               - Chargeback events (if needed)

            ### 4. Enable Apple Pay (Optional)

            Apple Pay requires additional setup:
            1. Create an Apple Merchant ID at developer.apple.com
            2. Request a CSR from your WorldPay Implementation Manager
            3. Create a payment processing certificate using the CSR
            4. Register and verify your domain with Apple
            5. Enter your Apple Merchant ID in the configuration

            ### 5. Enable Google Pay (Optional)

            Google Pay setup:
            1. Request Google Pay enablement from your Implementation Manager
            2. You will receive a Gateway Merchant ID
            3. For production, complete Google Pay merchant registration at pay.google.com
            4. Enter your Google Merchant ID in the configuration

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
                Key = "narrativeLine1",
                Label = "Statement Descriptor",
                Description = "Text that appears on customer's statement (max 25 chars)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "Your Store Name"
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
                Key = "googleMerchantId",
                Label = "Google Pay Merchant ID",
                Description = "Optional: Your Google Pay Merchant ID for Google Pay support",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "Your Gateway Merchant ID"
            },
            new()
            {
                Key = "webhookSecret",
                Label = "Webhook Secret",
                Description = "Shared secret or HMAC signing key used to authenticate incoming WorldPay webhooks",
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

        var serviceKey = configuration?.GetValue("serviceKey");
        var clientKey = configuration?.GetValue("clientKey");
        _webhookSecret = configuration?.GetValue("webhookSecret");
        _merchantEntity = configuration?.GetValue("merchantEntity");
        _merchantId = configuration?.GetValue("merchantId");
        _narrativeLine1 = configuration?.GetValue("narrativeLine1");
        _appleMerchantId = configuration?.GetValue("appleMerchantId");
        _appleMerchantDomain = configuration?.GetValue("appleMerchantDomain");
        _googleMerchantId = configuration?.GetValue("googleMerchantId");
        _defaultCurrency = configuration?.GetValue("defaultCurrency") ?? "GBP";

        if (!string.IsNullOrEmpty(serviceKey) && !string.IsNullOrEmpty(clientKey))
        {
            _baseAddress = new Uri(IsTestMode
                ? "https://try.access.worldpay.com/"
                : "https://access.worldpay.com/");
            _basicAuthCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{serviceKey}:{clientKey}"));
        }
        else
        {
            _baseAddress = null;
            _basicAuthCredentials = null;
        }
    }

    /// <summary>
    /// Whether the provider is configured in test mode.
    /// </summary>
    public bool IsTestMode => Configuration?.IsTestMode ?? true;

    // =====================================================
    // Payment Flow
    // =====================================================

    /// <inheritdoc />
    public override async Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_merchantId))
        {
            return PaymentSessionResult.Failed(
                "WorldPay is not configured. Please add your API credentials.");
        }

        var methodAlias = request.MethodAlias ?? "cards";

        // For cards, return hosted fields configuration
        if (methodAlias == "cards")
        {
            return PaymentSessionResult.HostedFields(
                providerAlias: Metadata.Alias,
                methodAlias: methodAlias,
                adapterUrl: WorldPayPaymentAdapterUrl,
                jsSdkUrl: IsTestMode
                    ? "https://try.access.worldpay.com/access-checkout/v2/checkout.js"
                    : "https://access.worldpay.com/access-checkout/v2/checkout.js",
                sdkConfig: new Dictionary<string, object>
                {
                    ["merchantId"] = _merchantId,
                    ["isTestMode"] = IsTestMode,
                    ["amount"] = request.Amount,
                    ["currency"] = request.Currency,
                    ["invoiceId"] = request.InvoiceId.ToString()
                },
                sessionId: request.InvoiceId.ToString());
        }

        var countryCode = await ResolveMerchantCountryCodeAsync(cancellationToken);

        // For wallet methods, return widget configuration
        return PaymentSessionResult.Widget(
            providerAlias: Metadata.Alias,
            methodAlias: methodAlias,
            adapterUrl: WorldPayExpressAdapterUrl,
            jsSdkUrl: methodAlias == "googlepay"
                ? "https://pay.google.com/gp/p/js/pay.js"
                : "", // Apple Pay SDK is built into Safari
            sdkConfig: new Dictionary<string, object>
            {
                ["merchantId"] = _merchantId,
                ["merchantEntity"] = _merchantEntity ?? "",
                ["appleMerchantId"] = _appleMerchantId ?? "",
                ["googleMerchantId"] = _googleMerchantId ?? "",
                ["isTestMode"] = IsTestMode,
                ["amount"] = request.Amount,
                ["currency"] = request.Currency.ToUpperInvariant(),
                ["invoiceId"] = request.InvoiceId.ToString(),
                ["countryCode"] = countryCode,
                ["returnUrl"] = request.ReturnUrl ?? "",
                ["cancelUrl"] = request.CancelUrl ?? ""
            },
            sessionId: request.InvoiceId.ToString());
    }

    /// <inheritdoc />
    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return PaymentResult.Failed("WorldPay is not configured.");
        }

        if (string.IsNullOrEmpty(request.PaymentMethodToken))
        {
            return PaymentResult.Failed("Payment session state is required.");
        }

        try
        {
            // Check if this is a 3DS challenge completion
            var challengeReference = request.Metadata?.GetValueOrDefault("challengeReference");
            var stored3DSAuth = request.Metadata?.GetValueOrDefault("threeDSAuthentication");

            WorldPay3DSAuthentication? threeDSAuth = null;

            // If we have stored 3DS authentication data, use it
            if (!string.IsNullOrEmpty(stored3DSAuth))
            {
                threeDSAuth = JsonSerializer.Deserialize<WorldPay3DSAuthentication>(stored3DSAuth, WorldPayJsonOptions.Default);
            }
            // If completing a challenge, verify it first
            else if (!string.IsNullOrEmpty(challengeReference))
            {
                var verifyResult = await Verify3DSChallengeAsync(
                    request.InvoiceId.ToString(),
                    challengeReference,
                    cancellationToken);

                if (verifyResult.Outcome != "authenticated")
                {
                    return PaymentResult.Failed($"3DS verification failed: {verifyResult.Outcome}");
                }

                threeDSAuth = verifyResult.Authentication;
            }
            // Otherwise, initiate 3DS authentication
            else
            {
                var authResult = await Authenticate3DSAsync(request, cancellationToken);

                switch (authResult.Outcome)
                {
                    case "authenticated":
                        threeDSAuth = authResult.Authentication;
                        break;

                    case "challenged":
                        // Return a special result that indicates a challenge is required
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
                        logger.LogWarning("WorldPay 3DS authentication failed for invoice {InvoiceId}.", request.InvoiceId);
                        return PaymentResult.Failed("3D Secure authentication failed.", "3ds_authentication_failed");

                    case "authenticationUnavailable":
                        // Card or issuer does not support 3DS; proceed without 3DS liability shift
                        logger.LogWarning("3DS authentication unavailable: {Outcome}. Proceeding without 3DS.", authResult.Outcome);
                        break;

                    default:
                        return PaymentResult.Failed($"3DS authentication failed: {authResult.Outcome}");
                }
            }

            if (string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                return PaymentResult.Failed("Currency code is required for WorldPay payment.");
            }

            var currency = request.CurrencyCode.Trim().ToUpperInvariant();
            var amountMinorUnits = ToMinorUnits(request.Amount ?? 0m, currency);

            // Build authorization request with 3DS data if available
            var authRequest = new WorldPayAuthorizationRequest
            {
                TransactionReference = request.InvoiceId.ToString(),
                Merchant = new WorldPayMerchant
                {
                    Entity = _merchantEntity ?? "default"
                },
                Instruction = new WorldPayInstruction
                {
                    Narrative = new WorldPayNarrative
                    {
                        Line1 = _narrativeLine1 ?? "Payment"
                    },
                    Value = new WorldPayValue
                    {
                        Currency = currency,
                        Amount = amountMinorUnits
                    },
                    PaymentInstrument = new WorldPayPaymentInstrument
                    {
                        Type = "card/checkout",
                        SessionState = request.PaymentMethodToken
                    },
                    // Include 3DS authentication data if available
                    CustomerAuthentication = threeDSAuth != null ? new WorldPayCustomerAuthentication
                    {
                        Version = threeDSAuth.Version,
                        Eci = threeDSAuth.Eci,
                        AuthenticationValue = threeDSAuth.AuthenticationValue,
                        TransactionId = threeDSAuth.TransactionId
                    } : null
                },
                Channel = "ecom"
            };

            var json = JsonSerializer.Serialize(authRequest, WorldPayJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(HttpMethod.Post, "payments/authorizations", PaymentsMediaType, json, PaymentsMediaType);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("WorldPay authorization failed: {StatusCode} - {Response}",
                    response.StatusCode, responseBody);

                var errorResponse = JsonSerializer.Deserialize<WorldPayErrorResponse>(responseBody, WorldPayJsonOptions.Default);
                return PaymentResult.Failed(
                    errorResponse?.Message ?? $"Payment failed with status {response.StatusCode}",
                    errorResponse?.ErrorName);
            }

            var authResponse = JsonSerializer.Deserialize<WorldPayAuthorizationResponse>(responseBody, WorldPayJsonOptions.Default);

            if (authResponse?.Outcome == "authorized")
            {
                // Extract transaction ID from response links or generate one
                var transactionId = ExtractTransactionIdFromLinks(authResponse.Links) ??
                                    $"wp_{request.InvoiceId}_{DateTime.UtcNow:yyyyMMddHHmmss}";

                return new PaymentResult
                {
                    Success = true,
                    TransactionId = transactionId,
                    Amount = FromMinorUnits(amountMinorUnits, currency),
                    Status = PaymentResultStatus.Completed
                };
            }

            return PaymentResult.Failed($"Payment {authResponse?.Outcome ?? "failed"}");
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling WorldPay API");
            return PaymentResult.Failed($"Network error: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing WorldPay payment");
            return PaymentResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Performs 3DS authentication for a card payment.
    /// </summary>
    private async Task<WorldPay3DSAuthResponse> Authenticate3DSAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException("WorldPay provider has not been configured. Call ConfigureAsync first.");
        }

        if (string.IsNullOrWhiteSpace(request.CurrencyCode))
        {
            throw new InvalidOperationException("Currency code is required for WorldPay 3DS authentication.");
        }

        var currency = request.CurrencyCode.Trim().ToUpperInvariant();

        // Build 3DS authentication request
        var authRequest = new WorldPay3DSAuthRequest
        {
            TransactionReference = request.InvoiceId.ToString(),
            Merchant = new WorldPayMerchant
            {
                Entity = _merchantEntity ?? "default"
            },
            Instruction = new WorldPay3DSInstruction
            {
                PaymentInstrument = new WorldPay3DSPaymentInstrument
                {
                    Type = "card/checkout",
                    SessionState = request.PaymentMethodToken,
                    CardHolderName = request.CustomerName,
                    BillingAddress = ExtractBillingAddress(request)
                },
                Value = new WorldPayValue
                {
                    Currency = currency,
                    Amount = ToMinorUnits(request.Amount ?? 0m, currency)
                }
            },
            DeviceData = ExtractDeviceData(request),
            Challenge = new WorldPay3DSChallenge
            {
                WindowSize = request.Metadata?.GetValueOrDefault("challengeWindowSize") ?? "390x400",
                Preference = "noPreference", // Let issuer decide
                ReturnUrl = request.Metadata?.GetValueOrDefault("returnUrl") ?? ""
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

        // Use the 3DS API content type
        using var httpRequest = CreateHttpRequest(
            HttpMethod.Post,
            "verifications/customers/3ds/authentication",
            ThreeDsMediaType,
            json,
            ThreeDsMediaType);

        using var response = await SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("WorldPay 3DS authentication failed: {StatusCode} - {Response}",
                response.StatusCode, responseBody);

            return new WorldPay3DSAuthResponse { Outcome = "authenticationFailed" };
        }

        var authResponse = JsonSerializer.Deserialize<WorldPay3DSAuthResponse>(responseBody, WorldPayJsonOptions.Default);
        return authResponse ?? new WorldPay3DSAuthResponse { Outcome = "authenticationFailed" };
    }

    /// <summary>
    /// Verifies a 3DS challenge response.
    /// </summary>
    private async Task<WorldPay3DSAuthResponse> Verify3DSChallengeAsync(
        string transactionReference,
        string challengeReference,
        CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException("WorldPay provider has not been configured. Call ConfigureAsync first.");
        }

        var verifyRequest = new WorldPay3DSVerifyRequest
        {
            TransactionReference = transactionReference,
            Challenge = new WorldPay3DSChallengeVerify
            {
                Reference = challengeReference
            }
        };

        var json = JsonSerializer.Serialize(verifyRequest, WorldPayJsonOptions.Default);

        using var httpRequest = CreateHttpRequest(
            HttpMethod.Post,
            "verifications/customers/3ds/verification",
            ThreeDsMediaType,
            json,
            ThreeDsMediaType);

        using var response = await SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("WorldPay 3DS verification failed: {StatusCode} - {Response}",
                response.StatusCode, responseBody);

            return new WorldPay3DSAuthResponse { Outcome = "verificationFailed" };
        }

        var verifyResponse = JsonSerializer.Deserialize<WorldPay3DSAuthResponse>(responseBody, WorldPayJsonOptions.Default);
        return verifyResponse ?? new WorldPay3DSAuthResponse { Outcome = "verificationFailed" };
    }

    /// <summary>
    /// Extracts device data from the request metadata.
    /// </summary>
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
            BrowserColorDepth = request.Metadata.GetValueOrDefault("colorDepth"),
            TimeZone = request.Metadata.GetValueOrDefault("timeZone"),
            BrowserJavaEnabled = false,
            BrowserJavascriptEnabled = true
        };
    }

    /// <summary>
    /// Extracts billing address from the request metadata.
    /// </summary>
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
        if (!IsConfigured || string.IsNullOrEmpty(_merchantId))
        {
            return null;
        }

        var method = GetAvailablePaymentMethods()
            .FirstOrDefault(m => string.Equals(m.Alias, methodAlias, StringComparison.OrdinalIgnoreCase));

        if (method is not { IsExpressCheckout: true })
        {
            return null;
        }

        // Check if wallet is configured
        if (methodAlias == "applepay" && string.IsNullOrEmpty(_appleMerchantId))
        {
            return null;
        }

        if (methodAlias == "googlepay" && string.IsNullOrEmpty(_googleMerchantId))
        {
            return null;
        }

        var countryCode = await ResolveMerchantCountryCodeAsync(cancellationToken);

        var config = new ExpressCheckoutClientConfig
        {
            ProviderAlias = Metadata.Alias,
            MethodAlias = methodAlias,
            MethodType = method.MethodType,
            SdkUrl = methodAlias == "googlepay"
                ? "https://pay.google.com/gp/p/js/pay.js"
                : null, // Apple Pay is built into Safari
            CustomAdapterUrl = WorldPayExpressAdapterUrl,
            SdkConfig = new Dictionary<string, object>
            {
                ["merchantId"] = _merchantId,
                ["merchantEntity"] = _merchantEntity ?? "",
                ["appleMerchantId"] = _appleMerchantId ?? "",
                ["googleMerchantId"] = _googleMerchantId ?? "",
                ["isTestMode"] = IsTestMode,
                ["environment"] = IsTestMode ? "TEST" : "PRODUCTION",
                ["amount"] = amount,
                ["currency"] = currency.ToUpperInvariant(),
                ["countryCode"] = countryCode,
                ["displayName"] = _narrativeLine1 ?? "Store"
            },
            IsAvailable = true
        };

        return config;
    }

    /// <summary>
    /// Validates an Apple Pay merchant session.
    /// Called by the frontend during Apple Pay's onvalidatemerchant event.
    /// </summary>
    /// <param name="validationUrl">The validation URL provided by Apple Pay.</param>
    /// <param name="displayName">The display name for the merchant.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The merchant session object to pass back to Apple Pay, or null if validation fails.</returns>
    public async Task<object?> ValidateApplePayMerchantAsync(
        string validationUrl,
        string displayName,
        CancellationToken cancellationToken = default,
        string? merchantDomain = null)
    {
        if (!IsConfigured)
        {
            logger.LogWarning("WorldPay Apple Pay validation failed: Provider not configured");
            return null;
        }

        if (string.IsNullOrEmpty(_appleMerchantId))
        {
            logger.LogWarning("WorldPay Apple Pay validation failed: Apple Pay Merchant ID not configured");
            return null;
        }

        var initiativeContext = await ResolveMerchantDomainAsync(merchantDomain, cancellationToken);
        if (string.IsNullOrWhiteSpace(initiativeContext))
        {
            logger.LogWarning(
                "WorldPay Apple Pay validation failed: Merchant domain could not be resolved. Configure appleMerchantDomain or Store.WebsiteUrl.");
            return null;
        }

        try
        {
            // WorldPay Apple Pay validation request
            // The validation URL from Apple must be called with the merchant identity
            var validationRequest = new
            {
                validationUrl,
                merchantIdentifier = _appleMerchantId,
                displayName = displayName ?? _narrativeLine1 ?? "Store",
                initiative = "web",
                initiativeContext
            };

            var json = JsonSerializer.Serialize(validationRequest, WorldPayJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(
                HttpMethod.Post,
                "wallets/applepay/sessions",
                "application/json",
                json,
                "application/json");

            // WorldPay proxies the Apple Pay validation
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "WorldPay Apple Pay merchant validation failed: {StatusCode} - {Response}",
                    response.StatusCode,
                    responseBody);
                return null;
            }

            // Return the merchant session object as-is for Apple Pay
            var merchantSession = JsonSerializer.Deserialize<JsonElement>(responseBody, WorldPayJsonOptions.Default);
            return merchantSession;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "WorldPay Apple Pay merchant validation error");
            return null;
        }
    }

    /// <inheritdoc />
    public override async Task<ExpressCheckoutResult> ProcessExpressCheckoutAsync(
        ExpressCheckoutRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return ExpressCheckoutResult.Failed("WorldPay is not configured.");
        }

        if (string.IsNullOrEmpty(request.PaymentToken))
        {
            return ExpressCheckoutResult.Failed("Wallet token is required.");
        }

        try
        {
            // Determine payment instrument type based on method
            var instrumentType = request.MethodAlias?.ToLowerInvariant() switch
            {
                "applepay" => "card/wallet+applepay",
                "googlepay" => "card/wallet+googlepay",
                _ => "card/wallet"
            };

            if (string.IsNullOrWhiteSpace(request.Currency))
            {
                return ExpressCheckoutResult.Failed("Currency code is required for WorldPay express checkout.");
            }

            var currency = request.Currency.Trim().ToUpperInvariant();
            var amountMinorUnits = ToMinorUnits(request.Amount, currency);
            var expressTransactionRef = request.ProviderData?.TryGetValue("invoiceId", out var invoiceIdStr) == true &&
                                        Guid.TryParse(invoiceIdStr, out var expressInvoiceGuid) &&
                                        expressInvoiceGuid != Guid.Empty
                ? expressInvoiceGuid.ToString()
                : $"exp_{Guid.NewGuid():N}"[..20];

            // Build authorization request with wallet token
            var authRequest = new WorldPayAuthorizationRequest
            {
                TransactionReference = expressTransactionRef,
                Merchant = new WorldPayMerchant
                {
                    Entity = _merchantEntity ?? "default"
                },
                Instruction = new WorldPayInstruction
                {
                    Narrative = new WorldPayNarrative
                    {
                        Line1 = _narrativeLine1 ?? "Payment"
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
                    }
                },
                Channel = "ecom"
            };

            var json = JsonSerializer.Serialize(authRequest, WorldPayJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(HttpMethod.Post, "payments/authorizations", PaymentsMediaType, json, PaymentsMediaType);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("WorldPay express checkout failed: {StatusCode} - {Response}",
                    response.StatusCode, responseBody);

                var errorResponse = JsonSerializer.Deserialize<WorldPayErrorResponse>(responseBody, WorldPayJsonOptions.Default);
                return ExpressCheckoutResult.Failed(
                    errorResponse?.Message ?? $"Payment failed with status {response.StatusCode}");
            }

            var authResponse = JsonSerializer.Deserialize<WorldPayAuthorizationResponse>(responseBody, WorldPayJsonOptions.Default);

            if (authResponse?.Outcome == "authorized")
            {
                var transactionId = ExtractTransactionIdFromLinks(authResponse.Links) ??
                                    $"wp_exp_{DateTime.UtcNow:yyyyMMddHHmmss}";

                return ExpressCheckoutResult.Completed(
                    transactionId: transactionId,
                    amount: FromMinorUnits(amountMinorUnits, currency));
            }

            return ExpressCheckoutResult.Failed($"Payment {authResponse?.Outcome ?? "failed"}");
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling WorldPay API for express checkout");
            return ExpressCheckoutResult.Failed($"Network error: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing WorldPay express checkout");
            return ExpressCheckoutResult.Failed(ex.Message);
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
        if (!IsConfigured)
        {
            return PaymentCaptureResult.Failure("WorldPay is not configured.");
        }

        if (amount.HasValue && string.IsNullOrWhiteSpace(currencyCode))
        {
            return PaymentCaptureResult.Failure("Currency code is required for WorldPay partial capture.");
        }

        try
        {
            // WorldPay uses HATEOAS - we need to call the settle link
            // For now, construct the URL based on transaction ID pattern
            var settleUrl = $"payments/settlements/{Uri.EscapeDataString(transactionId)}";

            var normalizedCurrency = currencyCode?.Trim().ToUpperInvariant();
            object settleRequest = amount.HasValue
                ? new { value = new { currency = normalizedCurrency!, amount = ToMinorUnits(amount.Value, normalizedCurrency!) } }
                : new { };

            var json = JsonSerializer.Serialize(settleRequest, WorldPayJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(HttpMethod.Post, settleUrl, PaymentsMediaType, json, PaymentsMediaType);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("WorldPay capture failed: {StatusCode} - {Response}",
                    response.StatusCode, responseBody);

                var errorResponse = JsonSerializer.Deserialize<WorldPayErrorResponse>(responseBody, WorldPayJsonOptions.Default);
                return PaymentCaptureResult.Failure(
                    errorResponse?.Message ?? $"Capture failed with status {response.StatusCode}");
            }

            return PaymentCaptureResult.Successful(
                transactionId: transactionId,
                amount: amount ?? 0);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing WorldPay payment");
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
        if (!IsConfigured)
        {
            return RefundResult.Failure("WorldPay is not configured.");
        }

        try
        {
            var escapedTransactionId = Uri.EscapeDataString(request.TransactionId);
            if (request.Amount.HasValue && string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                return RefundResult.Failure("Currency code is required for WorldPay refund.");
            }

            var currency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
                ? request.CurrencyCode.Trim().ToUpperInvariant()
                : _defaultCurrency;

            // Only attempt an authorization cancellation (full void) when this is explicitly a full refund.
            // Never void the entire authorization for partial refunds.
            var isFullRefund = !request.Amount.HasValue ||
                               (!request.IsPartialRefund &&
                                request.OriginalAmount.HasValue &&
                                request.Amount.Value >= request.OriginalAmount.Value);

            if (isFullRefund)
            {
                var cancelUrl = $"payments/authorizations/cancellations/{escapedTransactionId}";
                using var cancelRequest = CreateHttpRequest(HttpMethod.Post, cancelUrl, PaymentsMediaType, "{}", PaymentsMediaType);
                using var cancelResponse = await SendAsync(cancelRequest, cancellationToken);

                if (cancelResponse.IsSuccessStatusCode)
                {
                    return RefundResult.Successful(
                        refundTransactionId: $"{request.TransactionId}-CANCEL-{DateTime.UtcNow:yyyyMMddHHmmss}",
                        amount: request.Amount ?? request.OriginalAmount ?? 0m);
                }
            }

            // Issue refund (partial or settled full refund)
            var refundUrl = $"payments/refunds/{escapedTransactionId}";

            object refundRequest = request.Amount.HasValue
                ? new { value = new { currency, amount = ToMinorUnits(request.Amount.Value, currency) } }
                : new { };

            var json = JsonSerializer.Serialize(refundRequest, WorldPayJsonOptions.Default);
            using var httpRequest = CreateHttpRequest(HttpMethod.Post, refundUrl, PaymentsMediaType, json, PaymentsMediaType);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("WorldPay refund failed: {StatusCode} - {Response}",
                    response.StatusCode, responseBody);

                var errorResponse = JsonSerializer.Deserialize<WorldPayErrorResponse>(responseBody, WorldPayJsonOptions.Default);
                return RefundResult.Failure(
                    errorResponse?.Message ?? $"Refund failed with status {response.StatusCode}");
            }

            return RefundResult.Successful(
                refundTransactionId: $"{request.TransactionId}-REFUND-{DateTime.UtcNow:yyyyMMddHHmmss}",
                amount: request.Amount ?? request.OriginalAmount ?? 0m);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding WorldPay payment");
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
        // Fail closed when no webhook secret is configured
        if (string.IsNullOrWhiteSpace(_webhookSecret))
        {
            logger.LogWarning("WorldPay webhook validation failed: webhookSecret is not configured.");
            return Task.FromResult(false);
        }

        try
        {
            if (!VerifyWebhookAuthentication(payload, headers, _webhookSecret))
            {
                logger.LogWarning("WorldPay webhook validation failed: invalid or missing authentication signature/secret.");
                return Task.FromResult(false);
            }

            var webhookEvent = JsonSerializer.Deserialize<WorldPayWebhookEvent>(payload, WorldPayJsonOptions.Default);
            return Task.FromResult(webhookEvent?.EventType != null);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "WorldPay webhook validation failed: Invalid JSON payload");
            return Task.FromResult(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "WorldPay webhook validation failed: Unexpected error");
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

            var eventType = webhookEvent.EventType?.ToLowerInvariant() switch
            {
                "authorized" => WebhookEventType.PaymentCompleted,
                "sentforsettlement" => WebhookEventType.PaymentCompleted,
                "refused" => WebhookEventType.PaymentFailed,
                "refundfailed" => WebhookEventType.PaymentFailed, // No RefundFailed type, use PaymentFailed
                "chargebackopened" => WebhookEventType.DisputeOpened,
                _ => WebhookEventType.Unknown
            };

            var transactionId = webhookEvent.EventDetails?.TransactionReference ??
                                $"wp_webhook_{DateTime.UtcNow:yyyyMMddHHmmss}";

            // Try to parse invoice ID from transaction reference
            Guid? invoiceId = null;
            if (Guid.TryParse(webhookEvent.EventDetails?.TransactionReference, out var parsedInvoiceId))
            {
                invoiceId = parsedInvoiceId;
            }

            // Parse minor-unit amount from either eventDetails.amount ({ value, currencyCode, exponent })
            // or eventDetails.value ({ amount, currency })
            decimal? amount = null;
            string? webhookCurrency = null;
            if (webhookEvent.EventDetails?.Amount is { } eventAmount)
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
                    amount = FromMinorUnits(eventAmount.Value, webhookCurrency ?? _defaultCurrency);
                }
            }
            else if (webhookEvent.EventDetails?.Value is { } eventValue)
            {
                webhookCurrency = !string.IsNullOrWhiteSpace(eventValue.Currency)
                    ? eventValue.Currency.Trim().ToUpperInvariant()
                    : null;
                amount = FromMinorUnits(eventValue.Amount, webhookCurrency ?? _defaultCurrency);
            }

            var eventId = !string.IsNullOrWhiteSpace(webhookEvent.EventId)
                ? webhookEvent.EventId
                : $"{webhookEvent.EventType}:{transactionId}:{webhookEvent.EventTimestamp}";

            return Task.FromResult(WebhookProcessingResult.Successful(
                eventType: eventType,
                transactionId: transactionId,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                currencyCode: webhookCurrency,
                isAuthorizedOnly: string.Equals(webhookEvent.EventType, "authorized", StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing WorldPay webhook");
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
                Description = "Fired when a payment is successfully authorized.",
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
                EventType = "refused",
                DisplayName = "Payment Refused",
                Description = "Fired when a payment is declined by the processor.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "refundFailed",
                DisplayName = "Refund Failed",
                Description = "Fired when a refund fails to process.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.PaymentFailed // No RefundFailed type available
            },
            new()
            {
                EventType = "chargebackOpened",
                DisplayName = "Chargeback Opened",
                Description = "Fired when a chargeback/dispute is initiated.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeOpened
            }
        ];

        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(templates);
    }

    /// <inheritdoc />
    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(parameters.CustomPayload))
        {
            return ValueTask.FromResult<(string, IDictionary<string, string>)>((
                parameters.CustomPayload,
                new Dictionary<string, string> { ["Content-Type"] = "application/json" }));
        }

        var transactionId = parameters.TransactionId ?? parameters.InvoiceId?.ToString() ?? Guid.NewGuid().ToString();
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var currency = !string.IsNullOrWhiteSpace(parameters.Currency) ? parameters.Currency : _defaultCurrency;

        var webhookPayload = new
        {
            eventId = $"wp_evt_{Guid.NewGuid():N}",
            eventType = parameters.EventType,
            eventTimestamp = timestamp,
            eventDetails = new
            {
                transactionReference = transactionId,
                amount = new
                {
                    value = ToMinorUnits(parameters.Amount, currency),
                    currencyCode = currency
                },
                outcome = parameters.EventType.ToLowerInvariant() switch
                {
                    "authorized" => "authorized",
                    "sentforsettlement" => "sentForSettlement",
                    "refused" => "refused",
                    _ => parameters.EventType
                }
            }
        };

        var payload = JsonSerializer.Serialize(webhookPayload, WorldPayJsonOptions.Default);

        var headers = new Dictionary<string, string>
        {
            ["Content-Type"] = "application/json"
        };

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
    }

    // =====================================================
    // Helpers
    // =====================================================

    private HttpClient GetHttpClient() =>
        httpClientFactory?.CreateClient("WorldPay") ?? FallbackHttpClient.Value;

    private HttpRequestMessage CreateHttpRequest(
        HttpMethod method,
        string relativeUri,
        string acceptMediaType,
        string? jsonBody = null,
        string? contentMediaType = null)
    {
        var request = new HttpRequestMessage(method, new Uri(_baseAddress!, relativeUri));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _basicAuthCredentials);
        request.Headers.Add("WP-Api-Version", ApiVersion);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(acceptMediaType));

        if (jsonBody != null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, contentMediaType ?? PaymentsMediaType);
        }

        return request;
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        GetHttpClient().SendAsync(request, cancellationToken);

    private long ToMinorUnits(decimal amount, string currencyCode)
    {
        if (currencyService != null)
        {
            return currencyService.ToMinorUnits(amount, currencyCode);
        }

        return (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);
    }

    private decimal FromMinorUnits(long minorUnits, string currencyCode)
    {
        if (currencyService != null)
        {
            return currencyService.FromMinorUnits(minorUnits, currencyCode);
        }

        return minorUnits / 100m;
    }

    private async Task<string> ResolveMerchantCountryCodeAsync(CancellationToken ct)
    {
        var configured = Configuration?.GetValue("countryCode");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim().ToUpperInvariant();
        }

        var storeCountry = (await GetEffectiveMerchelloSettingsAsync(ct))?.DefaultShippingCountry;
        return !string.IsNullOrWhiteSpace(storeCountry)
            ? storeCountry.Trim().ToUpperInvariant()
            : "GB";
    }

    private async Task<string?> ResolveMerchantDomainAsync(string? explicitDomain, CancellationToken ct)
    {
        var candidate = !string.IsNullOrWhiteSpace(explicitDomain)
            ? explicitDomain
            : _appleMerchantDomain;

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
        if (storeSettingsService != null)
        {
            try
            {
                return (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to resolve runtime store settings in WorldPayPaymentProvider; falling back to appsettings.");
            }
        }

        return merchelloSettings?.Value;
    }

    private static bool VerifyWebhookAuthentication(
        string payload,
        IDictionary<string, string> headers,
        string configuredSecret)
    {
        var secretBytes = Encoding.UTF8.GetBytes(configuredSecret);

        // 1. Check HMAC-SHA256 signature headers
        if (TryGetHeader(headers, "Worldpay-Signature", out var signature) ||
            TryGetHeader(headers, "X-Worldpay-Signature", out signature) ||
            TryGetHeader(headers, "X-Webhook-Signature", out signature))
        {
            var normalizedSig = signature.Trim();
            if (normalizedSig.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
            {
                normalizedSig = normalizedSig["sha256=".Length..].Trim();
            }

            var expectedMac = HMACSHA256.HashData(secretBytes, Encoding.UTF8.GetBytes(payload));
            var expectedHex = Convert.ToHexString(expectedMac);
            var expectedBase64 = Convert.ToBase64String(expectedMac);

            if (FixedTimeEqualsUtf8(normalizedSig.ToUpperInvariant(), expectedHex) ||
                FixedTimeEqualsUtf8(normalizedSig, expectedBase64))
            {
                return true;
            }

            return false;
        }

        // 2. Check shared secret headers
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
    /// Extracts a transaction ID from WorldPay HATEOAS links.
    /// </summary>
    private static string? ExtractTransactionIdFromLinks(WorldPayLinks? links)
    {
        // Try to extract from settle link
        var settleHref = links?.Settle?.Href;
        if (!string.IsNullOrEmpty(settleHref))
        {
            // Format: /payments/settlements/{linkData}
            var parts = settleHref.Split('/');
            if (parts.Length > 0)
            {
                return parts[^1]; // Last segment
            }
        }

        return null;
    }
}
