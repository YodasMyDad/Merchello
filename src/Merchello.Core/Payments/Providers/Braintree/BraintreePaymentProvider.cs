using System.Globalization;
using System.Text.Json;
using Braintree;
using Braintree.Exceptions;
using Merchello.Core.Payments.Extensions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Providers.Braintree;

/// <summary>
/// Braintree payment provider supporting credit cards via HostedFields,
/// PayPal, Apple Pay, and Google Pay as express checkout options.
/// </summary>
/// <remarks>
/// Configuration required:
/// - merchantId: Braintree Merchant ID
/// - publicKey: Braintree Public Key
/// - privateKey: Braintree Private Key
/// - merchantAccountId: (Optional) Merchant Account ID for multi-currency
///
/// Webhook endpoint: /umbraco/merchello/webhooks/payments/braintree
/// Required webhook events: TransactionSettled, TransactionSettlementDeclined, DisputeOpened
/// </remarks>
public partial class BraintreePaymentProvider(
    ILogger<BraintreePaymentProvider> logger,
    ICurrencyService? currencyService = null) : PaymentProviderBase, ISubscriptionPaymentProvider
{
    private IBraintreeGateway? _gateway;
    private string? _merchantId;
    private string? _merchantAccountId;
    private string? _googleMerchantId;
    private bool _isManualCapture;
    private bool _requireThreeDSecure;
    private Dictionary<string, string> _merchantAccountIdsByCurrency = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Allows unit tests to inject a mocked Braintree gateway.
    /// </summary>
    internal void SetGatewayForTesting(IBraintreeGateway? gateway) => _gateway = gateway;

    /// <summary>
    /// URL to the Braintree payment adapter script (cards).
    /// </summary>
    private const string BraintreePaymentAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/braintree-payment-adapter.js";

    /// <summary>
    /// URL to the Braintree local payment adapter script.
    /// </summary>
    private const string BraintreeLocalPaymentAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/braintree-local-payment-adapter.js";

    /// <summary>
    /// Pinned Braintree Web SDK version used for all component script URLs.
    /// </summary>
    internal const string BraintreeWebSdkVersion = "3.148.0";

    /// <summary>
    /// Clock-skew allowance for the far-future sanity check on a signed webhook notification's timestamp.
    /// </summary>
    private static readonly TimeSpan MaxWebhookTimestampFutureSkew = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Local payment method aliases that use the local payment SDK.
    /// </summary>
    private static readonly HashSet<string> LocalPaymentAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "ideal", "bancontact", "eps", "p24"
    };

    private const string UnknownOutcomeMessage = "Braintree did not confirm whether the payment went through.";
    private const string UncheckedNonceMessage = "This payment method could not be checked, so nothing was charged. Please try again.";

    private static string GetBraintreeJsUrl(string component) =>
        $"https://js.braintreegateway.com/web/{BraintreeWebSdkVersion}/js/{component}.min.js";

    /// <summary>
    /// SVG icon for card payments (credit card symbol).
    /// </summary>
    private const string CardIconSvg = """<svg viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg"><rect x="2" y="5" width="20" height="14" rx="2" stroke="currentColor" stroke-width="1.5"/><path d="M2 9h20" stroke="currentColor" stroke-width="1.5"/><rect x="5" y="13" width="5" height="2" rx="0.5" fill="currentColor" opacity="0.5"/></svg>""";

    /// <inheritdoc />
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = "braintree",
        DisplayName = "Braintree",
        Icon = "icon-credit-card",
        IconHtml = ProviderBrandLogoCatalog.Braintree,
        Description = "Accept payments via Braintree. Supports credit cards, PayPal, Apple Pay, Google Pay, and Venmo.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsVaultedPayments = true,
        RequiresProviderCustomerId = true,
        SetupInstructions = """
            ## Braintree Setup Instructions

            ### 1. Create Sandbox Account

            1. Go to [sandbox.braintreegateway.com](https://sandbox.braintreegateway.com)
            2. Sign up for a free sandbox account
            3. After login, go to **Settings → API** to get your credentials

            ### 2. Get API Credentials

            From the API settings page, copy:
            - **Merchant ID**: Your sandbox merchant ID
            - **Public Key**: Your sandbox public key
            - **Private Key**: Your sandbox private key (click to reveal)

            ### 3. Configure Webhooks

            1. Go to **Settings → Webhooks**
            2. Click **Create new webhook**
            3. Enter your webhook URL:
               ```
               https://your-site.com/umbraco/merchello/webhooks/payments/braintree
               ```
            4. Select these events:
               - `Transaction: Settled`
               - `Transaction: Settlement Declined`
               - `Dispute: Opened`
               - `Dispute: Lost`
               - `Dispute: Won`
               - `Refund: Failed`
               - `Local Payment: Completed` (if using iDEAL, Bancontact, etc.)
               - `Local Payment: Reversed` (if using local payment methods)
               - `Local Payment: Expired` (if using local payment methods)
            5. Click **Create**

            ### 4. Enable PayPal (Optional)

            1. Go to **Settings → Processing → PayPal**
            2. Click **Link a PayPal Sandbox Account**
            3. Log in with your PayPal sandbox credentials
            4. Once linked, PayPal will appear as a payment option

            ### 5. Enable Apple Pay (Optional)

            Apple Pay requires additional setup:
            1. Register your domain with Apple
            2. Upload the domain verification file
            3. Contact Braintree support for merchant verification
            4. Configure your Apple Pay merchant ID in the Control Panel

            ### 6. Enable Google Pay (Optional)

            1. Go to **Settings → Processing → Google Pay**
            2. Enable for sandbox testing (works immediately)
            3. For production, complete Google Pay merchant registration at pay.google.com

            ### 7. Enable Venmo (US Only, Optional)

            Venmo is available for US merchants only:
            1. Go to **Settings → Processing → Venmo**
            2. Enable Venmo in your Braintree Control Panel
            3. For sandbox, Venmo works with test accounts
            4. For production, your Braintree account must be approved for Venmo

            ### 8. Enable Local Payment Methods (EU, Optional)

            Local payment methods (iDEAL, Bancontact, EPS, P24) require:
            1. A PayPal business account linked to Braintree
            2. Go to **Settings → Processing → PayPal** and link your account
            3. Local payment methods are automatically enabled once PayPal is linked
            4. Note: These methods require EUR currency support in your merchant account

            ### 9. Test Card Numbers

            **Basic test cards** (any future expiry, any 3-digit CVV):

            | Card Number | Result |
            |-------------|--------|
            | `4111 1111 1111 1111` | Successful transaction (no 3DS) |
            | `4000 1111 1111 1115` | Processor Declined |
            | `5555 5555 5555 4444` | Mastercard success |
            | `378282246310005` | American Express success |

            **3D Secure test cards** (use expiry month `01` and any future year, e.g. `01/29`):

            | Card Number | Result |
            |-------------|--------|
            | `4000 0000 0000 2503` | 3DS challenge popup (Visa) |
            | `5200 0000 0000 2151` | 3DS challenge popup (Mastercard) |
            | `4000 0000 0000 2701` | 3DS success, no challenge (frictionless) |
            | `4000 0000 0000 2925` | 3DS authentication failed |

            ### 10. Test PayPal Accounts

            Use PayPal sandbox buyer accounts from the PayPal Developer Dashboard:
            - Create sandbox accounts at developer.paypal.com
            - Use the buyer email/password in the PayPal popup

            ### 11. Going Live

            1. Complete your Braintree production application
            2. Get production API credentials from the production Control Panel
            3. Create a new webhook endpoint for your production URL
            4. Update the configuration with production keys
            5. Uncheck **Test Mode** in the provider settings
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
            // Checkout icon: credit card with sizing classes
            CheckoutIconHtml = """<svg class="w-6 h-6" viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg"><rect x="2" y="5" width="20" height="14" rx="2" stroke="currentColor" stroke-width="1.5"/><path d="M2 9h20" stroke="currentColor" stroke-width="1.5"/><rect x="5" y="13" width="5" height="2" rx="0.5" fill="currentColor" opacity="0.5"/></svg>""",
            Description = "Pay with Visa, Mastercard, American Express, Discover, and more.",
            IntegrationType = PaymentIntegrationType.HostedFields,
            IsExpressCheckout = false,
            DefaultSortOrder = 10,
            MethodType = PaymentMethodTypes.Cards
        },
        // Subscriptions bill a vaulted token. Express checkout charges a one-time nonce without vaulting it.
        new PaymentMethodDefinition
        {
            Alias = "paypal",
            DisplayName = "PayPal",
            Icon = "icon-paypal",
            IconHtml = ProviderBrandLogoCatalog.PayPal,
            Description = "Fast, secure checkout with your PayPal account.",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = true,
            DefaultSortOrder = 0,
            MethodType = PaymentMethodTypes.PayPal,
            SupportsSubscriptions = false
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
            DefaultSortOrder = 1,
            MethodType = PaymentMethodTypes.ApplePay,
            SupportsSubscriptions = false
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
            DefaultSortOrder = 2,
            MethodType = PaymentMethodTypes.GooglePay,
            SupportsSubscriptions = false
        },
        new PaymentMethodDefinition
        {
            Alias = "venmo",
            DisplayName = "Venmo",
            Icon = "icon-venmo",
            IconHtml = ProviderBrandLogoCatalog.Venmo,
            Description = "Pay with your Venmo account (US only).",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = true,
            DefaultSortOrder = 3,
            MethodType = PaymentMethodTypes.Venmo,
            SupportsSubscriptions = false,
            SupportedRegions = [new PaymentMethodRegion { Code = "US", Name = "United States" }]
        },
        // Local Payment Methods (EU) - use Widget type as they require Braintree SDK
        // Each uses null MethodType because they are region-specific and should NOT deduplicate
        // (a Belgian customer needs Bancontact, a Dutch customer needs iDEAL - both should show)
        new PaymentMethodDefinition
        {
            Alias = "ideal",
            DisplayName = "iDEAL",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.Ideal,
            Description = "Pay with iDEAL (Netherlands).",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = false,
            DefaultSortOrder = 20,
            MethodType = null, // Region-specific, no deduplication
            SupportsSubscriptions = false, // Braintree cannot vault local payment methods
            SupportedRegions = [new PaymentMethodRegion { Code = "NL", Name = "Netherlands" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "bancontact",
            DisplayName = "Bancontact",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.Bancontact,
            Description = "Pay with Bancontact (Belgium).",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = false,
            DefaultSortOrder = 21,
            MethodType = null, // Region-specific, no deduplication
            SupportsSubscriptions = false, // Braintree cannot vault local payment methods
            SupportedRegions = [new PaymentMethodRegion { Code = "BE", Name = "Belgium" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "eps",
            DisplayName = "eps",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.Eps,
            Description = "Pay with eps (Austria).",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = false,
            DefaultSortOrder = 23,
            MethodType = null, // Region-specific, no deduplication
            SupportsSubscriptions = false, // Braintree cannot vault local payment methods
            SupportedRegions = [new PaymentMethodRegion { Code = "AT", Name = "Austria" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "p24",
            DisplayName = "Przelewy24",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.P24,
            Description = "Pay with Przelewy24 (Poland).",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = false,
            DefaultSortOrder = 24,
            MethodType = null, // Region-specific, no deduplication
            SupportsSubscriptions = false, // Braintree cannot vault local payment methods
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
                Key = "merchantId",
                Label = "Merchant ID",
                Description = "Your Braintree Merchant ID (found in Settings → API)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "abc123def456"
            },
            new()
            {
                Key = "publicKey",
                Label = "Public Key",
                Description = "Your Braintree Public Key (found in Settings → API)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "abc123def456"
            },
            new()
            {
                Key = "privateKey",
                Label = "Private Key",
                Description = "Your Braintree Private Key (found in Settings → API)",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "abc123def456..."
            },
            new()
            {
                Key = "merchantAccountId",
                Label = "Default Merchant Account ID",
                Description = "Optional: Default merchant account ID (for single-currency processing)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "Leave blank to use Braintree default"
            },
            new()
            {
                Key = "merchantAccountIdsByCurrency",
                Label = "Merchant Account IDs by Currency",
                Description = "Required for multi-currency: map ISO currency codes to Braintree Merchant Account IDs (e.g., USD:store_usd,GBP:store_gbp,EUR:store_eur or JSON object).",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "USD:my_usd_acct,GBP:my_gbp_acct,EUR:my_eur_acct"
            },
            new()
            {
                Key = "googleMerchantId",
                Label = "Google Pay Merchant ID",
                Description = "Optional (Production): Your Google Pay & Wallet Console Merchant ID. Leave blank in sandbox/test mode.",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "BCR2DN4T..."
            },
            new()
            {
                Key = "captureMode",
                Label = "Capture Mode",
                Description = "Choose whether transactions are captured immediately or authorized for manual capture later.",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "automatic",
                Options =
                [
                    new SelectOption { Value = "automatic", Label = "Automatic (Capture Immediately)" },
                    new SelectOption { Value = "manual", Label = "Manual (Authorize Only)" }
                ]
            },
            new()
            {
                Key = "requireThreeDSecure",
                Label = "Require 3D Secure",
                Description = "When enabled, a card entered at checkout is only charged after 3D Secure. Charges to a card the customer saved earlier are not checked again.",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
            }
        ]);
    }

    /// <inheritdoc />
    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        // Unconditionally clear gateway and cached config so cleared/invalid settings never leave stale credentials active
        _gateway = null;
        _merchantId = null;
        _merchantAccountId = null;
        _googleMerchantId = null;
        _isManualCapture = false;
        _requireThreeDSecure = false;
        _merchantAccountIdsByCurrency = new(StringComparer.OrdinalIgnoreCase);

        // Call base to set Configuration property
        await base.ConfigureAsync(configuration, cancellationToken);

        _merchantId = configuration?.GetValue("merchantId");
        var publicKey = configuration?.GetValue("publicKey");
        var privateKey = configuration?.GetValue("privateKey");
        _merchantAccountId = configuration?.GetValue("merchantAccountId");
        _googleMerchantId = configuration?.GetValue("googleMerchantId")?.Trim();
        _isManualCapture = string.Equals(configuration?.GetValue("captureMode")?.Trim(), "manual", StringComparison.OrdinalIgnoreCase);
        _requireThreeDSecure = configuration?.GetBool("requireThreeDSecure", false) ?? false;
        _merchantAccountIdsByCurrency = ParseCurrencyMerchantAccounts(configuration?.GetValue("merchantAccountIdsByCurrency"));

        if (!string.IsNullOrEmpty(_merchantId) &&
            !string.IsNullOrEmpty(publicKey) &&
            !string.IsNullOrEmpty(privateKey))
        {
            _gateway = new BraintreeGateway
            {
                Environment = IsTestMode
                    ? global::Braintree.Environment.SANDBOX
                    : global::Braintree.Environment.PRODUCTION,
                MerchantId = _merchantId,
                PublicKey = publicKey,
                PrivateKey = privateKey
            };
        }
    }

    /// <summary>
    /// Whether the provider is configured in test mode.
    /// Uses the explicit IsTestMode setting from the admin configuration.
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
        if (_gateway is null)
        {
            return PaymentSessionResult.Failed("Braintree is not configured. Please add your API credentials.");
        }

        try
        {
            var resolvedMerchantAccountId = ResolveMerchantAccountId(request.Currency, out var accountError);
            if (accountError != null)
            {
                return PaymentSessionResult.Failed(accountError);
            }

            // Generate client token for the frontend SDK
            var clientTokenRequest = new ClientTokenRequest();

            // Include resolved merchant account ID for multi-currency
            if (!string.IsNullOrEmpty(resolvedMerchantAccountId))
            {
                clientTokenRequest.MerchantAccountId = resolvedMerchantAccountId;
            }

            var clientToken = await _gateway.ClientToken.GenerateAsync(clientTokenRequest);
            var methodAlias = request.MethodAlias ?? "cards";
            var normalizedCurrency = request.Currency.Trim().ToUpperInvariant();
            var roundedAmount = currencyService != null
                ? currencyService.Round(request.Amount, normalizedCurrency)
                : request.Amount;
            var decimalPlaces = currencyService?.GetDecimalPlaces(normalizedCurrency) ?? 2;

            // Route to appropriate session type based on method
            if (LocalPaymentAliases.Contains(methodAlias))
            {
                return CreateLocalPaymentSession(
                    clientToken,
                    request,
                    methodAlias,
                    resolvedMerchantAccountId,
                    roundedAmount,
                    normalizedCurrency,
                    decimalPlaces);
            }

            // Default: Return session with adapter configuration for Braintree Hosted Fields (cards)
            // SDK version pinned via BraintreeWebSdkVersion
            return PaymentSessionResult.HostedFields(
                providerAlias: Metadata.Alias,
                methodAlias: methodAlias,
                adapterUrl: BraintreePaymentAdapterUrl,
                jsSdkUrl: GetBraintreeJsUrl("client"),
                sdkConfig: new Dictionary<string, object>
                {
                    ["amount"] = roundedAmount,
                    ["currency"] = normalizedCurrency,
                    ["decimalPlaces"] = decimalPlaces,
                    // SDK component URLs
                    ["hostedFieldsSdkUrl"] = GetBraintreeJsUrl("hosted-fields"),
                    ["threeDSecureSdkUrl"] = GetBraintreeJsUrl("three-d-secure"),
                    ["dataCollectorSdkUrl"] = GetBraintreeJsUrl("data-collector"),

                    // Enable 3D Secure
                    ["threeDSecureEnabled"] = true,
                    ["requireThreeDSecure"] = _requireThreeDSecure,

                    // Hosted Fields configuration
                    ["fields"] = new Dictionary<string, object>
                    {
                        ["number"] = new Dictionary<string, object> { ["placeholder"] = "Card Number" },
                        ["cvv"] = new Dictionary<string, object> { ["placeholder"] = "CVV" },
                        ["expirationDate"] = new Dictionary<string, object> { ["placeholder"] = "MM/YY" },
                        ["cardholderName"] = new Dictionary<string, object> { ["placeholder"] = "Name on Card" }
                    },

                    // Default styles for Hosted Fields (customizable)
                    ["styles"] = new Dictionary<string, object>
                    {
                        ["input"] = new Dictionary<string, object>
                        {
                            ["font-size"] = "16px",
                            ["font-family"] = "system-ui, -apple-system, sans-serif",
                            ["color"] = "#1f2937",
                            ["line-height"] = "1.5"
                        },
                        ["input:focus"] = new Dictionary<string, object>
                        {
                            ["color"] = "#111827"
                        },
                        [".valid"] = new Dictionary<string, object>
                        {
                            ["color"] = "#059669"
                        },
                        [".invalid"] = new Dictionary<string, object>
                        {
                            ["color"] = "#dc2626"
                        },
                        ["::-webkit-input-placeholder"] = new Dictionary<string, object>
                        {
                            ["color"] = "#9ca3af"
                        },
                        ["::placeholder"] = new Dictionary<string, object>
                        {
                            ["color"] = "#9ca3af"
                        }
                    },

                    ["invoiceId"] = request.InvoiceId.ToString()
                },
                clientToken: clientToken,
                sessionId: request.InvoiceId.ToString());
        }
        catch (AuthenticationException ex)
        {
            return PaymentSessionResult.Failed($"Authentication failed: {ex.Message}");
        }
        catch (AuthorizationException ex)
        {
            return PaymentSessionResult.Failed($"Authorization failed: {ex.Message}");
        }
        catch (ConfigurationException ex)
        {
            return PaymentSessionResult.Failed($"Configuration error: {ex.Message}");
        }
        catch (Exception ex)
        {
            return PaymentSessionResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Creates a payment session for local payment methods (iDEAL, Bancontact, EPS, P24).
    /// </summary>
    private PaymentSessionResult CreateLocalPaymentSession(
        string clientToken,
        PaymentRequest request,
        string methodAlias,
        string? resolvedMerchantAccountId,
        decimal roundedAmount,
        string normalizedCurrency,
        int decimalPlaces)
    {
        return PaymentSessionResult.Widget(
            providerAlias: Metadata.Alias,
            methodAlias: methodAlias,
            adapterUrl: BraintreeLocalPaymentAdapterUrl,
            jsSdkUrl: GetBraintreeJsUrl("client"),
            sdkConfig: new Dictionary<string, object>
            {
                // SDK component URLs
                ["localPaymentSdkUrl"] = GetBraintreeJsUrl("local-payment"),
                ["dataCollectorSdkUrl"] = GetBraintreeJsUrl("data-collector"),

                // Resolved merchant account for multi-currency
                ["merchantAccountId"] = resolvedMerchantAccountId ?? "",

                // Payment amount info
                ["amount"] = roundedAmount,
                ["currency"] = normalizedCurrency,
                ["decimalPlaces"] = decimalPlaces,
                ["invoiceId"] = request.InvoiceId.ToString(),

                // Return URLs for redirect flow
                ["returnUrl"] = request.ReturnUrl ?? "",
                ["cancelUrl"] = request.CancelUrl ?? ""
            },
            clientToken: clientToken,
            sessionId: request.InvoiceId.ToString());
    }

    /// <inheritdoc />
    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_gateway is null)
        {
            return PaymentResult.Failed("Braintree is not configured.");
        }

        if (string.IsNullOrEmpty(request.PaymentMethodToken))
        {
            return PaymentResult.Failed("Payment method nonce is required.");
        }

        // $0 upfront free trial: vault and verify the payment method without running a $0 sale transaction
        if (request.Amount == 0m && request.SavePaymentMethod)
        {
            if (!request.CustomerId.HasValue || string.IsNullOrWhiteSpace(request.CustomerEmail))
            {
                return PaymentResult.Failed("A verified customer account is required to save a payment method for a free trial.");
            }

            try
            {
                var vaultCustomerId = await GetOrCreateBraintreeCustomerAsync(
                    request.CustomerId.Value,
                    request.CustomerEmail,
                    request.CustomerName,
                    cancellationToken);

                var pmResult = await _gateway.PaymentMethod.CreateAsync(new PaymentMethodRequest
                {
                    CustomerId = vaultCustomerId,
                    PaymentMethodNonce = request.PaymentMethodToken,
                    Options = new PaymentMethodOptionsRequest
                    {
                        VerifyCard = true
                    }
                });

                if (!pmResult.IsSuccess() || pmResult.Target == null)
                {
                    return PaymentResult.Failed(
                        FormatBraintreeErrors(pmResult.Errors, pmResult.Message ?? "Failed to verify and vault payment method."));
                }

                VaultConfirmResult vaultDetails;
                if (pmResult.Target is CreditCard card)
                {
                    vaultDetails = new VaultConfirmResult
                    {
                        Success = true,
                        ProviderMethodId = card.Token,
                        ProviderCustomerId = vaultCustomerId,
                        MethodType = SavedPaymentMethodType.Card,
                        CardBrand = card.CardType.ToString(),
                        Last4 = card.LastFour,
                        ExpiryMonth = int.TryParse(card.ExpirationMonth, NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : (int?)null,
                        ExpiryYear = int.TryParse(card.ExpirationYear, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ? y : (int?)null,
                        DisplayLabel = $"{card.CardType.ToString().ToCardBrandName()} ending in {card.LastFour}"
                    };
                }
                else if (pmResult.Target is PayPalAccount pp)
                {
                    vaultDetails = new VaultConfirmResult
                    {
                        Success = true,
                        ProviderMethodId = pp.Token,
                        ProviderCustomerId = vaultCustomerId,
                        MethodType = SavedPaymentMethodType.PayPal,
                        DisplayLabel = $"PayPal - {pp.Email ?? "account"}"
                    };
                }
                else
                {
                    vaultDetails = new VaultConfirmResult
                    {
                        Success = true,
                        ProviderMethodId = pmResult.Target.Token,
                        ProviderCustomerId = vaultCustomerId,
                        MethodType = SavedPaymentMethodType.Other,
                        DisplayLabel = "Saved payment method"
                    };
                }

                return new PaymentResult
                {
                    Success = true,
                    TransactionId = $"bt_vault_{pmResult.Target.Token}",
                    Amount = 0m,
                    Status = PaymentResultStatus.Completed,
                    VaultedMethodDetails = vaultDetails
                };
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Braintree $0 trial vaulting failed for invoice {InvoiceId}", request.InvoiceId);
                return PaymentResult.Failed("Failed to verify and save payment method.");
            }
        }

        if (request.Amount is not > 0m)
        {
            return PaymentResult.Failed("Amount must be greater than zero.");
        }

        var saleSent = false;
        try
        {
            var resolvedMerchantAccountId = ResolveMerchantAccountId(request.CurrencyCode, out var accountError);
            if (accountError != null)
            {
                return PaymentResult.Failed(accountError, "unsupported_currency");
            }

            if (await RequiresThreeDSecureAsync(_gateway, request.MethodAlias, request.PaymentMethodToken) is not { } requiresThreeDSecure)
            {
                return PaymentResult.Failed(UncheckedNonceMessage);
            }

            string? vaultCustomerId = null;

            if (request.SavePaymentMethod &&
                request.CustomerId.HasValue &&
                !string.IsNullOrWhiteSpace(request.CustomerEmail))
            {
                vaultCustomerId = await GetOrCreateBraintreeCustomerAsync(
                    request.CustomerId.Value,
                    request.CustomerEmail,
                    request.CustomerName,
                    cancellationToken);
            }

            var roundedAmount = currencyService != null && !string.IsNullOrWhiteSpace(request.CurrencyCode)
                ? currencyService.Round(request.Amount.Value, request.CurrencyCode)
                : request.Amount.Value;

            // Local payments are already paid by the shopper, so Braintree requires immediate settlement
            var isManualCapture = _isManualCapture && !LocalPaymentAliases.Contains(request.MethodAlias ?? string.Empty);

            var transactionOptions = new TransactionOptionsRequest
            {
                SubmitForSettlement = !isManualCapture,
                StoreInVaultOnSuccess = !string.IsNullOrEmpty(vaultCustomerId)
            };

            if (requiresThreeDSecure)
            {
                transactionOptions.ThreeDSecure = new TransactionOptionsThreeDSecureRequest { Required = true };
            }

            var transactionRequest = new TransactionRequest
            {
                Amount = roundedAmount,
                PaymentMethodNonce = request.PaymentMethodToken,
                CustomerId = vaultCustomerId,
                OrderId = request.InvoiceId != Guid.Empty ? request.InvoiceId.ToString() : null,
                ApiRequestKey = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim(),
                Options = transactionOptions
            };

            // Add resolved merchant account for multi-currency routing
            if (!string.IsNullOrEmpty(resolvedMerchantAccountId))
            {
                transactionRequest.MerchantAccountId = resolvedMerchantAccountId;
            }

            // Add device data for fraud protection if provided
            if (request.FormData?.TryGetValue("deviceData", out var deviceData) == true &&
                !string.IsNullOrWhiteSpace(deviceData))
            {
                transactionRequest.DeviceData = deviceData;
            }

            saleSent = true;
            var result = await SendSaleAsync(_gateway, transactionRequest, () => request.WasSentWithoutKey = true);

            if (IsSaleOutcomeUnknown(result))
            {
                return PaymentResult.TransientFailure(UnknownOutcomeMessage);
            }

            if (result.IsSuccess())
            {
                var transaction = result.Target;
                if (!string.IsNullOrWhiteSpace(request.CurrencyCode) &&
                    !string.IsNullOrWhiteSpace(transaction.CurrencyIsoCode) &&
                    !string.Equals(transaction.CurrencyIsoCode, request.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    var isVoided = await TryVoidMismatchedTransactionAsync(transaction.Id, request.CurrencyCode, transaction.CurrencyIsoCode);
                    return PaymentMismatch.Create(
                        isMoneyTaken: !isVoided,
                        $"Braintree charged in {transaction.CurrencyIsoCode.ToUpperInvariant()} instead of expected {request.CurrencyCode.Trim().ToUpperInvariant()}. {(isVoided ? "Transaction was voided." : "Transaction could not be voided.")} Configure Merchant Account IDs by Currency for multi-currency.",
                        "currency_mismatch",
                        transaction.Id);
                }

                var riskScore = MapBraintreeRiskScore(transaction.RiskData);

                VaultConfirmResult? vaultDetails = null;
                if (request.SavePaymentMethod && !string.IsNullOrEmpty(vaultCustomerId))
                {
                    if (transaction.CreditCard != null && !string.IsNullOrEmpty(transaction.CreditCard.Token))
                    {
                        var card = transaction.CreditCard;
                        vaultDetails = new VaultConfirmResult
                        {
                            Success = true,
                            ProviderMethodId = card.Token,
                            ProviderCustomerId = vaultCustomerId,
                            MethodType = SavedPaymentMethodType.Card,
                            CardBrand = card.CardType.ToString(),
                            Last4 = card.LastFour,
                            ExpiryMonth = int.TryParse(card.ExpirationMonth, NumberStyles.Integer, CultureInfo.InvariantCulture, out var month) ? month : (int?)null,
                            ExpiryYear = int.TryParse(card.ExpirationYear, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) ? year : (int?)null,
                            DisplayLabel = $"{card.CardType.ToString().ToCardBrandName()} ending in {card.LastFour}",
                            ExtendedData = new Dictionary<string, object>
                            {
                                ["bin"] = card.Bin ?? string.Empty,
                                ["uniqueNumberIdentifier"] = card.UniqueNumberIdentifier ?? string.Empty
                            }
                        };
                    }
                    else if (transaction.PayPalDetails != null && !string.IsNullOrEmpty(transaction.PayPalDetails.Token))
                    {
                        var paypal = transaction.PayPalDetails;
                        vaultDetails = new VaultConfirmResult
                        {
                            Success = true,
                            ProviderMethodId = paypal.Token,
                            ProviderCustomerId = vaultCustomerId,
                            MethodType = SavedPaymentMethodType.PayPal,
                            DisplayLabel = $"PayPal - {paypal.PayerEmail ?? "account"}",
                            ExtendedData = new Dictionary<string, object>
                            {
                                ["email"] = paypal.PayerEmail ?? string.Empty,
                                ["payerId"] = paypal.PayerId ?? string.Empty
                            }
                        };
                    }
                    else if (transaction.VenmoAccountDetails != null && !string.IsNullOrEmpty(transaction.VenmoAccountDetails.Token))
                    {
                        var venmo = transaction.VenmoAccountDetails;
                        vaultDetails = new VaultConfirmResult
                        {
                            Success = true,
                            ProviderMethodId = venmo.Token,
                            ProviderCustomerId = vaultCustomerId,
                            MethodType = SavedPaymentMethodType.Other,
                            DisplayLabel = !string.IsNullOrWhiteSpace(venmo.Username)
                                ? $"Venmo - @{venmo.Username.TrimStart('@')}"
                                : "Venmo account",
                            ExtendedData = new Dictionary<string, object>
                            {
                                ["username"] = venmo.Username ?? string.Empty,
                                ["venmoUserId"] = venmo.VenmoUserId ?? string.Empty,
                                ["sourceDescription"] = venmo.SourceDescription ?? string.Empty
                            }
                        };
                    }
                }

                var isAuthorized = isManualCapture || transaction.Status == TransactionStatus.AUTHORIZED;
                var (settlementCurrency, settlementAmount, settlementRate) = ExtractBraintreeSettlement(transaction);
                var amountCharged = transaction.Amount ?? roundedAmount;

                return new PaymentResult
                {
                    Success = true,
                    TransactionId = transaction.Id,
                    Amount = amountCharged,
                    Status = isAuthorized ? PaymentResultStatus.Authorized : PaymentResultStatus.Completed,
                    SettlementCurrency = settlementCurrency,
                    SettlementAmount = settlementAmount,
                    SettlementExchangeRate = settlementRate,
                    RiskScore = riskScore,
                    RiskScoreSource = riskScore.HasValue ? "braintree-advanced-fraud" : null,
                    VaultedMethodDetails = vaultDetails
                };
            }

            // Handle validation errors
            if (result.Errors?.Count > 0)
            {
                return PaymentResult.Failed(FormatBraintreeErrors(result.Errors, result.Message));
            }

            // Handle transaction errors
            if (result.Transaction != null)
            {
                return PaymentResult.Declined(
                    $"Payment declined: {result.Message}");
            }

            return PaymentResult.Failed(result.Message);
        }
        catch (Exception ex) when (saleSent && IsSaleOutcomeUnknown(ex))
        {
            logger.LogError(ex, "Braintree did not confirm the sale outcome for invoice {InvoiceId}", request.InvoiceId);
            return PaymentResult.TransientFailure(UnknownOutcomeMessage);
        }
        catch (AuthenticationException ex)
        {
            return PaymentResult.Failed($"Authentication failed: {ex.Message}");
        }
        catch (AuthorizationException ex)
        {
            return PaymentResult.Failed($"Authorization failed: {ex.Message}");
        }
        catch (NotFoundException)
        {
            return PaymentResult.Failed("Transaction not found.");
        }
        catch (Exception ex)
        {
            return PaymentResult.Failed(ex.Message);
        }
    }

    // =====================================================
    // Express Checkout
    // =====================================================

    /// <summary>
    /// URL to the Braintree express checkout adapter script.
    /// </summary>
    private const string BraintreeExpressAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/braintree-express-adapter.js";

    /// <inheritdoc />
    /// <remarks>
    /// Returns native Braintree SDK configuration for express checkout methods (PayPal, Apple Pay, Google Pay).
    /// Each method uses its own dedicated SDK for optimal customization and control.
    /// </remarks>
    public override async Task<ExpressCheckoutClientConfig?> GetExpressCheckoutClientConfigAsync(
        string methodAlias,
        decimal amount,
        string currency,
        CancellationToken cancellationToken = default)
    {
        // Express checkout requires configured gateway
        if (_gateway is null)
        {
            return null;
        }

        // Only provide config for express checkout methods
        var method = GetAvailablePaymentMethods()
            .FirstOrDefault(m => string.Equals(m.Alias, methodAlias, StringComparison.OrdinalIgnoreCase));

        if (method is not { IsExpressCheckout: true })
        {
            return null;
        }

        try
        {
            var resolvedMerchantAccountId = ResolveMerchantAccountId(currency, out var accountError);
            if (accountError != null)
            {
                logger.LogWarning("Braintree express checkout unavailable for currency {Currency}: {Error}", currency, accountError);
                return null;
            }

            // Generate client token for frontend SDK
            var clientTokenRequest = new ClientTokenRequest();
            if (!string.IsNullOrEmpty(resolvedMerchantAccountId))
            {
                clientTokenRequest.MerchantAccountId = resolvedMerchantAccountId;
            }

            var clientToken = await _gateway.ClientToken.GenerateAsync(clientTokenRequest);

            // Map method alias to SDK URL
            var sdkUrl = method.Alias.ToLowerInvariant() switch
            {
                "paypal" => GetBraintreeJsUrl("paypal-checkout"),
                "applepay" => GetBraintreeJsUrl("apple-pay"),
                "googlepay" => GetBraintreeJsUrl("google-payment"),
                "venmo" => GetBraintreeJsUrl("venmo"),
                _ => null
            };

            var normalizedCurrency = currency.Trim().ToUpperInvariant();
            var roundedAmount = currencyService != null
                ? currencyService.Round(amount, normalizedCurrency)
                : amount;
            var configuredDisplayName = Configuration?.GetValue("displayName");
            var sdkConfig = new Dictionary<string, object>
            {
                ["clientToken"] = clientToken,
                ["clientSdkUrl"] = GetBraintreeJsUrl("client"),
                ["dataCollectorSdkUrl"] = GetBraintreeJsUrl("data-collector"),
                ["googlePayScriptUrl"] = "https://pay.google.com/gp/p/js/pay.js",
                ["displayName"] = !string.IsNullOrWhiteSpace(configuredDisplayName) ? configuredDisplayName : "Store",
                ["isTestMode"] = IsTestMode,
                ["environment"] = IsTestMode ? "TEST" : "PRODUCTION",
                ["intent"] = _isManualCapture ? "authorize" : "capture",
                ["amount"] = roundedAmount,
                ["currency"] = normalizedCurrency,
                ["decimalPlaces"] = currencyService?.GetDecimalPlaces(normalizedCurrency) ?? 2,
                // Venmo-specific options
                ["allowDesktop"] = true,
                ["allowDesktopWebLogin"] = true,
                ["mobileWebFallBack"] = true,
                ["paymentMethodUsage"] = "single_use"
            };

            if (!IsTestMode && !string.IsNullOrWhiteSpace(_googleMerchantId))
            {
                sdkConfig["googleMerchantId"] = _googleMerchantId;
            }

            return new ExpressCheckoutClientConfig
            {
                ProviderAlias = Metadata.Alias,
                MethodAlias = methodAlias,
                MethodType = method.MethodType,
                SdkUrl = sdkUrl,
                CustomAdapterUrl = BraintreeExpressAdapterUrl,
                SdkConfig = sdkConfig,
                IsAvailable = true
            };
        }
        catch (Exception ex)
        {
            // If token generation fails, express checkout is not available
            logger.LogWarning(ex, "Failed to generate Braintree client token for express checkout method {MethodAlias}", methodAlias);
            return null;
        }
    }

    /// <summary>
    /// Whether this sale must have passed 3D Secure. The browser names the payment method, so for any other name than
    /// "cards" Braintree is asked what the nonce is. Null when that cannot be found out.
    /// </summary>
    private async Task<bool?> RequiresThreeDSecureAsync(IBraintreeGateway gateway, string? methodAlias, string nonce)
    {
        if (!_requireThreeDSecure)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(methodAlias) || string.Equals(methodAlias, "cards", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            var details = await gateway.PaymentMethodNonce.FindAsync(nonce);
            return string.Equals(details.Type, "CreditCard", StringComparison.OrdinalIgnoreCase);
        }
        catch (NotFoundException)
        {
            // Nothing new can be charged with it. A repeated sale has the key of the first one and gets its answer
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Braintree could not say what kind of payment method a '{MethodAlias}' payment uses, so it was refused", methodAlias);
            return null;
        }
    }

    /// <inheritdoc />
    public override async Task<ExpressCheckoutResult> ProcessExpressCheckoutAsync(
        ExpressCheckoutRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_gateway is null)
        {
            return ExpressCheckoutResult.Failed("Braintree is not configured.");
        }

        if (string.IsNullOrEmpty(request.PaymentToken))
        {
            return ExpressCheckoutResult.Failed("Payment nonce is required.");
        }

        var saleSent = false;
        try
        {
            var resolvedMerchantAccountId = ResolveMerchantAccountId(request.Currency, out var accountError);
            if (accountError != null)
            {
                return ExpressCheckoutResult.Failed(accountError, "unsupported_currency");
            }

            if (await RequiresThreeDSecureAsync(_gateway, request.MethodAlias, request.PaymentToken) is not { } requiresThreeDSecure)
            {
                return ExpressCheckoutResult.Failed(UncheckedNonceMessage);
            }

            string? expressInvoiceId = null;
            if (request.ProviderData?.TryGetValue("invoiceId", out var invoiceIdValue) == true &&
                !string.IsNullOrWhiteSpace(invoiceIdValue))
            {
                expressInvoiceId = invoiceIdValue;
            }

            var roundedAmount = currencyService != null && !string.IsNullOrWhiteSpace(request.Currency)
                ? currencyService.Round(request.Amount, request.Currency)
                : request.Amount;

            var transactionRequest = new TransactionRequest
            {
                Amount = roundedAmount,
                PaymentMethodNonce = request.PaymentToken,
                OrderId = expressInvoiceId ?? (request.BasketId != Guid.Empty ? request.BasketId.ToString() : null),
                Options = new TransactionOptionsRequest
                {
                    SubmitForSettlement = !_isManualCapture,
                    ThreeDSecure = requiresThreeDSecure ? new TransactionOptionsThreeDSecureRequest { Required = true } : null
                }
            };

            if (request.ProviderData?.TryGetValue("idempotencyKey", out var expressIdempotencyKey) == true &&
                !string.IsNullOrWhiteSpace(expressIdempotencyKey))
            {
                transactionRequest.ApiRequestKey = expressIdempotencyKey.Trim();
            }

            // Add resolved merchant account for multi-currency
            if (!string.IsNullOrEmpty(resolvedMerchantAccountId))
            {
                transactionRequest.MerchantAccountId = resolvedMerchantAccountId;
            }

            // Add device data for fraud protection if provided
            if (request.ProviderData?.TryGetValue("deviceData", out var deviceData) == true &&
                !string.IsNullOrWhiteSpace(deviceData))
            {
                transactionRequest.DeviceData = deviceData;
            }

            saleSent = true;
            var result = await SendSaleAsync(_gateway, transactionRequest, () => request.WasSentWithoutKey = true);

            if (IsSaleOutcomeUnknown(result))
            {
                return ExpressCheckoutResult.TransientFailure(UnknownOutcomeMessage);
            }

            if (!result.IsSuccess())
            {
                var failure = ExpressCheckoutResult.Failed(FormatBraintreeErrors(result.Errors, result.Message));
                failure.IsDefinitive = result.Transaction != null;
                return failure;
            }

            var transaction = result.Target;
            if (!string.IsNullOrWhiteSpace(request.Currency) &&
                !string.IsNullOrWhiteSpace(transaction.CurrencyIsoCode) &&
                !string.Equals(transaction.CurrencyIsoCode, request.Currency.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                var isVoided = await TryVoidMismatchedTransactionAsync(transaction.Id, request.Currency, transaction.CurrencyIsoCode);
                var message = $"Braintree charged in {transaction.CurrencyIsoCode.ToUpperInvariant()} instead of expected {request.Currency.Trim().ToUpperInvariant()}.";
                return isVoided
                    ? ExpressCheckoutResult.Failed($"{message} Transaction was voided.", "currency_mismatch")
                    : ExpressCheckoutResult.TransientFailure($"{message} Transaction {transaction.Id} could not be voided.", "currency_mismatch");
            }

            var (settlementCurrency, settlementAmount, settlementRate) = ExtractBraintreeSettlement(transaction);
            var riskScore = MapBraintreeRiskScore(transaction.RiskData);
            var isAuthorized = _isManualCapture || transaction.Status == TransactionStatus.AUTHORIZED;
            var expressResult = ExpressCheckoutResult.Completed(
                transactionId: transaction.Id,
                amount: transaction.Amount ?? roundedAmount);
            expressResult.Status = isAuthorized ? PaymentResultStatus.Authorized : PaymentResultStatus.Completed;
            expressResult.SettlementCurrency = settlementCurrency;
            expressResult.SettlementAmount = settlementAmount;
            expressResult.SettlementExchangeRate = settlementRate;
            expressResult.RiskScore = riskScore;
            expressResult.RiskScoreSource = riskScore.HasValue ? "braintree-advanced-fraud" : null;
            return expressResult;
        }
        catch (Exception ex) when (saleSent && IsSaleOutcomeUnknown(ex))
        {
            logger.LogError(ex, "Braintree did not confirm the express sale outcome for basket {BasketId}", request.BasketId);
            return ExpressCheckoutResult.TransientFailure(UnknownOutcomeMessage);
        }
        catch (AuthenticationException ex)
        {
            return ExpressCheckoutResult.Failed($"Authentication failed: {ex.Message}");
        }
        catch (AuthorizationException ex)
        {
            return ExpressCheckoutResult.Failed($"Authorization failed: {ex.Message}");
        }
        catch (Exception ex)
        {
            return ExpressCheckoutResult.Failed(ex.Message);
        }
    }

    // =====================================================
    // Capture (Auth & Capture flow)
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
        if (_gateway is null)
        {
            return PaymentCaptureResult.Failure("Braintree is not configured.");
        }

        if (amount.HasValue && amount.Value <= 0m)
        {
            return PaymentCaptureResult.Failure("Capture amount must be greater than zero.");
        }

        try
        {
            Result<Transaction> result;
            decimal? roundedAmount = amount;

            if (amount.HasValue)
            {
                roundedAmount = currencyService != null && !string.IsNullOrWhiteSpace(currencyCode)
                    ? currencyService.Round(amount.Value, currencyCode)
                    : amount.Value;

                // Partial capture - submit specific amount using SubmitForSettlement with amount
                result = await _gateway.Transaction.SubmitForSettlementAsync(
                    transactionId,
                    roundedAmount.Value);
            }
            else
            {
                // Full capture - submit for settlement
                result = await _gateway.Transaction.SubmitForSettlementAsync(transactionId);
            }

            if (result.IsSuccess())
            {
                return PaymentCaptureResult.Successful(
                    transactionId: result.Target.Id,
                    amount: result.Target.Amount ?? roundedAmount ?? 0);
            }

            return PaymentCaptureResult.Failure(
                errorMessage: FormatBraintreeErrors(result.Errors, result.Message));
        }
        catch (NotFoundException)
        {
            return PaymentCaptureResult.Failure("Transaction not found.");
        }
        catch (AuthorizationException ex)
        {
            return PaymentCaptureResult.Failure($"Authorization failed: {ex.Message}");
        }
        catch (Exception ex)
        {
            return IsCaptureOutcomeUnknown(ex) ? CaptureFailure.Unclear(ex.Message) : PaymentCaptureResult.Failure(ex.Message);
        }
    }

    /// <inheritdoc />
    public override async Task<PaymentVoidResult> VoidPaymentAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        if (_gateway is null)
        {
            return PaymentVoidResult.Failure("Braintree is not configured.");
        }

        try
        {
            var result = await _gateway.Transaction.VoidAsync(transactionId);
            if (result.IsSuccess())
            {
                return PaymentVoidResult.Successful(result.Target?.Id ?? transactionId);
            }

            return PaymentVoidResult.Failure(FormatBraintreeErrors(result.Errors, result.Message));
        }
        catch (NotFoundException)
        {
            return PaymentVoidResult.Failure("Transaction not found.");
        }
        catch (AuthorizationException ex)
        {
            return PaymentVoidResult.Failure($"Authorization failed: {ex.Message}");
        }
        catch (Exception ex)
        {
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
        if (_gateway is null)
        {
            return RefundResult.Refused("Braintree is not configured.");
        }

        var isSent = false;
        try
        {
            // First, get the transaction to check its current status
            var transaction = await _gateway.Transaction.FindAsync(request.TransactionId);
            if (transaction is null)
            {
                return RefundResult.Refused("Transaction not found.");
            }

            var refundCurrency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
                ? request.CurrencyCode.Trim().ToUpperInvariant()
                : transaction.CurrencyIsoCode;

            decimal? roundedRefundAmount = request.Amount.HasValue
                ? (currencyService != null && !string.IsNullOrWhiteSpace(refundCurrency)
                    ? currencyService.Round(request.Amount.Value, refundCurrency)
                    : request.Amount.Value)
                : null;

            var status = transaction.Status;
            var isPartialRefund = roundedRefundAmount.HasValue &&
                                  transaction.Amount.HasValue &&
                                  roundedRefundAmount.Value < transaction.Amount.Value;

            // Determine the appropriate operation based on transaction status
            // Void: works for Authorized, SubmittedForSettlement, SettlementPending
            // Refund: works for Settling, Settled
            Result<Transaction> result;

            if (status == TransactionStatus.SETTLED || status == TransactionStatus.SETTLING)
            {
                // Transaction is settled/settling - use TransactionRefundRequest to support ApiRequestKey idempotency
                var refundRequest = new TransactionRefundRequest
                {
                    ApiRequestKey = string.IsNullOrWhiteSpace(request.IdempotencyKey)
                        ? null
                        : request.IdempotencyKey.Trim()
                };

                if (roundedRefundAmount.HasValue)
                {
                    refundRequest.Amount = roundedRefundAmount.Value;
                }

                isSent = true;
                result = await _gateway.Transaction.RefundAsync(request.TransactionId, refundRequest);
            }
            else if (status == TransactionStatus.AUTHORIZED ||
                     status == TransactionStatus.SUBMITTED_FOR_SETTLEMENT ||
                     status == TransactionStatus.SETTLEMENT_PENDING)
            {
                // Transaction not yet settled - use void
                if (isPartialRefund)
                {
                    return RefundResult.Refused(
                        "Partial refunds are not available until the transaction settles (typically overnight). " +
                        "You can process a full refund now, or wait until tomorrow for a partial refund.");
                }

                isSent = true;
                result = await _gateway.Transaction.VoidAsync(request.TransactionId);
            }
            else
            {
                // Transaction is in a terminal state that cannot be reversed
                return RefundResult.Refused(
                    $"Transaction cannot be refunded. Current status: {status}. " +
                    "Only transactions that are authorized, submitted for settlement, settling, or settled can be reversed.");
            }

            if (result.IsSuccess())
            {
                var refundId = result.Target.Id;

                // For voids, the Target.Id is the same as the original transaction.
                // Generate a unique refund ID to avoid UNIQUE constraint violation.
                if (string.Equals(refundId, request.TransactionId, StringComparison.OrdinalIgnoreCase))
                {
                    refundId = $"{request.TransactionId}-VOID-{DateTime.UtcNow:yyyyMMddHHmmss}";
                }

                return RefundResult.Successful(
                    refundTransactionId: refundId,
                    amount: result.Target.Amount ?? roundedRefundAmount ?? 0);
            }

            var refusal = FormatBraintreeErrors(result.Errors, result.Message);
            return IsSaleOutcomeUnknown(result) ? RefundResult.Failure(refusal) : RefundResult.Refused(refusal);
        }
        catch (NotFoundException)
        {
            return RefundResult.Refused("Transaction not found.");
        }
        catch (AuthorizationException ex)
        {
            return RefundResult.Refused($"Authorization failed: {ex.Message}");
        }
        catch (Exception ex)
        {
            return isSent && IsSaleOutcomeUnknown(ex) ? RefundResult.Failure(ex.Message) : RefundResult.Refused(ex.Message);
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
        if (_gateway is null)
        {
            return Task.FromResult(false);
        }

        try
        {
            // Braintree webhooks come with bt_signature and bt_payload
            // The payload parameter contains the bt_payload, headers should contain bt_signature
            // HTTP headers are case-insensitive, so we need to search with case-insensitive comparison
            var signature = headers
                .FirstOrDefault(h => string.Equals(h.Key, "bt_signature", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(h.Key, "bt-signature", StringComparison.OrdinalIgnoreCase))
                .Value;

            if (string.IsNullOrEmpty(signature))
            {
                // Try to extract from form data if not in headers
                // Some webhook implementations pass these differently
                return Task.FromResult(false);
            }

            // Parse validates the signature - throws if invalid
            var notification = _gateway.WebhookNotification.Parse(signature, payload);

            // The signed timestamp is when the webhook was first triggered and never changes across Braintree's
            // hourly resends (up to 24 hours), so its age is deliberately not limited: replays are stopped by
            // event-id dedupe. Only an implausibly future-dated notification is rejected.
            if (notification?.Timestamp is { } ts)
            {
                var utcTs = ts.Kind == DateTimeKind.Utc ? ts : DateTime.SpecifyKind(ts, DateTimeKind.Utc);
                if (utcTs - DateTime.UtcNow > MaxWebhookTimestampFutureSkew)
                {
                    logger.LogWarning("Rejected future-dated Braintree webhook with timestamp {Timestamp:O}.", utcTs);
                    return Task.FromResult(false);
                }
            }

            return Task.FromResult(true);
        }
        catch (InvalidSignatureException)
        {
            // Invalid signature is an expected case - return false without logging
            return Task.FromResult(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unexpected error validating Braintree webhook signature");
            return Task.FromResult(false);
        }
    }

    /// <inheritdoc />
    public override async Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        // Only allow test-webhook validation bypass when provider is explicitly configured in test mode
        var skipValidation = headers
            .Any(h => string.Equals(h.Key, "X-Merchello-Skip-Validation", StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(h.Value, "true", StringComparison.OrdinalIgnoreCase));

        if (skipValidation && IsTestMode)
        {
            return ProcessTestWebhook(payload);
        }

        if (_gateway is null)
        {
            return WebhookProcessingResult.Failure("Braintree is not configured.");
        }

        try
        {
            // Get signature from headers (case-insensitive lookup)
            var signature = headers
                .FirstOrDefault(h => string.Equals(h.Key, "bt_signature", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(h.Key, "bt-signature", StringComparison.OrdinalIgnoreCase))
                .Value;

            if (string.IsNullOrEmpty(signature))
            {
                return WebhookProcessingResult.Failure("Missing bt_signature header.");
            }

            // Parse and validate the webhook
            var notification = _gateway.WebhookNotification.Parse(signature, payload);

            return await ProcessBraintreeNotificationAsync(notification, payload);
        }
        catch (InvalidSignatureException)
        {
            return WebhookProcessingResult.Failure("Invalid webhook signature.");
        }
        catch (Exception ex)
        {
            return WebhookProcessingResult.Failure($"Braintree error: {ex.Message}");
        }
    }

    /// <summary>
    /// Process a test webhook payload (without signature validation).
    /// Parses the base64-encoded XML payload directly.
    /// </summary>
    private static WebhookProcessingResult ProcessTestWebhook(string payload)
    {
        try
        {
            // Decode the base64 payload
            var decodedXml = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload));

            // Parse the XML to extract event type
            var doc = System.Xml.Linq.XDocument.Parse(decodedXml);
            var kindElement = doc.Descendants("kind").FirstOrDefault();
            var eventType = kindElement?.Value;

            if (string.IsNullOrEmpty(eventType))
            {
                return WebhookProcessingResult.Failure("Could not parse event type from test payload.");
            }

            // Map Braintree event type to Merchello event type
            var merchelloEventType = eventType switch
            {
                "transaction_settled" => WebhookEventType.PaymentCompleted,
                "transaction_settlement_declined" => WebhookEventType.PaymentFailed,
                "dispute_opened" => WebhookEventType.DisputeOpened,
                "dispute_won" or "dispute_lost" or "dispute_accepted" or "dispute_auto_accepted" or "dispute_expired" => WebhookEventType.DisputeResolved,
                "local_payment_funded" => WebhookEventType.PaymentCompleted,
                "local_payment_completed" => WebhookEventType.PaymentCompleted,
                "local_payment_reversed" => WebhookEventType.RefundCompleted,
                "local_payment_expired" => WebhookEventType.PaymentFailed,
                "subscription_charged_successfully" or "subscription_billing_skipped" => WebhookEventType.SubscriptionRenewed,
                "subscription_charged_unsuccessfully" or "subscription_went_past_due" => WebhookEventType.SubscriptionPaymentFailed,
                "subscription_went_active" => WebhookEventType.SubscriptionResumed,
                "subscription_canceled" => WebhookEventType.SubscriptionCancelled,
                "subscription_expired" => WebhookEventType.SubscriptionEnded,
                "subscription_trial_ended" => WebhookEventType.SubscriptionTrialEnding,
                "refund_failed" => WebhookEventType.RefundFailed,
                _ => WebhookEventType.Unknown
            };

            // Extract transaction ID if present
            var transactionId = doc.Descendants("id").FirstOrDefault()?.Value ?? $"test_{DateTime.UtcNow:yyyyMMddHHmmss}";

            // Extract currency code if present
            var currencyCode = doc.Descendants("currency-iso-code").FirstOrDefault()?.Value;

            // Extract invoice ID if present
            Guid? invoiceId = null;
            var invoiceIdElement = doc.Descendants("invoice-id").FirstOrDefault()
                ?? doc.Descendants("order-id").FirstOrDefault();
            if (invoiceIdElement != null && Guid.TryParse(invoiceIdElement.Value, out var parsedInvoiceId))
            {
                invoiceId = parsedInvoiceId;
            }

            // Extract amount (preferring dispute-specific fields for dispute events)
            decimal? amount = null;
            var amountElement = eventType switch
            {
                "dispute_won" => doc.Descendants("amount-won").FirstOrDefault()
                    ?? doc.Descendants("amount-disputed").FirstOrDefault()
                    ?? doc.Descendants("amount").FirstOrDefault(),
                "dispute_opened" or "dispute_lost" or "dispute_accepted" or "dispute_auto_accepted" or "dispute_expired" =>
                    doc.Descendants("amount-disputed").FirstOrDefault()
                    ?? doc.Descendants("amount").FirstOrDefault(),
                _ => doc.Descendants("amount").FirstOrDefault()
                    ?? doc.Descendants("price").FirstOrDefault()
            };
            if (amountElement != null &&
                decimal.TryParse(amountElement.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedAmount))
            {
                amount = parsedAmount;
            }

            // Extract dispute outcome & original transaction ID where applicable
            string? disputeOutcome = eventType switch
            {
                "dispute_won" => "won",
                "dispute_lost" or "dispute_accepted" or "dispute_auto_accepted" or "dispute_expired" => "lost",
                _ => null
            };

            string? originalTransactionId = null;
            if (merchelloEventType is WebhookEventType.DisputeOpened or WebhookEventType.DisputeResolved)
            {
                originalTransactionId = doc.Descendants("dispute")
                    .FirstOrDefault()?.Element("transaction")?.Element("id")?.Value;
            }
            else if (eventType == "local_payment_reversed")
            {
                var lpEl = doc.Descendants("local-payment").FirstOrDefault();
                originalTransactionId = lpEl?.Element("transaction")?.Element("id")?.Value
                    ?? lpEl?.Element("payment-id")?.Value
                    ?? transactionId;
            }
            else if (eventType == "refund_failed")
            {
                originalTransactionId = doc.Descendants("refunded-transaction-id").FirstOrDefault()?.Value;
            }

            string? reason = doc.Descendants("reason").FirstOrDefault()?.Value
                ?? doc.Descendants("processor-settlement-response-text").FirstOrDefault()?.Value
                ?? doc.Descendants("processor-response-text").FirstOrDefault()?.Value;

            Merchello.Core.Subscriptions.Models.SubscriptionWebhookData? subData = null;
            if (merchelloEventType is WebhookEventType.SubscriptionRenewed or WebhookEventType.SubscriptionPaymentFailed or
                WebhookEventType.SubscriptionCancelled or WebhookEventType.SubscriptionEnded or WebhookEventType.SubscriptionResumed or
                WebhookEventType.SubscriptionTrialEnding)
            {
                var subEl = doc.Descendants("subscription").FirstOrDefault();
                var subId = subEl?.Element("id")?.Value ?? transactionId;
                var txEl = subEl?.Descendants("transaction").FirstOrDefault();
                var isFree = eventType == "subscription_billing_skipped";
                var txId = isFree ? $"{subId}_free" : txEl?.Element("id")?.Value;
                if (isFree)
                {
                    amount = 0m;
                }

                if (!string.IsNullOrWhiteSpace(txId))
                {
                    transactionId = txId;
                }

                subData = new Merchello.Core.Subscriptions.Models.SubscriptionWebhookData
                {
                    ProviderSubscriptionId = subId,
                    ProviderPlanId = subEl?.Element("plan-id")?.Value,
                    ProviderInvoiceId = txId,
                    Amount = merchelloEventType is WebhookEventType.SubscriptionRenewed or WebhookEventType.SubscriptionPaymentFailed ? amount : null,
                    IsRegularRenewal = isFree,
                    CurrencyCode = currencyCode?.Trim().ToUpperInvariant()
                };
            }

            var timestamp = doc.Descendants("timestamp").FirstOrDefault()?.Value;
            var eventId = !string.IsNullOrWhiteSpace(timestamp)
                ? $"{eventType}:{transactionId}:{timestamp}"
                : $"{eventType}:{transactionId}";

            return WebhookProcessingResult.Successful(
                eventType: merchelloEventType,
                transactionId: transactionId,
                subscriptionData: subData,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                currencyCode: currencyCode,
                originalTransactionId: originalTransactionId,
                reason: reason,
                disputeOutcome: disputeOutcome);
        }
        catch (Exception ex)
        {
            return WebhookProcessingResult.Failure($"Failed to parse test webhook: {ex.Message}");
        }
    }

    /// <summary>
    /// Process a validated Braintree webhook notification.
    /// </summary>
    internal async Task<WebhookProcessingResult> ProcessBraintreeNotificationAsync(
        WebhookNotification notification,
        string? rawPayload = null)
    {
        switch (notification.Kind)
        {
            case WebhookKind.TRANSACTION_SETTLED:
                return HandleTransactionSettled(notification);

            case WebhookKind.TRANSACTION_SETTLEMENT_DECLINED:
                return HandleTransactionSettlementDeclined(notification);

            case WebhookKind.DISPUTE_OPENED:
                return HandleDisputeOpened(notification);

            case WebhookKind.DISPUTE_LOST:
            case WebhookKind.DISPUTE_ACCEPTED:
            case WebhookKind.DISPUTE_AUTO_ACCEPTED:
            case WebhookKind.DISPUTE_EXPIRED:
                return WithTime(HandleDisputeLost(notification), notification);

            case WebhookKind.DISPUTE_WON:
                return WithTime(HandleDisputeWon(notification), notification);

            case WebhookKind.REFUND_FAILED:
                return HandleRefundFailed(notification);

            case WebhookKind.LOCAL_PAYMENT_COMPLETED:
                return await HandleLocalPaymentCompletedAsync(notification, rawPayload);

            case WebhookKind.LOCAL_PAYMENT_REVERSED:
                return HandleLocalPaymentReversed(notification);

            case WebhookKind.LOCAL_PAYMENT_EXPIRED:
                return HandleLocalPaymentExpired(notification);

            case WebhookKind.LOCAL_PAYMENT_FUNDED:
                return HandleLocalPaymentFunded(notification);

            case WebhookKind.SUBSCRIPTION_CHARGED_SUCCESSFULLY:
                return HandleBraintreeSubscriptionNotification(notification, WebhookEventType.SubscriptionRenewed);

            // Braintree does not say whether it sends this in a trial, but no renewal starts before the first billing date.
            // That is a date in the merchant's time zone, so it can be a day later than the time of the event.
            case WebhookKind.SUBSCRIPTION_BILLING_SKIPPED
                when notification.Subscription?.FirstBillingDate > (notification.Timestamp ?? DateTime.UtcNow).AddDays(1):
                return WebhookProcessingResult.Successful(
                    WebhookEventType.Unknown,
                    transactionId: notification.Subscription.Id,
                    eventId: BuildNotificationEventId(notification, notification.Subscription.Id));

            // A discount or a credit covers this period
            case WebhookKind.SUBSCRIPTION_BILLING_SKIPPED:
                return HandleBraintreeSubscriptionNotification(notification, WebhookEventType.SubscriptionRenewed, isFree: true);

            case WebhookKind.SUBSCRIPTION_CHARGED_UNSUCCESSFULLY:
            case WebhookKind.SUBSCRIPTION_WENT_PAST_DUE:
                return HandleBraintreeSubscriptionNotification(notification, WebhookEventType.SubscriptionPaymentFailed);

            case WebhookKind.SUBSCRIPTION_WENT_ACTIVE:
                return HandleBraintreeSubscriptionNotification(notification, WebhookEventType.SubscriptionResumed);

            case WebhookKind.SUBSCRIPTION_CANCELED:
                return HandleBraintreeSubscriptionNotification(notification, WebhookEventType.SubscriptionCancelled);

            case WebhookKind.SUBSCRIPTION_EXPIRED:
                return HandleBraintreeSubscriptionNotification(notification, WebhookEventType.SubscriptionEnded);

            case WebhookKind.SUBSCRIPTION_TRIAL_ENDED:
                return HandleBraintreeSubscriptionNotification(notification, WebhookEventType.SubscriptionTrialEnding);

            default:
                // Acknowledge but don't process unknown events
                var unknownId = $"bt_{DateTime.UtcNow:yyyyMMddHHmmss}";
                return WebhookProcessingResult.Successful(
                    WebhookEventType.Unknown,
                    transactionId: unknownId,
                    eventId: BuildNotificationEventId(notification, unknownId));
        }
    }

    private WebhookProcessingResult HandleRefundFailed(WebhookNotification notification)
    {
        var txId = notification.Transaction?.Id ?? $"bt_refund_failed_{DateTime.UtcNow:yyyyMMddHHmmss}";
        logger.LogWarning(
            "Braintree refund failed webhook received for transaction {TransactionId}. Message: {Message}",
            txId,
            notification.Message);

        return WebhookProcessingResult.Successful(
            WebhookEventType.RefundFailed,
            transactionId: txId,
            invoiceId: ExtractInvoiceId(notification.Transaction),
            amount: notification.Transaction?.Amount,
            eventId: BuildNotificationEventId(notification, txId),
            currencyCode: notification.Transaction?.CurrencyIsoCode,
            originalTransactionId: notification.Transaction?.RefundedTransactionId,
            reason: notification.Message ?? "Refund failed");
    }

    private static WebhookProcessingResult HandleBraintreeSubscriptionNotification(
        WebhookNotification notification,
        WebhookEventType eventType,
        bool isFree = false)
    {
        var sub = notification.Subscription;
        if (sub == null || string.IsNullOrWhiteSpace(sub.Id))
        {
            var fallbackId = $"bt_sub_{DateTime.UtcNow:yyyyMMddHHmmss}";
            return WebhookProcessingResult.Successful(WebhookEventType.Unknown, transactionId: fallbackId, eventId: BuildNotificationEventId(notification, fallbackId));
        }

        // The latest transaction of a period that nothing was charged for belongs to an earlier one
        var latestTx = isFree
            ? null
            : sub.Transactions?
                .OrderByDescending(t => t.CreatedAt)
                .FirstOrDefault();
        var freePeriodId = isFree
            ? $"{sub.Id}_free_{sub.BillingPeriodStartDate ?? notification.Timestamp:yyyyMMdd}_{sub.CurrentBillingCycle}"
            : null;
        var txId = latestTx?.Id ?? freePeriodId ?? sub.Id;

        // Braintree knows one price for all items together, so it is no price for one item
        decimal? amount = isFree
            ? 0m
            : eventType is WebhookEventType.SubscriptionRenewed or WebhookEventType.SubscriptionPaymentFailed
                ? latestTx?.Amount ?? sub.Price
                : null;
        var failureReason = eventType == WebhookEventType.SubscriptionPaymentFailed
            ? (!string.IsNullOrWhiteSpace(latestTx?.ProcessorResponseText)
                ? latestTx.ProcessorResponseText
                : latestTx?.GatewayRejectionReason.ToString())
            : null;
        var subData = new Merchello.Core.Subscriptions.Models.SubscriptionWebhookData
        {
            ProviderSubscriptionId = sub.Id,
            ProviderPlanId = sub.PlanId,
            ProviderInvoiceId = latestTx?.Id ?? freePeriodId,
            Status = MapBraintreeSubscriptionStatus(sub),
            Amount = amount,
            IsRegularRenewal = isFree,
            CurrencyCode = latestTx?.CurrencyIsoCode,
            CurrentPeriodStartUtc = sub.BillingPeriodStartDate,
            CurrentPeriodEndUtc = sub.BillingPeriodEndDate,
            NextBillingDateUtc = sub.NextBillingDate,
            TrialEndsAtUtc = sub.HasTrialPeriod == true ? sub.FirstBillingDate : null,
            FailureReason = failureReason
        };

        return WebhookProcessingResult.Successful(
            eventType: eventType,
            transactionId: txId,
            subscriptionData: subData,
            amount: subData.Amount,
            eventId: BuildNotificationEventId(notification, txId),
            currencyCode: latestTx?.CurrencyIsoCode,
            reason: failureReason);
    }

    private WebhookProcessingResult HandleTransactionSettled(WebhookNotification notification)
    {
        var transaction = notification.Transaction;
        if (transaction == null)
        {
            return WebhookProcessingResult.Failure("Could not parse transaction from webhook.");
        }

        var invoiceId = ExtractInvoiceId(transaction);
        var riskScore = MapBraintreeRiskScore(transaction.RiskData);
        var (settlementCurrency, settlementAmount, settlementRate) = ExtractBraintreeSettlement(transaction);

        return WebhookProcessingResult.Successful(
            eventType: IsRefund(transaction) ? WebhookEventType.RefundCompleted : WebhookEventType.PaymentCompleted,
            transactionId: transaction.Id,
            invoiceId: invoiceId,
            amount: transaction.Amount,
            settlementCurrency: settlementCurrency,
            settlementExchangeRate: settlementRate,
            settlementAmount: settlementAmount,
            riskScore: riskScore,
            riskScoreSource: riskScore.HasValue ? "braintree-advanced-fraud" : null,
            eventId: BuildNotificationEventId(notification, transaction.Id),
            currencyCode: transaction.CurrencyIsoCode,
            originalTransactionId: IsRefund(transaction) ? transaction.RefundedTransactionId : null);
    }

    // Transaction webhooks cover refunds as well as sales
    private static bool IsRefund(Transaction transaction) =>
        transaction.Type == TransactionType.CREDIT && !string.IsNullOrWhiteSpace(transaction.RefundedTransactionId);

    private WebhookProcessingResult HandleTransactionSettlementDeclined(WebhookNotification notification)
    {
        var transaction = notification.Transaction;
        if (transaction == null)
        {
            return WebhookProcessingResult.Failure("Could not parse transaction from webhook.");
        }

        var invoiceId = ExtractInvoiceId(transaction);
        var reason = !string.IsNullOrWhiteSpace(transaction.ProcessorSettlementResponseText)
            ? transaction.ProcessorSettlementResponseText
            : !string.IsNullOrWhiteSpace(transaction.ProcessorResponseText)
                ? transaction.ProcessorResponseText
                : transaction.Status.ToString();

        return WebhookProcessingResult.Successful(
            eventType: IsRefund(transaction) ? WebhookEventType.RefundFailed : WebhookEventType.PaymentFailed,
            transactionId: transaction.Id,
            invoiceId: invoiceId,
            amount: transaction.Amount,
            eventId: BuildNotificationEventId(notification, transaction.Id),
            currencyCode: transaction.CurrencyIsoCode,
            originalTransactionId: IsRefund(transaction) ? transaction.RefundedTransactionId : null,
            reason: reason);
    }

    private static WebhookProcessingResult WithTime(WebhookProcessingResult result, WebhookNotification notification)
    {
        result.OccurredAtUtc = notification.Timestamp?.ToUniversalTime();
        return result;
    }

    private WebhookProcessingResult HandleDisputeOpened(WebhookNotification notification)
    {
        var dispute = notification.Dispute;
        if (dispute == null)
        {
            return WebhookProcessingResult.Failure("Could not parse dispute from webhook.");
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.DisputeOpened,
            transactionId: dispute.Id,
            amount: dispute.AmountDisputed ?? dispute.Amount,
            eventId: BuildNotificationEventId(notification, dispute.Id),
            currencyCode: dispute.CurrencyIsoCode,
            originalTransactionId: dispute.Transaction?.Id,
            reason: dispute.Reason.ToString());
    }

    private WebhookProcessingResult HandleDisputeLost(WebhookNotification notification)
    {
        var dispute = notification.Dispute;
        if (dispute == null)
        {
            return WebhookProcessingResult.Failure("Could not parse dispute from webhook.");
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.DisputeResolved,
            transactionId: dispute.Id,
            amount: dispute.AmountDisputed ?? dispute.Amount,
            eventId: BuildNotificationEventId(notification, dispute.Id),
            currencyCode: dispute.CurrencyIsoCode,
            originalTransactionId: dispute.Transaction?.Id,
            reason: dispute.Reason.ToString(),
            disputeOutcome: "lost");
    }

    private WebhookProcessingResult HandleDisputeWon(WebhookNotification notification)
    {
        var dispute = notification.Dispute;
        if (dispute == null)
        {
            return WebhookProcessingResult.Failure("Could not parse dispute from webhook.");
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.DisputeResolved,
            transactionId: dispute.Id,
            amount: dispute.AmountWon ?? dispute.AmountDisputed ?? dispute.Amount,
            eventId: BuildNotificationEventId(notification, dispute.Id),
            currencyCode: dispute.CurrencyIsoCode,
            originalTransactionId: dispute.Transaction?.Id,
            reason: dispute.Reason.ToString(),
            disputeOutcome: "won");
    }

    private async Task<WebhookProcessingResult> HandleLocalPaymentCompletedAsync(
        WebhookNotification notification,
        string? rawPayload)
    {
        var localPayment = notification.LocalPaymentCompleted;
        if (localPayment == null)
        {
            return WebhookProcessingResult.Failure("Could not parse local payment completion from webhook.");
        }

        var transaction = localPayment.Transaction;
        if (transaction != null && !string.IsNullOrWhiteSpace(transaction.Id))
        {
            var invoiceId = ExtractInvoiceId(transaction);

            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.PaymentCompleted,
                transactionId: transaction.Id,
                invoiceId: invoiceId,
                amount: transaction.Amount,
                eventId: BuildNotificationEventId(notification, transaction.Id),
                currencyCode: transaction.CurrencyIsoCode);
        }

        var (xmlOrderId, xmlAmount, xmlCurrency) = TryExtractLocalPaymentXmlFields(rawPayload);

        // If the buyer closed the browser before returning to checkout, Braintree delivers a
        // local_payment_completed webhook with PaymentMethodNonce and no Transaction yet.
        // Complete the sale idempotently using PaymentId as ApiRequestKey.
        if (transaction == null &&
            !string.IsNullOrWhiteSpace(localPayment.PaymentMethodNonce) &&
            xmlOrderId.HasValue &&
            _gateway != null)
        {
            if (xmlAmount is not > 0m)
            {
                return WebhookProcessingResult.Failure(
                    "Local payment webhook did not report a positive transaction amount.");
            }

            var resolvedMerchantAccountId = ResolveMerchantAccountId(xmlCurrency, out var accountError);
            if (accountError != null)
            {
                return WebhookProcessingResult.Failure(accountError);
            }

            var saleRequest = new TransactionRequest
            {
                Amount = currencyService != null && !string.IsNullOrWhiteSpace(xmlCurrency)
                    ? currencyService.Round(xmlAmount.Value, xmlCurrency)
                    : xmlAmount.Value,
                PaymentMethodNonce = localPayment.PaymentMethodNonce,
                OrderId = xmlOrderId.Value.ToString(),
                ApiRequestKey = string.IsNullOrWhiteSpace(localPayment.PaymentId) ? null : localPayment.PaymentId.Trim(),
                Options = new TransactionOptionsRequest
                {
                    SubmitForSettlement = true
                }
            };

            if (!string.IsNullOrWhiteSpace(resolvedMerchantAccountId))
            {
                saleRequest.MerchantAccountId = resolvedMerchantAccountId;
            }

            var saleResult = await SendSaleAsync(_gateway, saleRequest);
            if (saleResult.IsSuccess() && saleResult.Target != null && !string.IsNullOrWhiteSpace(saleResult.Target.Id))
            {
                var settledTx = saleResult.Target;
                return WebhookProcessingResult.Successful(
                    eventType: WebhookEventType.PaymentCompleted,
                    transactionId: settledTx.Id,
                    invoiceId: ExtractInvoiceId(settledTx) ?? xmlOrderId,
                    amount: settledTx.Amount ?? xmlAmount,
                    eventId: BuildNotificationEventId(notification, settledTx.Id),
                    currencyCode: settledTx.CurrencyIsoCode ?? xmlCurrency);
            }

            return WebhookProcessingResult.Failure(
                $"Failed to execute local payment sale from webhook: {FormatBraintreeErrors(saleResult.Errors, saleResult.Message)}");
        }

        if (string.IsNullOrWhiteSpace(localPayment.PaymentId))
        {
            return WebhookProcessingResult.Failure("Could not parse local payment ID from webhook.");
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentCompleted,
            transactionId: localPayment.PaymentId,
            invoiceId: xmlOrderId,
            amount: xmlAmount,
            eventId: BuildNotificationEventId(notification, localPayment.PaymentId),
            currencyCode: xmlCurrency);
    }

    private static (Guid? OrderId, decimal? Amount, string? CurrencyCode) TryExtractLocalPaymentXmlFields(string? rawPayload)
    {
        if (string.IsNullOrWhiteSpace(rawPayload))
        {
            return (null, null, null);
        }

        try
        {
            var decodedXml = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(rawPayload));
            var doc = System.Xml.Linq.XDocument.Parse(decodedXml);

            Guid? orderId = null;
            var orderIdStr = doc.Descendants("order-id").FirstOrDefault()?.Value;
            if (!string.IsNullOrWhiteSpace(orderIdStr) && Guid.TryParse(orderIdStr, out var parsedOrderId))
            {
                orderId = parsedOrderId;
            }

            decimal? amount = null;
            var amountStr = doc.Descendants("amount").FirstOrDefault()?.Value;
            if (!string.IsNullOrWhiteSpace(amountStr) &&
                decimal.TryParse(amountStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedAmount))
            {
                amount = parsedAmount;
            }

            var currency = doc.Descendants("currency-iso-code").FirstOrDefault()?.Value;
            return (orderId, amount, currency);
        }
        catch
        {
            return (null, null, null);
        }
    }

    private static WebhookProcessingResult HandleLocalPaymentReversed(WebhookNotification notification)
    {
        var localPayment = notification.LocalPaymentReversed;
        if (localPayment == null || string.IsNullOrWhiteSpace(localPayment.PaymentId))
        {
            return WebhookProcessingResult.Failure("Could not parse local payment reversal from webhook.");
        }

        var reversedTransaction = notification.Transaction;
        var originalTransactionId = !string.IsNullOrWhiteSpace(reversedTransaction?.Id)
            ? reversedTransaction.Id
            : localPayment.PaymentId;

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.RefundCompleted,
            transactionId: localPayment.PaymentId,
            invoiceId: ExtractInvoiceId(reversedTransaction),
            amount: reversedTransaction?.Amount,
            eventId: BuildNotificationEventId(notification, localPayment.PaymentId),
            currencyCode: reversedTransaction?.CurrencyIsoCode,
            originalTransactionId: originalTransactionId,
            reason: "Local payment reversed");
    }

    private static WebhookProcessingResult HandleLocalPaymentExpired(WebhookNotification notification)
    {
        var localPayment = notification.LocalPaymentExpired;
        if (localPayment == null || string.IsNullOrWhiteSpace(localPayment.PaymentId))
        {
            return WebhookProcessingResult.Failure("Could not parse local payment expiry from webhook.");
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentFailed,
            transactionId: localPayment.PaymentId,
            eventId: BuildNotificationEventId(notification, localPayment.PaymentId));
    }

    private static WebhookProcessingResult HandleLocalPaymentFunded(WebhookNotification notification)
    {
        var localPayment = notification.LocalPaymentFunded;
        if (localPayment == null)
        {
            return WebhookProcessingResult.Failure("Could not parse local payment funding from webhook.");
        }

        var transaction = localPayment.Transaction;
        if (transaction != null && !string.IsNullOrWhiteSpace(transaction.Id))
        {
            var invoiceId = ExtractInvoiceId(transaction);

            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.PaymentCompleted,
                transactionId: transaction.Id,
                invoiceId: invoiceId,
                amount: transaction.Amount,
                eventId: BuildNotificationEventId(notification, transaction.Id),
                currencyCode: transaction.CurrencyIsoCode);
        }

        if (string.IsNullOrWhiteSpace(localPayment.PaymentId))
        {
            return WebhookProcessingResult.Failure("Could not parse local payment ID from webhook.");
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentCompleted,
            transactionId: localPayment.PaymentId,
            eventId: BuildNotificationEventId(notification, localPayment.PaymentId));
    }

    private static Guid? ExtractInvoiceId(Transaction? transaction)
    {
        if (transaction == null)
        {
            return null;
        }

        if (transaction.CustomFields?.TryGetValue("invoice_id", out var invoiceIdStr) == true &&
            Guid.TryParse(invoiceIdStr, out var parsedInvoiceId))
        {
            return parsedInvoiceId;
        }

        if (!string.IsNullOrWhiteSpace(transaction.OrderId) &&
            Guid.TryParse(transaction.OrderId, out var orderInvoiceId))
        {
            return orderInvoiceId;
        }

        return null;
    }

    private static string BuildNotificationEventId(WebhookNotification notification, string subjectId)
    {
        var ts = notification.Timestamp?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        return !string.IsNullOrEmpty(ts)
            ? $"{notification.Kind}:{subjectId}:{ts}"
            : $"{notification.Kind}:{subjectId}";
    }

    // =====================================================
    // Webhook Testing (Simulation)
    // =====================================================

    /// <inheritdoc />
    /// <remarks>
    /// Returns the Braintree webhook events that can be simulated for testing.
    /// These match the events configured in the Braintree Control Panel.
    /// </remarks>
    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        List<WebhookEventTemplate> templates =
        [
            new()
            {
                EventType = "transaction_settled",
                DisplayName = "Transaction Settled",
                Description = "Fired when a transaction is successfully settled and funds are transferred.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "transaction_settlement_declined",
                DisplayName = "Transaction Settlement Declined",
                Description = "Fired when a transaction settlement is declined by the processor.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "dispute_opened",
                DisplayName = "Dispute Opened",
                Description = "Fired when a customer initiates a chargeback or dispute.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeOpened
            },
            new()
            {
                EventType = "dispute_won",
                DisplayName = "Dispute Won",
                Description = "Fired when a dispute is resolved in the merchant's favor.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeResolved
            },
            new()
            {
                EventType = "dispute_lost",
                DisplayName = "Dispute Lost",
                Description = "Fired when a dispute is resolved in the customer's favor (chargeback applied).",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeResolved
            },
            // Local Payment Methods webhooks
            new()
            {
                EventType = "local_payment_completed",
                DisplayName = "Local Payment Completed",
                Description = "Fired when a local payment method (iDEAL, Bancontact, EPS, P24) completes successfully.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "local_payment_funded",
                DisplayName = "Local Payment Funded",
                Description = "Fired when a local payment method has been funded and a transaction is available.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "local_payment_reversed",
                DisplayName = "Local Payment Reversed",
                Description = "Fired when a local payment is reversed.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            },
            new()
            {
                EventType = "local_payment_expired",
                DisplayName = "Local Payment Expired",
                Description = "Fired when a local payment expires before completion.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            // Additional dispute & refund webhooks
            new()
            {
                EventType = "dispute_accepted",
                DisplayName = "Dispute Accepted",
                Description = "Fired when a dispute is accepted by the merchant (resolved as lost).",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeResolved
            },
            new()
            {
                EventType = "dispute_under_review",
                DisplayName = "Dispute Under Review",
                Description = "Fired when dispute evidence has been submitted and is under review.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.Unknown
            },
            new()
            {
                EventType = "transaction_disbursed",
                DisplayName = "Transaction Disbursed",
                Description = "Fired when funds are disbursed to your bank account (settlement).",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.Unknown
            },
            new()
            {
                EventType = "refund_failed",
                DisplayName = "Refund Failed",
                Description = "Fired when an asynchronous refund fails to settle.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundFailed
            },
            // Subscription lifecycle webhooks
            new()
            {
                EventType = "subscription_charged_successfully",
                DisplayName = "Subscription Charged Successfully",
                Description = "Fired when a recurring subscription billing cycle succeeds.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.SubscriptionRenewed
            },
            new()
            {
                EventType = "subscription_billing_skipped",
                DisplayName = "Subscription Billing Skipped",
                Description = "Fired when a discount or a credit covers a billing cycle, so nothing is charged for it.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.SubscriptionRenewed
            },
            new()
            {
                EventType = "subscription_charged_unsuccessfully",
                DisplayName = "Subscription Charged Unsuccessfully",
                Description = "Fired when a recurring subscription billing charge fails.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.SubscriptionPaymentFailed
            },
            new()
            {
                EventType = "subscription_went_past_due",
                DisplayName = "Subscription Went Past Due",
                Description = "Fired when a subscription transitions to past-due status.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.SubscriptionPaymentFailed
            },
            new()
            {
                EventType = "subscription_went_active",
                DisplayName = "Subscription Went Active",
                Description = "Fired when a subscription becomes active (including recovery from past due).",
                Category = WebhookEventCategory.Other,
                MerchelloEventType = WebhookEventType.SubscriptionResumed
            },
            new()
            {
                EventType = "subscription_canceled",
                DisplayName = "Subscription Canceled",
                Description = "Fired when a subscription is cancelled.",
                Category = WebhookEventCategory.Other,
                MerchelloEventType = WebhookEventType.SubscriptionCancelled
            },
            new()
            {
                EventType = "subscription_expired",
                DisplayName = "Subscription Expired",
                Description = "Fired when a subscription reaches the end of its billing cycles.",
                Category = WebhookEventCategory.Other,
                MerchelloEventType = WebhookEventType.SubscriptionEnded
            }
        ];

        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(templates);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Generates a realistic Braintree webhook payload for testing.
    /// Braintree webhooks use XML format with base64-encoded payload and signature.
    /// See: https://developer.paypal.com/braintree/docs/guides/webhooks/overview
    /// </remarks>
    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        // If custom payload provided, use it directly
        if (!string.IsNullOrWhiteSpace(parameters.CustomPayload))
        {
            return ValueTask.FromResult<(string, IDictionary<string, string>)>((
                parameters.CustomPayload,
                new Dictionary<string, string>
                {
                    ["bt_signature"] = "test_signature|test_payload",
                    ["Content-Type"] = "application/x-www-form-urlencoded"
                }));
        }

        // Generate appropriate payload based on event type
        var transactionId = parameters.TransactionId ?? $"bt_test_{Guid.NewGuid():N}"[..20];
        var invoiceId = parameters.InvoiceId ?? Guid.NewGuid();
        var amount = parameters.Amount;
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

        // Map event type string to Braintree notification kind
        var webhookKind = parameters.EventType.ToLowerInvariant() switch
        {
            "transaction_settled" => "transaction_settled",
            "transaction_settlement_declined" => "transaction_settlement_declined",
            "dispute_opened" => "dispute_opened",
            "dispute_won" => "dispute_won",
            "dispute_lost" => "dispute_lost",
            "dispute_accepted" => "dispute_accepted",
            "dispute_auto_accepted" => "dispute_auto_accepted",
            "dispute_expired" => "dispute_expired",
            "dispute_under_review" => "dispute_under_review",
            "transaction_disbursed" => "transaction_disbursed",
            "refund_failed" => "refund_failed",
            "local_payment_funded" => "local_payment_funded",
            "local_payment_completed" => "local_payment_completed",
            "local_payment_reversed" => "local_payment_reversed",
            "local_payment_expired" => "local_payment_expired",
            "subscription_charged_successfully" => "subscription_charged_successfully",
            "subscription_billing_skipped" => "subscription_billing_skipped",
            "subscription_charged_unsuccessfully" => "subscription_charged_unsuccessfully",
            "subscription_went_past_due" => "subscription_went_past_due",
            "subscription_went_active" => "subscription_went_active",
            "subscription_canceled" => "subscription_canceled",
            "subscription_expired" => "subscription_expired",
            _ => "transaction_settled"
        };

        // Generate XML payload (simplified version of Braintree's format)
        var currency = !string.IsNullOrWhiteSpace(parameters.Currency)
            ? parameters.Currency.Trim().ToUpperInvariant()
            : "USD";
        var xmlPayload = GenerateBraintreeXmlPayload(webhookKind, transactionId, invoiceId, amount, currency, timestamp);

        // Braintree sends payloads as base64-encoded XML
        var encodedPayload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(xmlPayload));

        // The actual payload sent to the endpoint
        var payload = encodedPayload;

        var headers = new Dictionary<string, string>
        {
            ["bt_signature"] = $"test_public_key|{GenerateTestSignature(encodedPayload)}",
            ["bt-signature"] = $"test_public_key|{GenerateTestSignature(encodedPayload)}",
            ["Content-Type"] = "application/x-www-form-urlencoded"
        };

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
    }

    private string GenerateBraintreeXmlPayload(string kind, string transactionId, Guid invoiceId, decimal amount, string currency, string timestamp)
    {
        var decimals = currencyService?.GetDecimalPlaces(currency) ?? 2;
        var format = $"F{decimals}";
        var rounded = currencyService != null ? currencyService.Round(amount, currency) : Math.Round(amount, decimals, MidpointRounding.AwayFromZero);
        var formattedAmount = rounded.ToString(format, CultureInfo.InvariantCulture);
        var zeroAmount = 0m.ToString(format, CultureInfo.InvariantCulture);

        // Braintree uses XML for webhook payloads
        return kind switch
        {
            "transaction_settled" or "transaction_settlement_declined" or "refund_failed" => $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <notification>
                    <kind>{kind}</kind>
                    <timestamp type="datetime">{timestamp}</timestamp>
                    <subject>
                        <transaction>
                            <id>{transactionId}</id>
                            <order-id>{invoiceId}</order-id>
                            <status>{(kind == "transaction_settled" ? "settled" : kind == "refund_failed" ? "failed" : "settlement_declined")}</status>
                            <type>{(kind == "refund_failed" ? "credit" : "sale")}</type>
                            <amount>{formattedAmount}</amount>
                            <currency-iso-code>{currency}</currency-iso-code>
                            <processor-settlement-response-text>{(kind == "transaction_settlement_declined" ? "Settlement declined" : "")}</processor-settlement-response-text>
                            <created-at type="datetime">{timestamp}</created-at>
                            <updated-at type="datetime">{timestamp}</updated-at>
                            <payment-instrument-type>credit_card</payment-instrument-type>
                            <credit-card>
                                <bin>411111</bin>
                                <last-4>1111</last-4>
                                <card-type>Visa</card-type>
                                <expiration-month>12</expiration-month>
                                <expiration-year>2025</expiration-year>
                            </credit-card>
                        </transaction>
                    </subject>
                </notification>
                """,
            "dispute_opened" or "dispute_won" or "dispute_lost" or "dispute_accepted" or "dispute_auto_accepted" or "dispute_expired" => $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <notification>
                    <kind>{kind}</kind>
                    <timestamp type="datetime">{timestamp}</timestamp>
                    <subject>
                        <dispute>
                            <id>dp_{transactionId}</id>
                            <amount-disputed>{formattedAmount}</amount-disputed>
                            <amount-won>{(kind == "dispute_won" ? formattedAmount : zeroAmount)}</amount-won>
                            <case-number>CB123456</case-number>
                            <currency-iso-code>{currency}</currency-iso-code>
                            <reason>fraud</reason>
                            <reason-code>83</reason-code>
                            <status>{(kind == "dispute_opened" ? "open" : kind == "dispute_won" ? "won" : kind == "dispute_accepted" || kind == "dispute_auto_accepted" ? "accepted" : kind == "dispute_expired" ? "expired" : "lost")}</status>
                            <received-date type="date">{DateTime.UtcNow:yyyy-MM-dd}</received-date>
                            <reply-by-date type="date">{DateTime.UtcNow.AddDays(21):yyyy-MM-dd}</reply-by-date>
                            <transaction>
                                <id>{transactionId}</id>
                                <amount>{formattedAmount}</amount>
                            </transaction>
                        </dispute>
                    </subject>
                </notification>
                """,
            "local_payment_funded" or "local_payment_completed" or "local_payment_reversed" or "local_payment_expired" => $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <notification>
                    <kind>{kind}</kind>
                    <timestamp type="datetime">{timestamp}</timestamp>
                    <subject>
                        <local-payment>
                            <payment-id>{transactionId}</payment-id>
                            <id>{transactionId}</id>
                            <order-id>{invoiceId}</order-id>
                            <payer-id>PAYER123</payer-id>
                            <payment-method-nonce>fake-valid-nonce</payment-method-nonce>
                            <transaction>
                                <id>{transactionId}</id>
                                <order-id>{invoiceId}</order-id>
                                <status>{(kind == "local_payment_completed" ? "settled" : kind == "local_payment_funded" ? "submitted_for_settlement" : kind == "local_payment_reversed" ? "voided" : "failed")}</status>
                                <amount>{formattedAmount}</amount>
                                <currency-iso-code>{currency}</currency-iso-code>
                            </transaction>
                            <funding-source>ideal</funding-source>
                        </local-payment>
                    </subject>
                </notification>
                """,
            "subscription_charged_successfully" or "subscription_billing_skipped" or "subscription_charged_unsuccessfully" or "subscription_went_past_due" or "subscription_went_active" or "subscription_canceled" or "subscription_expired" => $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <notification>
                    <kind>{kind}</kind>
                    <timestamp type="datetime">{timestamp}</timestamp>
                    <subject>
                        <subscription>
                            <id>sub_{transactionId}</id>
                            <plan-id>plan_default</plan-id>
                            <price>{formattedAmount}</price>
                            <status>{(kind is "subscription_went_past_due" or "subscription_charged_unsuccessfully" ? "Past Due" : kind == "subscription_canceled" ? "Canceled" : kind == "subscription_expired" ? "Expired" : "Active")}</status>
                            <transactions type="array">
                                <transaction>
                                    <id>{transactionId}</id>
                                    <amount>{formattedAmount}</amount>
                                    <currency-iso-code>{currency}</currency-iso-code>
                                </transaction>
                            </transactions>
                        </subscription>
                    </subject>
                </notification>
                """,
            _ => $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <notification>
                    <kind>{kind}</kind>
                    <timestamp type="datetime">{timestamp}</timestamp>
                    <subject></subject>
                </notification>
                """
        };
    }

    private static string GenerateTestSignature(string payload)
    {
        // Generate a mock signature for testing
        // In production, Braintree signs with HMAC-SHA1
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(payload + "test_secret"));
        return Convert.ToBase64String(hash)[..20];
    }

    // =====================================================
    // Helpers
    // =====================================================

    /// <summary>
    /// Maps Braintree risk data to our 0-100 scale.
    /// Braintree Advanced Fraud Protection provides risk decisions and scores.
    /// </summary>
    /// <param name="riskData">The risk data from the transaction.</param>
    /// <returns>Risk score on 0-100 scale, or null if no risk data available.</returns>
    private static decimal? MapBraintreeRiskScore(RiskData? riskData)
    {
        if (riskData == null)
        {
            return null;
        }

        // Try to get the numeric risk score first (available with Fraud Protection Advanced)
        if (!string.IsNullOrEmpty(riskData.TransactionRiskScore) &&
            int.TryParse(riskData.TransactionRiskScore, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericScore))
        {
            // Braintree risk scores are typically 0-99, map to 0-100
            return Math.Min(numericScore, 100);
        }

        // Fall back to decision-based mapping
        // Braintree uses decision strings: "Approve", "Review", "Decline"
        // Note: Braintree SDK uses lowercase property names
        return riskData.decision?.ToLowerInvariant() switch
        {
            "approve" => 10m,   // Low risk
            "review" => 60m,   // Medium risk - needs manual review
            "decline" => 90m,  // High risk
            _ => (decimal?)null
        };
    }

    // =====================================================
    // Vaulted Payments
    // =====================================================

    /// <inheritdoc />
    /// <remarks>
    /// Creates a Braintree client token for saving a payment method.
    /// Uses the Vault without charging: https://developer.paypal.com/braintree/docs/guides/credit-cards/vault
    /// </remarks>
    public override async Task<VaultSetupResult> CreateVaultSetupSessionAsync(
        VaultSetupRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.CustomerId == Guid.Empty)
        {
            return VaultSetupResult.Failed("CustomerId is required.");
        }

        if (string.IsNullOrWhiteSpace(request.CustomerEmail))
        {
            return VaultSetupResult.Failed("CustomerEmail is required.");
        }

        if (_gateway is null)
        {
            return VaultSetupResult.Failed("Braintree is not configured. Please add your API credentials.");
        }

        try
        {
            // Get or create a Braintree customer
            var braintreeCustomerId = await GetOrCreateBraintreeCustomerAsync(
                request.CustomerId,
                request.CustomerEmail,
                request.CustomerName,
                cancellationToken);

            // Generate a client token for this customer
            var clientTokenRequest = new ClientTokenRequest
            {
                CustomerId = braintreeCustomerId
            };

            var clientToken = await _gateway.ClientToken.GenerateAsync(clientTokenRequest);

            // Create a unique session ID for tracking
            var sessionId = $"vault_{request.CustomerId}_{DateTime.UtcNow.Ticks}";

            return new VaultSetupResult
            {
                Success = true,
                SetupSessionId = sessionId,
                ClientSecret = clientToken, // Braintree uses client token
                ProviderCustomerId = braintreeCustomerId,
                SdkConfig = new Dictionary<string, object>
                {
                    ["clientToken"] = clientToken,
                    ["returnUrl"] = request.ReturnUrl ?? string.Empty
                }
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to create Braintree vault setup session");
            return VaultSetupResult.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Confirms a vault setup by storing the payment method nonce.
    /// The nonce comes from Drop-in UI or Hosted Fields after customer enters card details.
    /// </remarks>
    public override async Task<VaultConfirmResult> ConfirmVaultSetupAsync(
        VaultConfirmRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.CustomerId == Guid.Empty)
        {
            return VaultConfirmResult.Failed("CustomerId is required.");
        }

        if (_gateway is null)
        {
            return VaultConfirmResult.Failed("Braintree is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.SetupSessionId))
        {
            return VaultConfirmResult.Failed("SetupSessionId is required.");
        }

        if (string.IsNullOrEmpty(request.PaymentMethodToken))
        {
            return VaultConfirmResult.Failed("Payment method nonce is required for Braintree vault confirmation.");
        }

        // Derive the Braintree customer ID deterministically from the authenticated Merchello CustomerId
        // and reject any client-supplied mismatch to prevent cross-customer vault IDOR.
        var verifiedCustomerId = GetBraintreeCustomerId(request.CustomerId);
        if (!string.IsNullOrWhiteSpace(request.ProviderCustomerId) &&
            !string.Equals(request.ProviderCustomerId.Trim(), verifiedCustomerId, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Rejected Braintree vault confirmation with mismatched ProviderCustomerId for customer {CustomerId}.",
                request.CustomerId);
            return VaultConfirmResult.Failed("ProviderCustomerId does not match the authenticated customer.");
        }

        try
        {
            // Create a payment method from the nonce
            var options = new PaymentMethodOptionsRequest
            {
                MakeDefault = request.SetAsDefault,
                VerifyCard = true // Verify card before storing
            };

            if (!string.IsNullOrWhiteSpace(_merchantAccountId))
            {
                options.VerificationMerchantAccountId = _merchantAccountId;
            }

            var paymentMethodRequest = new PaymentMethodRequest
            {
                CustomerId = verifiedCustomerId,
                PaymentMethodNonce = request.PaymentMethodToken,
                Options = options
            };

            var result = await _gateway.PaymentMethod.CreateAsync(paymentMethodRequest);

            if (!result.IsSuccess())
            {
                return VaultConfirmResult.Failed(FormatBraintreeErrors(result.Errors, result.Message));
            }

            var paymentMethod = result.Target;

            // Extract details based on payment method type
            if (paymentMethod is CreditCard card)
            {
                return new VaultConfirmResult
                {
                    Success = true,
                    ProviderMethodId = card.Token,
                    ProviderCustomerId = verifiedCustomerId,
                    MethodType = SavedPaymentMethodType.Card,
                    CardBrand = card.CardType.ToString(),
                    Last4 = card.LastFour,
                    ExpiryMonth = int.TryParse(card.ExpirationMonth, NumberStyles.Integer, CultureInfo.InvariantCulture, out var month) ? month : (int?)null,
                    ExpiryYear = int.TryParse(card.ExpirationYear, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) ? year : (int?)null,
                    DisplayLabel = $"{card.CardType.ToString().ToCardBrandName()} ending in {card.LastFour}",
                    ExtendedData = new Dictionary<string, object>
                    {
                        ["bin"] = card.Bin ?? string.Empty,
                        ["uniqueNumberIdentifier"] = card.UniqueNumberIdentifier ?? string.Empty
                    }
                };
            }

            if (paymentMethod is PayPalAccount paypal)
            {
                return new VaultConfirmResult
                {
                    Success = true,
                    ProviderMethodId = paypal.Token,
                    ProviderCustomerId = verifiedCustomerId,
                    MethodType = SavedPaymentMethodType.PayPal,
                    DisplayLabel = $"PayPal - {paypal.Email}",
                    ExtendedData = new Dictionary<string, object>
                    {
                        ["email"] = paypal.Email ?? string.Empty,
                        ["payerId"] = paypal.PayerId ?? string.Empty
                    }
                };
            }

            if (paymentMethod is VenmoAccount venmo)
            {
                return new VaultConfirmResult
                {
                    Success = true,
                    ProviderMethodId = venmo.Token,
                    ProviderCustomerId = verifiedCustomerId,
                    MethodType = SavedPaymentMethodType.Other,
                    DisplayLabel = !string.IsNullOrWhiteSpace(venmo.Username)
                        ? $"Venmo - @{venmo.Username.TrimStart('@')}"
                        : "Venmo account",
                    ExtendedData = new Dictionary<string, object>
                    {
                        ["username"] = venmo.Username ?? string.Empty,
                        ["venmoUserId"] = venmo.VenmoUserId ?? string.Empty,
                        ["sourceDescription"] = venmo.SourceDescription ?? string.Empty
                    }
                };
            }

            // Generic handling for other payment method types
            return new VaultConfirmResult
            {
                Success = true,
                ProviderMethodId = paymentMethod.Token,
                ProviderCustomerId = verifiedCustomerId,
                MethodType = SavedPaymentMethodType.Other,
                DisplayLabel = "Saved payment method"
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to confirm Braintree vault setup");
            return VaultConfirmResult.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Charges a vaulted payment method using the stored token.
    /// See: https://developer.paypal.com/braintree/docs/guides/credit-cards/vault#charging-a-vaulted-payment-method
    /// </remarks>
    public override async Task<PaymentResult> ChargeVaultedMethodAsync(
        ChargeVaultedMethodRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderMethodId))
        {
            return PaymentResult.Failed("ProviderMethodId is required.");
        }

        if (request.Amount <= 0)
        {
            return PaymentResult.Failed("Amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.CurrencyCode))
        {
            return PaymentResult.Failed("CurrencyCode is required.");
        }

        if (_gateway is null)
        {
            return PaymentResult.Failed("Braintree is not configured.");
        }

        var saleSent = false;
        try
        {
            var resolvedMerchantAccountId = ResolveMerchantAccountId(request.CurrencyCode, out var accountError);
            if (accountError != null)
            {
                return PaymentResult.Failed(accountError, "unsupported_currency");
            }

            var roundedAmount = currencyService != null
                ? currencyService.Round(request.Amount, request.CurrencyCode)
                : request.Amount;

            var transactionRequest = new TransactionRequest
            {
                Amount = roundedAmount,
                PaymentMethodToken = request.ProviderMethodId,
                CustomerId = request.ProviderCustomerId,
                OrderId = request.InvoiceId != Guid.Empty ? request.InvoiceId.ToString() : null,
                ApiRequestKey = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim(),
                Options = new TransactionOptionsRequest
                {
                    SubmitForSettlement = !_isManualCapture
                }
            };

            // Add resolved merchant account for multi-currency
            if (!string.IsNullOrEmpty(resolvedMerchantAccountId))
            {
                transactionRequest.MerchantAccountId = resolvedMerchantAccountId;
            }

            saleSent = true;
            var result = await SendSaleAsync(_gateway, transactionRequest);

            if (IsSaleOutcomeUnknown(result))
            {
                return PaymentResult.TransientFailure(UnknownOutcomeMessage);
            }

            if (result.IsSuccess())
            {
                var transaction = result.Target;
                if (!string.IsNullOrWhiteSpace(transaction.CurrencyIsoCode) &&
                    !string.Equals(transaction.CurrencyIsoCode, request.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    var isVoided = await TryVoidMismatchedTransactionAsync(transaction.Id, request.CurrencyCode, transaction.CurrencyIsoCode);
                    return PaymentMismatch.Create(
                        isMoneyTaken: !isVoided,
                        $"Braintree charged in {transaction.CurrencyIsoCode.ToUpperInvariant()} instead of expected {request.CurrencyCode.Trim().ToUpperInvariant()}. {(isVoided ? "Transaction was voided." : "Transaction could not be voided.")}",
                        "currency_mismatch",
                        transaction.Id);
                }

                var isAuthorized = _isManualCapture || transaction.Status == TransactionStatus.AUTHORIZED;
                var (settlementCurrency, settlementAmount, settlementRate) = ExtractBraintreeSettlement(transaction);
                var riskScore = MapBraintreeRiskScore(transaction.RiskData);
                return new PaymentResult
                {
                    Success = true,
                    TransactionId = transaction.Id,
                    Amount = transaction.Amount ?? roundedAmount,
                    Status = isAuthorized ? PaymentResultStatus.Authorized : PaymentResultStatus.Completed,
                    SettlementCurrency = settlementCurrency,
                    SettlementAmount = settlementAmount,
                    SettlementExchangeRate = settlementRate,
                    RiskScore = riskScore,
                    RiskScoreSource = riskScore.HasValue ? "braintree-advanced-fraud" : null
                };
            }

            // Check for specific error types
            if (result.Transaction != null)
            {
                var status = result.Transaction.Status;
                if (status == TransactionStatus.PROCESSOR_DECLINED ||
                    status == TransactionStatus.GATEWAY_REJECTED)
                {
                    return PaymentResult.Declined(
                        $"Payment declined: {result.Transaction.ProcessorResponseText}",
                        result.Transaction.ProcessorResponseCode);
                }
            }

            return PaymentResult.Failed(FormatBraintreeErrors(result.Errors, result.Message));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to charge vaulted Braintree payment method");
            return saleSent && IsSaleOutcomeUnknown(ex)
                ? PaymentResult.TransientFailure(UnknownOutcomeMessage)
                : PaymentResult.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Deletes a vaulted payment method from Braintree.
    /// See: https://developer.paypal.com/braintree/docs/reference/request/payment-method/delete
    /// </remarks>
    public override async Task<bool> DeleteVaultedMethodAsync(
        string providerMethodId,
        string? providerCustomerId = null,
        CancellationToken cancellationToken = default)
    {
        if (_gateway is null)
        {
            return false;
        }

        try
        {
            await _gateway.PaymentMethod.DeleteAsync(providerMethodId);
            return true;
        }
        catch (NotFoundException)
        {
            // Already deleted in Braintree — treat as idempotent success
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to delete Braintree vaulted payment method {Token}", providerMethodId);
            return false;
        }
    }

    /// <summary>
    /// Derives the deterministic Braintree customer identifier for a Merchello customer (max 36 chars).
    /// </summary>
    internal static string GetBraintreeCustomerId(Guid merchelloCustomerId) =>
        $"merch_{merchelloCustomerId:N}"[..32];

    /// <summary>
    /// Gets or creates a Braintree Customer for the given Merchello customer.
    /// </summary>
    private async Task<string> GetOrCreateBraintreeCustomerAsync(
        Guid merchelloCustomerId,
        string email,
        string? name,
        CancellationToken cancellationToken)
    {
        var gateway = _gateway;
        if (gateway is null)
        {
            throw new InvalidOperationException("Braintree is not configured.");
        }

        // Use Merchello customer ID as the Braintree customer ID for easy correlation
        var braintreeCustomerId = GetBraintreeCustomerId(merchelloCustomerId);

        try
        {
            // Try to find existing customer
            var existingCustomer = await gateway.Customer.FindAsync(braintreeCustomerId);
            return existingCustomer.Id;
        }
        catch (NotFoundException)
        {
            string? firstName = null;
            string? lastName = null;
            if (!string.IsNullOrWhiteSpace(name))
            {
                var parts = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                firstName = parts.FirstOrDefault();
                if (parts.Length > 1)
                {
                    lastName = string.Join(' ', parts.Skip(1));
                }
            }

            // Customer doesn't exist, create new one
            var request = new CustomerRequest
            {
                Id = braintreeCustomerId,
                Email = email,
                FirstName = firstName,
                LastName = lastName
            };

            var result = await gateway.Customer.CreateAsync(request);
            if (result.IsSuccess())
            {
                return result.Target.Id;
            }

            // Handle concurrent duplicate-create race where another request created the customer first
            var isDuplicateCustomerId =
                result.Errors?.DeepAll().Any(e => e.Code == ValidationErrorCode.CUSTOMER_ID_IS_IN_USE) == true ||
                result.Message?.Contains("already", StringComparison.OrdinalIgnoreCase) == true;

            if (isDuplicateCustomerId)
            {
                var existingAfterRace = await gateway.Customer.FindAsync(braintreeCustomerId);
                return existingAfterRace.Id;
            }

            throw new InvalidOperationException(
                $"Failed to create Braintree customer: {FormatBraintreeErrors(result.Errors, result.Message)}");
        }
    }

    /// <summary>
    /// Whether a sale request that threw may still have charged the shopper.
    /// </summary>
    private static bool IsSaleOutcomeUnknown(Exception exception) => exception switch
    {
        AuthenticationException or AuthorizationException or NotFoundException or ConfigurationException or
            UpgradeRequiredException or TooManyRequestsException => false,
        // The SDK reports every other HTTP status through Source, e.g. "Unexpected HTTP_RESPONSE BadGateway"
        UnexpectedException => GetUnexpectedStatus(exception) is not (>= 400 and < 500),
        // Never connected, so the request was never sent
        HttpRequestException
        {
            HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError
        } => false,
        _ => true
    };

    private static int? GetUnexpectedStatus(Exception exception) =>
        Enum.TryParse<System.Net.HttpStatusCode>(exception.Source?.Split(' ')[^1], out var status) ? (int)status : null;

    /// <summary>
    /// Whether a sale response leaves the outcome open: a success without a transaction, or an ApiRequestKey that
    /// belongs to an earlier attempt which is still in flight (915233) or was sent with another nonce (915232), or that
    /// Braintree could not look up (915235).
    /// See: https://developer.paypal.com/braintree/graphql/integration_guides/idempotency/
    /// </summary>
    private static bool IsSaleOutcomeUnknown(Result<Transaction> result) =>
        result.IsSuccess()
            ? string.IsNullOrWhiteSpace(result.Target?.Id)
            : result.Errors?.DeepAll().Any(e => (int)e.Code is 915232 or 915233 or 915235) == true;

    private static string FormatBraintreeErrors(ValidationErrors? errors, string? fallbackMessage)
    {
        if (errors?.Count > 0)
        {
            var messages = errors.DeepAll()
                .Select(e => e.Message)
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .ToList();
            if (messages.Count > 0)
            {
                return string.Join("; ", messages);
            }
        }

        return string.IsNullOrWhiteSpace(fallbackMessage)
            ? "Braintree request failed."
            : fallbackMessage;
    }

    private static Dictionary<string, string> ParseCurrencyMerchantAccounts(string? raw)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return map;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(trimmed);
                if (parsed != null)
                {
                    foreach (var kvp in parsed)
                    {
                        if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                        {
                            map[kvp.Key.Trim().ToUpperInvariant()] = kvp.Value.Trim();
                        }
                    }
                    return map;
                }
            }
            catch (JsonException)
            {
                // Fall through to key:value parsing
            }
        }

        foreach (var segment in trimmed.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = segment.Split([':', '='], 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
            {
                map[parts[0].ToUpperInvariant()] = parts[1];
            }
        }

        return map;
    }

    internal string? ResolveMerchantAccountId(string? currencyCode, out string? errorMessage)
    {
        errorMessage = null;
        var normalized = currencyCode?.Trim().ToUpperInvariant();

        if (_merchantAccountIdsByCurrency.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(normalized) &&
                _merchantAccountIdsByCurrency.TryGetValue(normalized, out var mappedAccountId))
            {
                return mappedAccountId;
            }

            // Each account takes one currency, so any account would charge the amount in a currency that nobody checked
            errorMessage = string.IsNullOrWhiteSpace(normalized)
                ? "Braintree can't tell which merchant account to use, because the payment has no currency."
                : $"No Braintree merchant account is configured for currency {normalized}. Configure it under Merchant Account IDs by Currency.";
            return null;
        }

        return _merchantAccountId;
    }

    /// <returns>Whether the money went back to the shopper.</returns>
    private async Task<bool> TryVoidMismatchedTransactionAsync(
        string transactionId,
        string expectedCurrency,
        string actualCurrency)
    {
        logger.LogCritical(
            "Braintree currency mismatch on transaction {TransactionId}: expected {ExpectedCurrency}, charged {ActualCurrency}. Attempting automatic void.",
            transactionId,
            expectedCurrency.Trim().ToUpperInvariant(),
            actualCurrency.Trim().ToUpperInvariant());

        if (_gateway is null || string.IsNullOrWhiteSpace(transactionId))
        {
            return false;
        }

        try
        {
            var voidResult = await _gateway.Transaction.VoidAsync(transactionId);
            if (voidResult.IsSuccess())
            {
                return true;
            }

            logger.LogCritical(
                "Failed to void mismatched-currency Braintree transaction {TransactionId}: {Message}",
                transactionId,
                voidResult.Message);
        }
        catch (Exception ex)
        {
            logger.LogCritical(
                ex,
                "Exception while voiding mismatched-currency Braintree transaction {TransactionId}. Manual void required.",
                transactionId);
        }

        return false;
    }

    private static (string? Currency, decimal? Amount, decimal? ExchangeRate) ExtractBraintreeSettlement(Transaction transaction)
    {
        var details = transaction.DisbursementDetails;
        if (details == null || !details.IsValid())
        {
            return (null, null, null);
        }

        var settlementCurrency = string.IsNullOrWhiteSpace(details.SettlementCurrencyIsoCode)
            ? null
            : details.SettlementCurrencyIsoCode.Trim().ToUpperInvariant();
        var settlementAmount = details.SettlementAmount;
        decimal? settlementRate = decimal.TryParse(
            details.SettlementCurrencyExchangeRate,
            NumberStyles.Number,
            CultureInfo.InvariantCulture,
            out var parsedRate) && parsedRate > 0m
            ? parsedRate
            : null;

        return (settlementCurrency, settlementAmount, settlementRate);
    }

    // =========================================================================
    // ISubscriptionPaymentProvider (Braintree Recurring Billing — Milestone P5.1)
    // =========================================================================

    public SubscriptionProviderCapabilities SubscriptionCapabilities { get; } = new()
    {
        SupportsSubscriptions = true,
        SupportsPause = false,
        SupportsQuantityChange = true,
        SupportsCustomerPortal = false,
        SupportsTrialPeriods = true,
        SupportsCancelAtPeriodEnd = false,
        SupportsSkipNextBilling = false,
        SupportsPaymentMethodChange = true,
        SupportsRenewalShipping = true,
        SupportsSafeCreateRetry = true,
        ReportsRenewalTotal = true
    };

    public async Task<ProviderSubscriptionResult> CreateSubscriptionAsync(
        CreateProviderSubscriptionRequest request,
        CancellationToken ct = default)
    {
        if (_gateway == null) return ProviderSubscriptionResult.Failed("Braintree is not configured.");
        if (string.IsNullOrWhiteSpace(request.ProviderPaymentMethodId))
            return ProviderSubscriptionResult.Failed("Braintree requires a vaulted PaymentMethodToken to create a subscription.");
        if (string.IsNullOrWhiteSpace(request.ProviderPlanId))
            return ProviderSubscriptionResult.Failed("Braintree PlanId (ProductRoot.ExtendedData['Braintree:PlanId']) is required.");

        try
        {
            var resolvedMerchantAccountId = ResolveMerchantAccountId(request.CurrencyCode, out var accountError);
            if (accountError != null)
            {
                return ProviderSubscriptionResult.Failed(accountError);
            }

            var hasDeferredFirstBilling = request.FirstBillingDateUtc.HasValue &&
                                          request.FirstBillingDateUtc.Value > DateTime.UtcNow.AddMinutes(5);
            var subscriptionId = GetBraintreeSubscriptionId(request);
            var btRequest = new global::Braintree.SubscriptionRequest
            {
                Id = subscriptionId,
                PaymentMethodToken = request.ProviderPaymentMethodId,
                PlanId = request.ProviderPlanId,
                Price = RoundSubscriptionPrice(request.RenewalTotal, request.CurrencyCode),
                HasTrialPeriod = !hasDeferredFirstBilling && request.TrialDays is > 0,
                // The price is the whole renewal amount. Add-ons or discounts of the plan would change what the shopper was shown.
                Options = new SubscriptionOptionsRequest { DoNotInheritAddOnsOrDiscounts = true }
            };

            if (hasDeferredFirstBilling)
            {
                btRequest.FirstBillingDate = request.FirstBillingDateUtc!.Value.Date;
            }
            else if (request.TrialDays is > 0)
            {
                btRequest.TrialDuration = request.TrialDays.Value;
                btRequest.TrialDurationUnit = global::Braintree.SubscriptionDurationUnit.DAY;
            }

            if (!string.IsNullOrWhiteSpace(resolvedMerchantAccountId))
            {
                btRequest.MerchantAccountId = resolvedMerchantAccountId;
            }

            Result<global::Braintree.Subscription> res;
            try
            {
                res = await _gateway.Subscription.CreateAsync(btRequest);
            }
            catch (Exception ex) when (IsSaleOutcomeUnknown(ex))
            {
                logger.LogWarning(ex, "Braintree gave no clear answer about subscription {SubscriptionId}.", subscriptionId);
                return await FindCreatedSubscriptionAsync(_gateway, subscriptionId);
            }

            if (res.IsSuccess())
            {
                return res.Target != null
                    ? MapCreatedSubscription(res.Target)
                    : await FindCreatedSubscriptionAsync(_gateway, subscriptionId);
            }

            // Braintree has no idempotency key for subscriptions. Our own ID does the same: the second one is refused.
            return res.Errors?.DeepAll().Any(e => e.Code == ValidationErrorCode.SUBSCRIPTION_ID_IS_IN_USE) == true
                ? await FindCreatedSubscriptionAsync(_gateway, subscriptionId)
                : ProviderSubscriptionResult.Failed(
                    FormatBraintreeErrors(res.Errors, res.Message ?? "Braintree subscription creation failed."));
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Our own ID for the subscription of an order line, so that a retry finds the first one. At most 36 letters, digits,
    /// hyphens and underscores. See https://developer.paypal.com/braintree/docs/reference/request/subscription/create/dotnet
    /// </summary>
    private static string? GetBraintreeSubscriptionId(CreateProviderSubscriptionRequest request) =>
        request.Metadata.TryGetValue("initialLineItemId", out var lineId) && Guid.TryParse(lineId, out var id)
            ? request.Attempt > 1 ? $"m{id:N}-{request.Attempt % 100}" : $"m{id:N}"
            : null;

    private async Task<ProviderSubscriptionResult> FindCreatedSubscriptionAsync(IBraintreeGateway gateway, string? subscriptionId)
    {
        const string unknownMessage =
            "Braintree did not confirm whether the subscription was created. Check the customer's subscriptions in Braintree.";
        if (subscriptionId == null)
        {
            return ProviderSubscriptionResult.Unknown(unknownMessage);
        }

        try
        {
            var subscription = await gateway.Subscription.FindAsync(subscriptionId);
            if (subscription == null)
            {
                return ProviderSubscriptionResult.Unknown(unknownMessage);
            }

            return subscription.Status == global::Braintree.SubscriptionStatus.CANCELED
                ? ProviderSubscriptionResult.Failed("Braintree already has this subscription, but it was cancelled there.")
                : MapCreatedSubscription(subscription);
        }
        catch (Exception ex)
        {
            // Not found is no proof either: the first request may still be on its way
            logger.LogWarning(ex, "Braintree subscription {SubscriptionId} could not be looked up.", subscriptionId);
            return ProviderSubscriptionResult.Unknown(unknownMessage);
        }
    }

    private static ProviderSubscriptionResult MapCreatedSubscription(global::Braintree.Subscription subscription) =>
        ProviderSubscriptionResult.Succeeded(
            providerSubscriptionId: subscription.Id,
            status: MapBraintreeSubscriptionStatus(subscription),
            providerPlanId: subscription.PlanId,
            currentPeriodStartUtc: subscription.BillingPeriodStartDate,
            currentPeriodEndUtc: subscription.BillingPeriodEndDate,
            nextBillingDateUtc: subscription.NextBillingDate,
            trialEndsAtUtc: subscription.HasTrialPeriod == true && subscription.FirstBillingDate > DateTime.UtcNow
                ? subscription.FirstBillingDate
                : null);

    private decimal RoundSubscriptionPrice(decimal amount, string? currencyCode) =>
        currencyService != null && !string.IsNullOrWhiteSpace(currencyCode)
            ? currencyService.Round(amount, currencyCode)
            : Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    public async Task<ProviderSubscriptionResult> UpdateSubscriptionRenewalAmountAsync(
        UpdateProviderSubscriptionAmountRequest request,
        CancellationToken ct = default)
    {
        if (_gateway == null) return ProviderSubscriptionResult.Failed("Braintree is not configured.");

        var price = RoundSubscriptionPrice(request.RenewalTotal, request.CurrencyCode);
        try
        {
            var res = await _gateway.Subscription.UpdateAsync(
                request.ProviderSubscriptionId,
                new global::Braintree.SubscriptionRequest
                {
                    Price = price,
                    // Otherwise a setting in the Braintree Control Panel decides about a charge for the current period
                    Options = new SubscriptionOptionsRequest { ProrateCharges = false }
                });
            return res.IsSuccess()
                ? ProviderSubscriptionResult.Succeeded(request.ProviderSubscriptionId, MapBraintreeSubscriptionStatus(res.Target))
                : ProviderSubscriptionResult.Failed(FormatBraintreeErrors(res.Errors, res.Message ?? "Braintree subscription update failed."));
        }
        catch (Exception ex) when (IsSaleOutcomeUnknown(ex))
        {
            logger.LogWarning(ex, "Braintree gave no clear answer about the new amount of subscription {SubscriptionId}.", request.ProviderSubscriptionId);
            return await ReadNewPriceAsync(
                _gateway, request.ProviderSubscriptionId, price, "Braintree did not confirm the new renewal amount. Please try again.");
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Looks up whether a change without a clear answer was made.
    /// </summary>
    private async Task<ProviderSubscriptionResult> ReadNewPriceAsync(
        IBraintreeGateway gateway,
        string subscriptionId,
        decimal price,
        string unknownMessage)
    {
        try
        {
            var subscription = await gateway.Subscription.FindAsync(subscriptionId);
            if (subscription?.Price == price)
            {
                return ProviderSubscriptionResult.Succeeded(subscriptionId, MapBraintreeSubscriptionStatus(subscription));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Braintree subscription {SubscriptionId} could not be looked up.", subscriptionId);
        }

        return ProviderSubscriptionResult.Unknown(unknownMessage);
    }

    public async Task<ProviderSubscriptionResult> CancelSubscriptionAsync(
        string providerSubscriptionId,
        bool cancelAtPeriodEnd = true,
        string? reason = null,
        CancellationToken ct = default)
    {
        if (_gateway == null) return ProviderSubscriptionResult.Failed("Braintree is not configured.");
        try
        {
            var res = await _gateway.Subscription.CancelAsync(providerSubscriptionId);
            return res.IsSuccess()
                ? ProviderSubscriptionResult.Succeeded(providerSubscriptionId, Merchello.Core.Subscriptions.Models.SubscriptionStatus.Cancelled)
                : ProviderSubscriptionResult.Failed(FormatBraintreeErrors(res.Errors, res.Message ?? "Braintree cancel failed."));
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    public Task<ProviderSubscriptionResult> UpdateSubscriptionQuantityAsync(
        string providerSubscriptionId,
        int quantity,
        CancellationToken ct = default) =>
        UpdateSubscriptionQuantityAsync(providerSubscriptionId, quantity, unitAmount: null, ct);

    public async Task<ProviderSubscriptionResult> UpdateSubscriptionQuantityAsync(
        string providerSubscriptionId,
        int quantity,
        decimal? unitAmount,
        CancellationToken ct = default)
    {
        if (_gateway == null) return ProviderSubscriptionResult.Failed("Braintree is not configured.");
        if (!unitAmount.HasValue || unitAmount.Value <= 0m)
        {
            return ProviderSubscriptionResult.Failed(
                "Braintree subscription quantity updates require a positive unitAmount to compute the updated recurring price.");
        }

        decimal? updatedTotalPrice = null;
        try
        {
            var existing = await _gateway.Subscription.FindAsync(providerSubscriptionId);
            if (existing == null) return ProviderSubscriptionResult.Failed("Braintree subscription not found.");

            var effectiveQty = Math.Max(1, quantity);
            var matchedCurrency = _merchantAccountIdsByCurrency
                .FirstOrDefault(kvp => string.Equals(kvp.Value, existing.MerchantAccountId, StringComparison.OrdinalIgnoreCase))
                .Key
                ?? existing.Transactions?.OrderByDescending(t => t.CreatedAt).FirstOrDefault()?.CurrencyIsoCode
                ?? "USD";
            updatedTotalPrice = currencyService != null
                ? currencyService.Round(unitAmount.Value * effectiveQty, matchedCurrency)
                : Math.Round(unitAmount.Value * effectiveQty, 2, MidpointRounding.AwayFromZero);

            var res = await _gateway.Subscription.UpdateAsync(
                providerSubscriptionId,
                new global::Braintree.SubscriptionRequest
                {
                    Price = updatedTotalPrice,
                    // Otherwise a setting in the Braintree Control Panel decides about a charge for the current period
                    Options = new SubscriptionOptionsRequest { ProrateCharges = false }
                });
            return res.IsSuccess()
                ? ProviderSubscriptionResult.Succeeded(
                    providerSubscriptionId,
                    MapBraintreeSubscriptionStatus(res.Target))
                : ProviderSubscriptionResult.Failed(FormatBraintreeErrors(res.Errors, res.Message ?? "Braintree subscription update failed."));
        }
        catch (Exception ex) when (updatedTotalPrice.HasValue && IsSaleOutcomeUnknown(ex))
        {
            logger.LogWarning(ex, "Braintree gave no clear answer about the new quantity of subscription {SubscriptionId}.", providerSubscriptionId);
            return await ReadNewPriceAsync(
                _gateway, providerSubscriptionId, updatedTotalPrice.Value, "Braintree did not confirm the new quantity. Please try again.");
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    public async Task<ProviderSubscriptionResult> UpdateSubscriptionPaymentMethodAsync(
        string providerSubscriptionId,
        string providerPaymentMethodId,
        CancellationToken ct = default)
    {
        if (_gateway == null) return ProviderSubscriptionResult.Failed("Braintree is not configured.");
        if (string.IsNullOrWhiteSpace(providerPaymentMethodId))
        {
            return ProviderSubscriptionResult.Failed("Provider payment method token is required.");
        }

        try
        {
            var res = await _gateway.Subscription.UpdateAsync(
                providerSubscriptionId,
                new global::Braintree.SubscriptionRequest
                {
                    PaymentMethodToken = providerPaymentMethodId.Trim()
                });
            return res.IsSuccess()
                ? ProviderSubscriptionResult.Succeeded(
                    providerSubscriptionId,
                    MapBraintreeSubscriptionStatus(res.Target))
                : ProviderSubscriptionResult.Failed(FormatBraintreeErrors(res.Errors, res.Message ?? "Braintree payment method update failed."));
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    public async Task<ProviderSubscriptionResult> GetProviderSubscriptionAsync(
        string providerSubscriptionId,
        CancellationToken ct = default)
    {
        if (_gateway == null) return ProviderSubscriptionResult.Failed("Braintree is not configured.");
        if (string.IsNullOrWhiteSpace(providerSubscriptionId))
            return ProviderSubscriptionResult.Failed("Provider subscription ID is required.");

        try
        {
            var subscription = await _gateway.Subscription.FindAsync(providerSubscriptionId);
            if (subscription == null)
            {
                return ProviderSubscriptionResult.Failed("Braintree subscription not found.");
            }

            var trialEndsAt = subscription.HasTrialPeriod == true &&
                              subscription.FirstBillingDate.HasValue &&
                              subscription.FirstBillingDate.Value > DateTime.UtcNow
                ? subscription.FirstBillingDate
                : null;

            return new ProviderSubscriptionResult
            {
                Success = true,
                ProviderSubscriptionId = subscription.Id,
                Status = MapBraintreeSubscriptionStatus(subscription),
                ProviderPlanId = subscription.PlanId,
                CurrentPeriodStartUtc = subscription.BillingPeriodStartDate,
                CurrentPeriodEndUtc = subscription.BillingPeriodEndDate,
                NextBillingDateUtc = subscription.NextBillingDate,
                TrialEndsAtUtc = trialEndsAt,
                RenewalTotal = subscription.Price
            };
        }
        catch (NotFoundException)
        {
            return ProviderSubscriptionResult.Failed("Braintree subscription not found.");
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    internal static Merchello.Core.Subscriptions.Models.SubscriptionStatus MapBraintreeSubscriptionStatus(
        global::Braintree.Subscription? subscription)
    {
        if (subscription == null)
        {
            return Merchello.Core.Subscriptions.Models.SubscriptionStatus.Active;
        }

        var isInActiveTrial = subscription.HasTrialPeriod == true &&
                              (subscription.CurrentBillingCycle is null or 0) &&
                              (!subscription.FirstBillingDate.HasValue || subscription.FirstBillingDate.Value > DateTime.UtcNow);

        return MapBraintreeSubscriptionStatus(subscription.Status, isInActiveTrial);
    }

    internal static Merchello.Core.Subscriptions.Models.SubscriptionStatus MapBraintreeSubscriptionStatus(
        global::Braintree.SubscriptionStatus? status,
        bool isInActiveTrial = false)
    {
        if (status == global::Braintree.SubscriptionStatus.CANCELED)
            return Merchello.Core.Subscriptions.Models.SubscriptionStatus.Cancelled;
        if (status == global::Braintree.SubscriptionStatus.EXPIRED)
            return Merchello.Core.Subscriptions.Models.SubscriptionStatus.Ended;
        if (status == global::Braintree.SubscriptionStatus.PAST_DUE)
            return Merchello.Core.Subscriptions.Models.SubscriptionStatus.PastDue;
        if (status == global::Braintree.SubscriptionStatus.PENDING)
            return Merchello.Core.Subscriptions.Models.SubscriptionStatus.Trialing;
        if (status == global::Braintree.SubscriptionStatus.ACTIVE)
            return isInActiveTrial
                ? Merchello.Core.Subscriptions.Models.SubscriptionStatus.Trialing
                : Merchello.Core.Subscriptions.Models.SubscriptionStatus.Active;
        return Merchello.Core.Subscriptions.Models.SubscriptionStatus.Active;
    }
}
