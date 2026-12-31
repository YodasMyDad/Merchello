using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Microsoft.Extensions.Logging;
using Stripe;
using Stripe.Checkout;
using PaymentLinkService = Stripe.PaymentLinkService;

namespace Merchello.Core.Payments.Providers.Stripe;

/// <summary>
/// Stripe payment provider using Stripe Checkout (redirect flow), Payment Element, Card Elements, and Express Checkout.
/// Supports payments, refunds, partial refunds, authorization/capture, payment links, vaulting, and subscriptions.
/// </summary>
/// <remarks>
/// Configuration required:
/// - secretKey: Stripe Secret Key (sk_test_* or sk_live_*)
/// - publishableKey: Stripe Publishable Key (pk_test_* or pk_live_*)
/// - webhookSecret: Stripe Webhook Signing Secret (whsec_*)
/// - captureMode: Optional capture mode ("automatic" default or "manual")
///
/// Webhook endpoint: /umbraco/merchello/webhooks/payments/stripe
/// Required webhook events: checkout.session.completed, checkout.session.expired,
/// payment_intent.succeeded, payment_intent.amount_capturable_updated,
/// payment_intent.payment_failed, payment_intent.canceled,
/// charge.refunded, refund.created, refund.updated, refund.failed, charge.dispute.created, charge.dispute.closed
/// </remarks>
public partial class StripePaymentProvider(
    ICurrencyService currencyService,
    ILogger<StripePaymentProvider> logger,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, ISubscriptionPaymentProvider, IPaymentSessionVaultUpdateProvider
{
    private const string HttpClientName = "Stripe";
    private const string CaptureModeAutomatic = "automatic";
    private const string CaptureModeManual = "manual";

    /// <summary>Where a payment, refund or subscription at Stripe keeps the idempotency key it was made with.</summary>
    private const string IdempotencyKeyMetadataKey = "merchelloIdempotencyKey";

    private const int MoneyRequestRepeats = 2;
    private const string CheckStripeFirst = "It may have gone through. Check the payment in Stripe before you try again.";

    /// <summary>Stripe keeps a key for at least 24 hours and may keep it longer.</summary>
    private static readonly TimeSpan KeyLookUpWindow = TimeSpan.FromDays(7);

    private static readonly HashSet<string> StripePayByBankSupportedCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "GBP", "EUR"
    };

    private static readonly HashSet<string> SingleUseNonVaultableMethodTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "pay_by_bank", "ideal", "bancontact", "eps", "p24", "blik", "sofort", "giropay", "fpx"
    };

    private volatile StripeConfig? _config;
    private readonly ICurrencyService _currencyService = currencyService;
    private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;

    /// <summary>
    /// Stripe.js SDK URL for frontend integration.
    /// Uses Stripe's named versioning system (Endive matches Stripe.net 53.2.1 / 2026-11-18.endive).
    /// See: https://docs.stripe.com/sdks/stripejs-versioning
    /// </summary>
    private const string StripeJsSdkUrl = "https://js.stripe.com/endive/stripe.js";

    /// <summary>
    /// URL to the Stripe payment adapter script (unified Payment Element).
    /// </summary>
    private const string StripePaymentAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/stripe-payment-adapter.js";

    /// <summary>
    /// URL to the Stripe card elements adapter script (individual card fields).
    /// </summary>
    private const string StripeCardElementsAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/stripe-card-elements-adapter.js";

    /// <summary>
    /// SVG icon for card payments (credit card symbol).
    /// </summary>
    private const string CardIconSvg = """<svg viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg"><rect x="2" y="5" width="20" height="14" rx="2" stroke="currentColor" stroke-width="1.5"/><path d="M2 9h20" stroke="currentColor" stroke-width="1.5"/><rect x="5" y="13" width="5" height="2" rx="0.5" fill="currentColor" opacity="0.5"/></svg>""";

    /// <inheritdoc />
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = "stripe",
        DisplayName = "Stripe",
        Icon = "icon-credit-card",
        IconHtml = ProviderBrandLogoCatalog.Stripe,
        Description = "Accept payments via Stripe. Supports credit cards, Pay by Bank (Open Banking), Apple Pay, Google Pay, Link, and more.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsRefundIdempotency = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = true,
        SupportsVaultedPayments = true,
        RequiresProviderCustomerId = true,
        SetupInstructions = """
            ## Stripe Setup Instructions

            ### 1. Get API Keys

            1. Create a free account at [stripe.com](https://stripe.com)
            2. In the Dashboard, ensure **Test mode** is toggled ON (top right)
            3. Go to **Developers → API keys**
            4. Copy your **Publishable key** (`pk_test_...`) and **Secret key** (`sk_test_...`)

            ### 2. Configure Webhooks

            Webhooks are required to confirm payments after customers complete checkout.

            #### For Production/Staging:

            1. Go to **Developers → Webhooks**
            2. Click **"+ Add endpoint"**
            3. Enter your webhook URL:
               ```
               https://your-site.com/umbraco/merchello/webhooks/payments/stripe
               ```
            4. Select these events:
               - `checkout.session.completed`
               - `checkout.session.async_payment_succeeded`
               - `checkout.session.async_payment_failed`
               - `payment_intent.succeeded`
               - `payment_intent.payment_failed`
               - `charge.refunded`
               - `refund.created`
               - `refund.updated`
               - `refund.failed`
               - `charge.dispute.created`
            5. Click **"Add endpoint"**
            6. Click **"Reveal"** under "Signing secret" and copy the `whsec_...` value

            #### For Local Development:

            Use the Stripe CLI to forward webhooks to localhost:

            **Install Stripe CLI:**
            ```powershell
            # Windows (winget)
            winget install Stripe.StripeCLI

            # Windows (scoop)
            scoop bucket add stripe https://github.com/stripe/scoop-stripe-cli.git
            scoop install stripe

            # macOS
            brew install stripe/stripe-cli/stripe
            ```

            **Forward webhooks:**
            ```bash
            stripe login
            stripe listen --forward-to https://localhost:44391/umbraco/merchello/webhooks/payments/stripe
            ```

            The CLI will display a webhook signing secret (`whsec_...`) - use this in the configuration.

            ### 3. Pay by Bank (Open Banking — UK & EU)

            Stripe Pay by Bank supports `GBP` (United Kingdom) and `EUR` (Ireland, Finland, and eligible EEA markets) for one-off payments with full and partial refunds.

            1. Enable **Pay by Bank** in your Stripe Dashboard under **Settings → Payment methods**
            2. Choose how to present it in Merchello:
               - **Inside Payment Element (`cards-elements`)**: Shown automatically when **Capture Mode** is set to **Automatic** and the customer is not saving a payment method or buying a subscription.
               - **Standalone checkout option (`paybybank`)**: Enable **Pay by Bank** in **Payment Methods** settings. Uses Stripe Checkout (Redirect) and automatically forces immediate capture even if Stripe cards use manual capture.
            3. Ensure `checkout.session.async_payment_succeeded` and `checkout.session.async_payment_failed` are enabled on your Stripe webhook endpoint.

            ### 4. Test Card Numbers

            Use these test cards with any future expiry date and any 3-digit CVC:

            | Card Number | Result |
            |-------------|--------|
            | `4242 4242 4242 4242` | Successful payment |
            | `4000 0000 0000 3220` | 3D Secure required |
            | `4000 0000 0000 9995` | Declined (insufficient funds) |
            | `4000 0000 0000 0002` | Declined (generic) |

            ### 5. Going Live

            1. Complete your Stripe account verification
            2. Toggle off **Test mode** in the Stripe Dashboard
            3. Copy your live API keys (`pk_live_...`, `sk_live_...`)
            4. Create a new webhook endpoint for your production URL
            5. Update the configuration with live keys and webhook secret
            6. Uncheck **Test Mode** in the provider settings
            """
    };

    /// <inheritdoc />
    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "cards",
            DisplayName = "Credit/Debit Card (Redirect)",
            Icon = "icon-credit-card",
            IconHtml = CardIconSvg,
            Description = "You'll be redirected to Stripe to complete your purchase securely.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            DefaultSortOrder = 20,
            MethodType = PaymentMethodTypes.Cards
        },
        new PaymentMethodDefinition
        {
            Alias = "cards-elements",
            DisplayName = "Credit/Debit Card",
            Icon = "icon-credit-card",
            IconHtml = CardIconSvg,
            Description = "Pay securely with your credit or debit card.",
            IntegrationType = PaymentIntegrationType.HostedFields,
            IsExpressCheckout = false,
            DefaultSortOrder = 10,
            MethodType = PaymentMethodTypes.Cards
        },
        new PaymentMethodDefinition
        {
            Alias = "cards-hosted",
            DisplayName = "Credit/Debit Card (Hosted Fields)",
            Icon = "icon-credit-card",
            IconHtml = CardIconSvg,
            Description = "Pay securely with your credit or debit card.",
            IntegrationType = PaymentIntegrationType.HostedFields,
            IsExpressCheckout = false,
            DefaultSortOrder = 15,
            MethodType = PaymentMethodTypes.Cards
        },
        new PaymentMethodDefinition
        {
            Alias = Constants.PaymentProviders.MethodAliases.PayByBank,
            DisplayName = "Pay by Bank",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.PayByBank,
            CheckoutIconHtml = ProviderBrandLogoCatalog.PayByBank,
            Description = "Pay directly and securely from your bank account via Open Banking.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 25,
            MethodType = PaymentMethodTypes.BankTransfer,
            SupportsSubscriptions = false,
            SupportedRegions =
            [
                new PaymentMethodRegion { Code = "GB", Name = "United Kingdom" },
                new PaymentMethodRegion { Code = "IE", Name = "Ireland" },
                new PaymentMethodRegion { Code = "FI", Name = "Finland" },
                new PaymentMethodRegion { Code = "BE", Name = "Belgium" },
                new PaymentMethodRegion { Code = "FR", Name = "France" },
                new PaymentMethodRegion { Code = "DE", Name = "Germany" }
            ]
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
        },
        new PaymentMethodDefinition
        {
            Alias = "link",
            DisplayName = "Link by Stripe",
            Icon = "icon-link",
            IconHtml = ProviderBrandLogoCatalog.LinkByStripe,
            Description = "One-click checkout with saved payment info across Stripe merchants.",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = true,
            DefaultSortOrder = 2,
            MethodType = PaymentMethodTypes.Link
        },
        new PaymentMethodDefinition
        {
            Alias = "amazonpay",
            DisplayName = "Amazon Pay",
            Icon = "icon-amazon",
            IconHtml = ProviderBrandLogoCatalog.AmazonPay,
            Description = "Fast, secure checkout with your Amazon account.",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = true,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 3,
            MethodType = PaymentMethodTypes.AmazonPay
        },
        new PaymentMethodDefinition
        {
            Alias = "paypal",
            DisplayName = "PayPal",
            Icon = "icon-paypal",
            IconHtml = ProviderBrandLogoCatalog.PayPal,
            Description = "Pay securely with your PayPal account.",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = true,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 4,
            MethodType = PaymentMethodTypes.PayPal
        },
        new PaymentMethodDefinition
        {
            Alias = "klarna",
            DisplayName = "Klarna",
            Icon = "icon-klarna",
            IconHtml = ProviderBrandLogoCatalog.Klarna,
            Description = "Buy now, pay later with Klarna.",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = true,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 5,
            MethodType = PaymentMethodTypes.BuyNowPayLater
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
                Key = "secretKey",
                Label = "Secret Key",
                Description = "Your Stripe Secret Key (starts with sk_test_ or sk_live_)",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "sk_test_..."
            },
            new()
            {
                Key = "publishableKey",
                Label = "Publishable Key",
                Description = "Your Stripe Publishable Key (starts with pk_test_ or pk_live_)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "pk_test_..."
            },
            new()
            {
                Key = "webhookSecret",
                Label = "Webhook Signing Secret",
                Description = "Signing secret of your Stripe webhook endpoint (starts with whsec_). For more than one endpoint, or while you replace a secret, enter them all with a comma between them.",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "whsec_..."
            },
            new()
            {
                Key = "captureMode",
                Label = "Capture Mode",
                Description = "Automatic captures funds immediately upon payment. Manual places an authorization hold that must be captured later.",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = CaptureModeAutomatic,
                Options =
                [
                    new SelectOption { Value = CaptureModeAutomatic, Label = "Automatic (Capture immediately)" },
                    new SelectOption { Value = CaptureModeManual, Label = "Manual (Authorize only, capture later)" }
                ]
            }
        ]);
    }

    /// <inheritdoc />
    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        // Call base to set Configuration property
        await base.ConfigureAsync(configuration, cancellationToken);

        var secretKey = configuration?.GetValue("secretKey")?.Trim();
        if (configuration is null || string.IsNullOrWhiteSpace(secretKey))
        {
            _config = null;
            return;
        }

        var publishableKey = configuration.GetValue("publishableKey")?.Trim();
        var rawCaptureMode = configuration.GetValue("captureMode")?.Trim();
        var captureMode = string.Equals(rawCaptureMode, CaptureModeManual, StringComparison.OrdinalIgnoreCase)
            ? CaptureModeManual
            : CaptureModeAutomatic;

        _config = new StripeConfig(
            SecretKey: secretKey,
            FallbackClient: _httpClientFactory is null ? new StripeClient(secretKey) : null,
            PublishableKey: string.IsNullOrWhiteSpace(publishableKey) ? null : publishableKey,
            WebhookSecrets: ReadWebhookSecrets(configuration.GetValue("webhookSecret")),
            CaptureMode: captureMode);
    }

    private StripeClient CreateStripeClient(StripeConfig config)
    {
        if (_httpClientFactory is not null)
        {
            var httpClient = _httpClientFactory.CreateClient(HttpClientName);
            return new StripeClient(
                apiKey: config.SecretKey,
                httpClient: new SystemNetHttpClient(httpClient));
        }

        return config.FallbackClient ?? new StripeClient(config.SecretKey);
    }

    /// <summary>
    /// For requests that move money. Stripe.net repeats a request whose answer got lost, and then only reports what became
    /// of the repeat. <see cref="SendMoneyRequestAsync"/> repeats them instead, and remembers the lost answer.
    /// </summary>
    private StripeClient CreateMoneyClient(StripeConfig config) => new(
        apiKey: config.SecretKey,
        httpClient: new SystemNetHttpClient(_httpClientFactory?.CreateClient(HttpClientName), maxNetworkRetries: 0));

    /// <summary>
    /// Sends a request that moves money. While there is no clear answer it is sent again with the same idempotency key, so
    /// Stripe does the work once. When Stripe then refuses the repeat, that says nothing about the first request, so the
    /// caller still gets the error of the first one.
    /// </summary>
    private async Task<T> SendMoneyRequestAsync<T>(Func<Task<T>> send, CancellationToken cancellationToken)
    {
        Exception? unclear = null;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await send();
            }
            catch (Exception ex) when (attempt < MoneyRequestRepeats && CanRepeat(ex, cancellationToken))
            {
                unclear ??= ex;
                logger.LogWarning(ex, "Stripe gave no clear answer to a payment request. It is sent again with the same key.");
            }
            catch (StripeException ex) when (unclear != null && !IsRefusedByBank(ex))
            {
                logger.LogWarning(ex, "Stripe refused a repeated payment request, so what became of the first one is not known.");
                ExceptionDispatchInfo.Throw(unclear);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500 * (attempt + 1)), cancellationToken);
        }
    }

    /// <summary>
    /// See https://docs.stripe.com/error-low-level for the <c>Stripe-Should-Retry</c> header.
    /// </summary>
    private static bool CanRepeat(Exception ex, CancellationToken cancellationToken) =>
        HasNoClearAnswer(ex, cancellationToken) &&
        (ex is not StripeException stripeException ||
         (!IsKeyReused(stripeException) &&
          !(stripeException.StripeResponse?.Headers.TryGetValues("Stripe-Should-Retry", out var values) == true &&
            values.Contains("false", StringComparer.OrdinalIgnoreCase))));

    private static string SanitizeStripeError(StripeException ex, string fallback = "Payment processing failed.")
        => !string.IsNullOrWhiteSpace(ex.StripeError?.Message)
            ? ex.StripeError.Message
            : fallback;

    private static DateTime NormalizeToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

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
        var config = _config;
        if (config is null)
        {
            return PaymentSessionResult.Failed("Stripe is not configured. Please add your API keys.");
        }

        // Route based on method alias
        return request.MethodAlias switch
        {
            "cards" => await CreateStripeCheckoutSessionAsync(config, request, cancellationToken),
            "paybybank" or "pay_by_bank" => await CreatePayByBankCheckoutSessionAsync(config, request, cancellationToken),
            "cards-elements" => await CreatePaymentIntentSessionAsync(config, request, cancellationToken),
            "cards-hosted" => await CreateCardElementsSessionAsync(config, request, cancellationToken),
            "applepay" or "googlepay" or "link" or "amazonpay" or "paypal" or "klarna" => await CreateExpressCheckoutSessionAsync(config, request, cancellationToken),
            _ => await CreatePaymentIntentSessionAsync(config, request, cancellationToken) // Default to Payment Element
        };
    }

    /// <summary>
    /// Creates a Stripe Checkout session (redirect flow) restricted to Open Banking Pay by Bank (<c>pay_by_bank</c>).
    /// Forces automatic capture and omits <c>setup_future_usage</c>, as Stripe Pay by Bank is single-use and immediate-capture only.
    /// </summary>
    private async Task<PaymentSessionResult> CreatePayByBankCheckoutSessionAsync(
        StripeConfig config,
        PaymentRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed(
                "Stripe Pay by Bank requires a positive payment amount and does not support $0 trial setups or recurring subscriptions.",
                "invalid_amount");
        }

        var normalizedCurrency = request.Currency?.Trim().ToUpperInvariant() ?? string.Empty;
        if (!StripePayByBankSupportedCurrencies.Contains(normalizedCurrency))
        {
            return PaymentSessionResult.Failed(
                $"Stripe Pay by Bank only supports GBP and EUR currencies (received '{request.Currency}').",
                "unsupported_currency");
        }

        try
        {
            var client = CreateStripeClient(config);
            var sessionService = new SessionService(client);

            List<SessionLineItemOptions> lineItems =
            [
                new()
                {
                    PriceData = new SessionLineItemPriceDataOptions
                    {
                        Currency = normalizedCurrency.ToLowerInvariant(),
                        UnitAmount = ConvertToStripeAmount(request.Amount, normalizedCurrency),
                        ProductData = new SessionLineItemPriceDataProductDataOptions
                        {
                            Name = request.Description ?? "Invoice Payment",
                            Description = request.Description is null ? $"Invoice #{request.InvoiceId}" : null
                        }
                    },
                    Quantity = 1
                }
            ];

            var metadata = BuildMetadata(request);
            metadata["paymentMethodType"] = "pay_by_bank";

            // Pay by Bank does not support capture_method=manual or setup_future_usage=off_session.
            var sessionOptions = new SessionCreateOptions
            {
                AllowedPaymentMethodTypes = ["pay_by_bank"],
                LineItems = lineItems,
                Mode = "payment",
                SuccessUrl = BuildCheckoutReturnUrl(request.ReturnUrl, request.InvoiceId),
                CancelUrl = BuildCheckoutReturnUrl(request.CancelUrl, request.InvoiceId),
                Metadata = metadata,
                PaymentIntentData = new SessionPaymentIntentDataOptions
                {
                    Metadata = metadata,
                    CaptureMethod = null
                }
            };

            if (!string.IsNullOrEmpty(request.CustomerEmail))
            {
                sessionOptions.CustomerEmail = request.CustomerEmail;
            }

            var session = await sessionService.CreateAsync(sessionOptions, cancellationToken: cancellationToken);

            return PaymentSessionResult.Redirect(
                redirectUrl: session.Url,
                sessionId: session.Id);
        }
        catch (StripeException ex)
        {
            return PaymentSessionResult.Failed(
                errorMessage: SanitizeStripeError(ex),
                errorCode: ex.StripeError?.Code);
        }
    }

    /// <summary>
    /// Creates a Stripe Checkout session (redirect flow) for the "cards" method.
    /// </summary>
    private async Task<PaymentSessionResult> CreateStripeCheckoutSessionAsync(
        StripeConfig config,
        PaymentRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = CreateStripeClient(config);
            var sessionService = new SessionService(client);

            // Build line items - single line item for the invoice total
            List<SessionLineItemOptions> lineItems =
            [
                new()
                {
                    PriceData = new SessionLineItemPriceDataOptions
                    {
                        Currency = request.Currency.ToLowerInvariant(),
                        UnitAmount = ConvertToStripeAmount(request.Amount, request.Currency),
                        ProductData = new SessionLineItemPriceDataProductDataOptions
                        {
                            Name = request.Description ?? "Invoice Payment",
                            // Shown to the shopper on Stripe's hosted page. The description already names the
                            // invoice number; the raw invoice id is only a fallback (it stays in the metadata).
                            Description = request.Description is null ? $"Invoice #{request.InvoiceId}" : null
                        }
                    },
                    Quantity = 1
                }
            ];

            // Build metadata for webhook correlation
            var metadata = BuildMetadata(request);
            metadata["expressCheckout"] = "true";

            // $0 upfront free trials collect a reusable off-session payment method via Stripe Checkout "setup" mode
            if (request.Amount <= 0m && request.SavePaymentMethod && request.CustomerId.HasValue && request.CustomerId.Value != Guid.Empty)
            {
                var setupCustomerId = await TryGetOrCreateStripeCustomerForPaymentAsync(client, request, cancellationToken);
                var setupOptions = new SessionCreateOptions
                {
                    AllowedPaymentMethodTypes = ["card"],
                    Mode = "setup",
                    Currency = request.Currency.ToLowerInvariant(),
                    Customer = setupCustomerId,
                    SuccessUrl = BuildCheckoutReturnUrl(request.ReturnUrl, request.InvoiceId),
                    CancelUrl = BuildCheckoutReturnUrl(request.CancelUrl, request.InvoiceId),
                    Metadata = metadata,
                    SetupIntentData = new SessionSetupIntentDataOptions
                    {
                        Metadata = metadata
                    }
                };
                if (string.IsNullOrEmpty(setupOptions.Customer) && !string.IsNullOrEmpty(request.CustomerEmail))
                {
                    setupOptions.CustomerEmail = request.CustomerEmail;
                }

                var setupSession = await sessionService.CreateAsync(setupOptions, cancellationToken: cancellationToken);
                return PaymentSessionResult.Redirect(
                    redirectUrl: setupSession.Url,
                    sessionId: setupSession.Id);
            }

            var sessionOptions = new SessionCreateOptions
            {
                AllowedPaymentMethodTypes = ["card"],
                LineItems = lineItems,
                Mode = "payment",
                SuccessUrl = BuildCheckoutReturnUrl(request.ReturnUrl, request.InvoiceId),
                CancelUrl = BuildCheckoutReturnUrl(request.CancelUrl, request.InvoiceId),
                Metadata = metadata,
                PaymentIntentData = new SessionPaymentIntentDataOptions
                {
                    Metadata = metadata,
                    CaptureMethod = config.IsManualCapture ? CaptureModeManual : null
                }
            };

            if (request.SavePaymentMethod && request.CustomerId.HasValue && request.CustomerId.Value != Guid.Empty)
            {
                sessionOptions.PaymentIntentData.SetupFutureUsage = "off_session";
                var stripeCustomerId = await TryGetOrCreateStripeCustomerForPaymentAsync(client, request, cancellationToken);
                if (!string.IsNullOrEmpty(stripeCustomerId))
                {
                    sessionOptions.Customer = stripeCustomerId;
                }
            }

            // Add customer email only when a Stripe Customer ID is not attached (Stripe rejects setting both)
            if (string.IsNullOrEmpty(sessionOptions.Customer) && !string.IsNullOrEmpty(request.CustomerEmail))
            {
                sessionOptions.CustomerEmail = request.CustomerEmail;
            }

            var session = await sessionService.CreateAsync(sessionOptions, cancellationToken: cancellationToken);

            return PaymentSessionResult.Redirect(
                redirectUrl: session.Url,
                sessionId: session.Id);
        }
        catch (StripeException ex)
        {
            return PaymentSessionResult.Failed(
                errorMessage: SanitizeStripeError(ex),
                errorCode: ex.StripeError?.Code);
        }
    }

    /// <summary>
    /// Creates a PaymentIntent for the Payment Element (cards-elements method).
    /// Returns client_secret for frontend confirmation via Stripe.js.
    /// </summary>
    private async Task<PaymentSessionResult> CreatePaymentIntentSessionAsync(
        StripeConfig config,
        PaymentRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = CreateStripeClient(config);
            var paymentIntentService = new PaymentIntentService(client);

            var metadata = BuildMetadata(request);
            metadata["expressCheckout"] = "true";

            // $0 upfront free trial: create an off-session SetupIntent instead of a zero-amount PaymentIntent
            if (request.Amount <= 0m && request.SavePaymentMethod)
            {
                var stripeCustomerId = await TryGetOrCreateStripeCustomerForPaymentAsync(client, request, cancellationToken);
                var setupIntentService = new SetupIntentService(client);
                var setupIntent = await setupIntentService.CreateAsync(
                    new SetupIntentCreateOptions
                    {
                        Customer = stripeCustomerId,
                        Usage = "off_session",
                        AutomaticPaymentMethods = new SetupIntentAutomaticPaymentMethodsOptions
                        {
                            Enabled = true
                        },
                        Metadata = metadata,
                        Description = request.Description ?? $"Invoice #{request.InvoiceId}"
                    },
                    cancellationToken: cancellationToken);

                return PaymentSessionResult.HostedFields(
                    providerAlias: Metadata.Alias,
                    methodAlias: request.MethodAlias ?? "cards-elements",
                    adapterUrl: StripePaymentAdapterUrl,
                    jsSdkUrl: StripeJsSdkUrl,
                    sdkConfig: new Dictionary<string, object>
                    {
                        ["publishableKey"] = config.PublishableKey ?? string.Empty,
                        ["setupIntentId"] = setupIntent.Id,
                        ["isSetupIntent"] = true,
                        ["returnUrl"] = request.ReturnUrl
                    },
                    clientSecret: setupIntent.ClientSecret,
                    sessionId: setupIntent.Id);
            }

            var options = new PaymentIntentCreateOptions
            {
                Amount = ConvertToStripeAmount(request.Amount, request.Currency),
                Currency = request.Currency.ToLowerInvariant(),
                CaptureMethod = config.IsManualCapture ? CaptureModeManual : null,
                AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions
                {
                    Enabled = true
                },
                Metadata = metadata,
                Description = request.Description ?? $"Invoice #{request.InvoiceId}"
            };

            // Add customer email if provided
            if (!string.IsNullOrEmpty(request.CustomerEmail))
            {
                options.ReceiptEmail = request.CustomerEmail;
            }

            // Configure off-session vaulting during PaymentIntent creation so Stripe attaches
            // the PaymentMethod to the Customer and allows future off-session charges.
            if (request.SavePaymentMethod)
            {
                options.SetupFutureUsage = "off_session";
                var stripeCustomerId = await TryGetOrCreateStripeCustomerForPaymentAsync(client, request, cancellationToken);
                if (!string.IsNullOrEmpty(stripeCustomerId))
                {
                    options.Customer = stripeCustomerId;
                }
            }

            var paymentIntent = await paymentIntentService.CreateAsync(options, cancellationToken: cancellationToken);

            // Return HostedFields result with adapter configuration for Stripe Payment Element
            return PaymentSessionResult.HostedFields(
                providerAlias: Metadata.Alias,
                methodAlias: request.MethodAlias ?? "cards-elements",
                adapterUrl: StripePaymentAdapterUrl,
                jsSdkUrl: StripeJsSdkUrl,
                sdkConfig: new Dictionary<string, object>
                {
                    ["publishableKey"] = config.PublishableKey ?? string.Empty,
                    ["paymentIntentId"] = paymentIntent.Id,
                    ["returnUrl"] = request.ReturnUrl
                },
                clientSecret: paymentIntent.ClientSecret,
                sessionId: paymentIntent.Id);
        }
        catch (StripeException ex)
        {
            return PaymentSessionResult.Failed(
                errorMessage: SanitizeStripeError(ex),
                errorCode: ex.StripeError?.Code);
        }
    }

    /// <summary>
    /// Creates a PaymentIntent for individual Card Elements (cards-hosted method).
    /// Returns configuration for the frontend with individual cardNumber, cardExpiry, cardCvc elements.
    /// Equivalent to Braintree's Hosted Fields approach.
    /// </summary>
    private async Task<PaymentSessionResult> CreateCardElementsSessionAsync(
        StripeConfig config,
        PaymentRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = CreateStripeClient(config);
            var paymentIntentService = new PaymentIntentService(client);

            var metadata = BuildMetadata(request);
            metadata["expressCheckout"] = "true";

            // $0 upfront free trial: create an off-session SetupIntent for Card Elements
            if (request.Amount <= 0m && request.SavePaymentMethod)
            {
                var stripeCustomerId = await TryGetOrCreateStripeCustomerForPaymentAsync(client, request, cancellationToken);
                var setupIntentService = new SetupIntentService(client);
                var setupIntent = await setupIntentService.CreateAsync(
                    new SetupIntentCreateOptions
                    {
                        Customer = stripeCustomerId,
                        Usage = "off_session",
                        AllowedPaymentMethodTypes = ["card"],
                        Metadata = metadata,
                        Description = request.Description ?? $"Invoice #{request.InvoiceId}"
                    },
                    cancellationToken: cancellationToken);

                return PaymentSessionResult.HostedFields(
                    providerAlias: Metadata.Alias,
                    methodAlias: "cards-hosted",
                    adapterUrl: StripeCardElementsAdapterUrl,
                    jsSdkUrl: StripeJsSdkUrl,
                    sdkConfig: new Dictionary<string, object>
                    {
                        ["publishableKey"] = config.PublishableKey ?? string.Empty,
                        ["setupIntentId"] = setupIntent.Id,
                        ["isSetupIntent"] = true,
                        ["returnUrl"] = request.ReturnUrl
                    },
                    clientSecret: setupIntent.ClientSecret,
                    sessionId: setupIntent.Id);
            }

            var options = new PaymentIntentCreateOptions
            {
                Amount = ConvertToStripeAmount(request.Amount, request.Currency),
                Currency = request.Currency.ToLowerInvariant(),
                CaptureMethod = config.IsManualCapture ? CaptureModeManual : null,
                AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions
                {
                    Enabled = true,
                    AllowRedirects = "never"
                },
                Metadata = metadata,
                Description = request.Description ?? $"Invoice #{request.InvoiceId}"
            };

            // Add customer email if provided
            if (!string.IsNullOrEmpty(request.CustomerEmail))
            {
                options.ReceiptEmail = request.CustomerEmail;
            }

            // Configure off-session vaulting during PaymentIntent creation so Stripe attaches
            // the PaymentMethod to the Customer and allows future off-session charges.
            if (request.SavePaymentMethod)
            {
                options.SetupFutureUsage = "off_session";
                var stripeCustomerId = await TryGetOrCreateStripeCustomerForPaymentAsync(client, request, cancellationToken);
                if (!string.IsNullOrEmpty(stripeCustomerId))
                {
                    options.Customer = stripeCustomerId;
                }
            }

            var paymentIntent = await paymentIntentService.CreateAsync(options, cancellationToken: cancellationToken);

            // Return HostedFields result with adapter configuration for individual Card Elements
            return PaymentSessionResult.HostedFields(
                providerAlias: Metadata.Alias,
                methodAlias: "cards-hosted",
                adapterUrl: StripeCardElementsAdapterUrl,
                jsSdkUrl: StripeJsSdkUrl,
                sdkConfig: new Dictionary<string, object>
                {
                    ["publishableKey"] = config.PublishableKey ?? string.Empty,
                    ["paymentIntentId"] = paymentIntent.Id,
                    ["returnUrl"] = request.ReturnUrl
                },
                clientSecret: paymentIntent.ClientSecret,
                sessionId: paymentIntent.Id);
        }
        catch (StripeException ex)
        {
            return PaymentSessionResult.Failed(
                errorMessage: SanitizeStripeError(ex),
                errorCode: ex.StripeError?.Code);
        }
    }

    /// <summary>
    /// Creates a PaymentIntent for Express Checkout Element (Apple Pay, Google Pay, Link).
    /// Returns configuration for the frontend Express Checkout Element.
    /// </summary>
    private async Task<PaymentSessionResult> CreateExpressCheckoutSessionAsync(
        StripeConfig config,
        PaymentRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = CreateStripeClient(config);
            var paymentIntentService = new PaymentIntentService(client);

            var metadata = BuildMetadata(request);
            metadata["expressCheckout"] = "true";

            var options = new PaymentIntentCreateOptions
            {
                Amount = ConvertToStripeAmount(request.Amount, request.Currency),
                Currency = request.Currency.ToLowerInvariant(),
                CaptureMethod = config.IsManualCapture ? CaptureModeManual : null,
                AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions
                {
                    Enabled = true
                },
                Metadata = metadata,
                Description = request.Description ?? $"Invoice #{request.InvoiceId}"
            };

            // Add customer email if provided
            if (!string.IsNullOrEmpty(request.CustomerEmail))
            {
                options.ReceiptEmail = request.CustomerEmail;
            }

            var paymentIntent = await paymentIntentService.CreateAsync(options, cancellationToken: cancellationToken);

            // Return Widget result with adapter configuration for Express Checkout Element
            return PaymentSessionResult.Widget(
                providerAlias: Metadata.Alias,
                methodAlias: request.MethodAlias ?? "applepay",
                adapterUrl: StripePaymentAdapterUrl,
                jsSdkUrl: StripeJsSdkUrl,
                sdkConfig: new Dictionary<string, object>
                {
                    ["publishableKey"] = config.PublishableKey ?? string.Empty,
                    ["paymentIntentId"] = paymentIntent.Id,
                    ["amount"] = ConvertToStripeAmount(request.Amount, request.Currency),
                    ["currency"] = request.Currency.ToLowerInvariant(),
                    ["returnUrl"] = request.ReturnUrl,
                    ["methodAlias"] = request.MethodAlias ?? string.Empty
                },
                clientToken: paymentIntent.ClientSecret,
                sessionId: paymentIntent.Id);
        }
        catch (StripeException ex)
        {
            return PaymentSessionResult.Failed(
                errorMessage: SanitizeStripeError(ex),
                errorCode: ex.StripeError?.Code);
        }
    }

    /// <summary>
    /// Builds a return URL for Stripe Checkout sessions with query parameters for payment correlation.
    /// Appends invoiceId, provider alias, and Stripe's {CHECKOUT_SESSION_ID} template variable
    /// which Stripe replaces with the actual session ID on redirect.
    /// </summary>
    private string BuildCheckoutReturnUrl(string url, Guid invoiceId)
    {
        var separator = url.Contains('?') ? "&" : "?";
        return $"{url}{separator}invoiceId={invoiceId}&provider={Uri.EscapeDataString(Metadata.Alias)}&sessionId={{CHECKOUT_SESSION_ID}}";
    }

    private const string KeptForMetadataKey = "merchelloMethodKeptFor";
    private const string KeptForOrder = "order";
    private const string CustomerMetadataKey = "merchelloCustomerId";
    private const string OrderMetadataKey = "merchelloInvoiceId";

    private static bool IsKeptForOrder(Dictionary<string, string>? metadata) =>
        metadata?.GetValueOrDefault(KeptForMetadataKey) == KeptForOrder;

    /// <summary>
    /// The card that Stripe kept with this payment for the renewals of its order. Only the payment knows it: the buyer has
    /// no account here that it could be looked up in.
    /// </summary>
    private static VaultConfirmResult? GetMethodKeptForOrder(PaymentIntent? paymentIntent) =>
        paymentIntent != null &&
        IsKeptForOrder(paymentIntent.Metadata) &&
        !string.IsNullOrWhiteSpace(paymentIntent.PaymentMethodId) &&
        !string.IsNullOrWhiteSpace(paymentIntent.CustomerId)
            ? new VaultConfirmResult
            {
                Success = true,
                ProviderMethodId = paymentIntent.PaymentMethodId,
                ProviderCustomerId = paymentIntent.CustomerId,
                IsForOrderOnly = true
            }
            : null;

    /// <summary>
    /// Builds metadata dictionary for Stripe objects.
    /// </summary>
    private static Dictionary<string, string> BuildMetadata(PaymentRequest request)
    {
        var metadata = new Dictionary<string, string>
        {
            ["invoiceId"] = request.InvoiceId.ToString(),
            ["source"] = "merchello"
        };

        if (!string.IsNullOrEmpty(request.MethodAlias))
        {
            metadata["methodAlias"] = request.MethodAlias;
        }

        // Merge any additional metadata from request
        if (request.Metadata is not null)
        {
            foreach (var kvp in request.Metadata)
            {
                metadata[kvp.Key] = kvp.Value;
            }
        }

        if (request.SavePaymentMethod && OrderPaymentMethod.IsForOrder(request.CustomerId, request.InvoiceId))
        {
            metadata[KeptForMetadataKey] = KeptForOrder;
        }

        return metadata;
    }

    /// <inheritdoc />
    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is null)
        {
            return PaymentResult.Failed("Stripe is not configured.");
        }

        var paymentIntentId = request.PaymentMethodToken ?? request.SessionId;
        if (string.IsNullOrWhiteSpace(paymentIntentId))
        {
            return PaymentResult.Failed("PaymentIntent ID is required.");
        }

        if (paymentIntentId.StartsWith("seti_", StringComparison.Ordinal))
        {
            return await ProcessZeroTrialSetupIntentAsync(config, paymentIntentId, request, cancellationToken);
        }

        if (paymentIntentId.StartsWith("cs_", StringComparison.Ordinal))
        {
            return await ProcessCheckoutSessionReturnAsync(config, paymentIntentId, request, cancellationToken);
        }

        return await ProcessPaymentIntentAsync(config, paymentIntentId, request, cancellationToken);
    }

    private async Task<PaymentResult> ProcessCheckoutSessionReturnAsync(
        StripeConfig config,
        string sessionId,
        ProcessPaymentRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = CreateStripeClient(config);
            var sessionService = new SessionService(client);
            var session = await sessionService.GetAsync(
                sessionId,
                new SessionGetOptions { Expand = ["payment_intent"] },
                cancellationToken: cancellationToken);

            if (request.InvoiceId != Guid.Empty)
            {
                var sessionInvoiceId = session.Metadata?.GetValueOrDefault("invoiceId");
                if (string.IsNullOrWhiteSpace(sessionInvoiceId))
                {
                    logger.LogWarning("Stripe Checkout Session {SessionId} does not say which invoice it is for.", session.Id);
                    return PaymentMismatch.CreateWithoutReference(!IsPaid(session), session.PaymentIntentId ?? session.Id);
                }

                if (!Guid.TryParse(sessionInvoiceId, out var parsedInvoiceId) || parsedInvoiceId != request.InvoiceId)
                {
                    logger.LogWarning(
                        "Stripe Checkout Session {SessionId} invoiceId mismatch. Expected {ExpectedInvoiceId}.",
                        session.Id, request.InvoiceId);
                    return PaymentResult.Failed(
                        "Checkout session does not match this invoice.",
                        "invoice_mismatch");
                }
            }

            if (string.Equals(session.Mode, "setup", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(session.SetupIntentId))
            {
                return await ProcessZeroTrialSetupIntentAsync(config, session.SetupIntentId, request, cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(request.CurrencyCode) &&
                !string.IsNullOrWhiteSpace(session.Currency) &&
                !string.Equals(session.Currency, request.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Stripe Checkout Session {SessionId} currency mismatch. Expected {ExpectedCurrency}, got {ActualCurrency}.",
                    session.Id, request.CurrencyCode, session.Currency);
                return PaymentMismatch.Create(
                    IsPaid(session),
                    "Checkout session currency does not match invoice currency.",
                    "currency_mismatch",
                    session.PaymentIntentId ?? session.Id);
            }

            if (request.Amount.HasValue && session.AmountTotal.HasValue)
            {
                var validationCurrency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
                    ? request.CurrencyCode
                    : session.Currency ?? "USD";
                var expectedMinorUnits = ConvertToStripeAmount(request.Amount.Value, validationCurrency);
                if (session.AmountTotal.Value != expectedMinorUnits)
                {
                    logger.LogWarning(
                        "Stripe Checkout Session {SessionId} amount mismatch. Expected {ExpectedMinorUnits}, got {ActualMinorUnits}.",
                        session.Id, expectedMinorUnits, session.AmountTotal.Value);
                    return PaymentMismatch.Create(
                        IsPaid(session),
                        "Checkout session amount does not match invoice amount.",
                        "amount_mismatch",
                        session.PaymentIntentId ?? session.Id);
                }
            }

            if (string.Equals(session.Status, "expired", StringComparison.OrdinalIgnoreCase))
            {
                return PaymentResult.Cancelled("Stripe checkout session expired.");
            }

            // An open session can still be paid or retried on Stripe's page, whatever the last attempt's outcome was
            if (string.Equals(session.Status, "open", StringComparison.OrdinalIgnoreCase))
            {
                return PaymentResult.Pending(session.PaymentIntentId ?? session.Id, request.Amount ?? 0m);
            }

            if (!string.IsNullOrWhiteSpace(session.PaymentIntentId))
            {
                return await ProcessPaymentIntentAsync(config, session.PaymentIntentId, request, cancellationToken);
            }

            var resolvedAmount = session.AmountTotal.HasValue
                ? ConvertFromStripeAmount(session.AmountTotal.Value, session.Currency)
                : request.Amount ?? 0m;

            if (string.Equals(session.PaymentStatus, "paid", StringComparison.OrdinalIgnoreCase))
            {
                return PaymentResult.Completed(session.Id, resolvedAmount);
            }

            if (string.Equals(session.PaymentStatus, "unpaid", StringComparison.OrdinalIgnoreCase))
            {
                return PaymentResult.Pending(session.Id, resolvedAmount);
            }

            return PaymentResult.Failed($"Unexpected Stripe checkout session status: {session.Status}", session.Status);
        }
        catch (StripeException ex)
        {
            return FromStripeException(ex);
        }
    }

    private static bool IsMoneyTaken(PaymentIntent paymentIntent) =>
        paymentIntent.Status is "succeeded" or "processing" or "requires_capture";

    private static bool IsPaid(Session session) =>
        string.Equals(session.Status, "complete", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(session.PaymentStatus, "paid", StringComparison.OrdinalIgnoreCase);

    private async Task<PaymentResult> ProcessPaymentIntentAsync(
        StripeConfig config,
        string paymentIntentId,
        ProcessPaymentRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = CreateStripeClient(config);
            var paymentIntentService = new PaymentIntentService(client);
            var paymentIntent = await paymentIntentService.GetAsync(
                paymentIntentId,
                new PaymentIntentGetOptions { Expand = ["payment_method", "latest_charge"] },
                cancellationToken: cancellationToken);

            // Validate PaymentIntent invoice correlation, currency, and amount before accepting
            if (request.InvoiceId != Guid.Empty)
            {
                var intentInvoiceId = paymentIntent.Metadata?.GetValueOrDefault("invoiceId");
                if (string.IsNullOrWhiteSpace(intentInvoiceId))
                {
                    logger.LogWarning("Stripe PaymentIntent {PaymentIntentId} does not say which invoice it is for.", paymentIntent.Id);
                    return PaymentMismatch.CreateWithoutReference(!IsMoneyTaken(paymentIntent), paymentIntent.Id);
                }

                if (!Guid.TryParse(intentInvoiceId, out var parsedInvoiceId) || parsedInvoiceId != request.InvoiceId)
                {
                    logger.LogWarning(
                        "Stripe PaymentIntent {PaymentIntentId} invoiceId mismatch. Expected {ExpectedInvoiceId}.",
                        paymentIntent.Id, request.InvoiceId);
                    return PaymentResult.Failed(
                        "PaymentIntent does not match this invoice.",
                        "invoice_mismatch");
                }
            }

            if (!string.IsNullOrWhiteSpace(request.CurrencyCode) &&
                !string.Equals(paymentIntent.Currency, request.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Stripe PaymentIntent {PaymentIntentId} currency mismatch. Expected {ExpectedCurrency}, got {ActualCurrency}.",
                    paymentIntent.Id, request.CurrencyCode, paymentIntent.Currency);
                return PaymentMismatch.Create(
                    IsMoneyTaken(paymentIntent),
                    "PaymentIntent currency does not match invoice currency.",
                    "currency_mismatch",
                    paymentIntent.Id);
            }

            long? expectedMinorUnits = null;
            if (request.Amount.HasValue)
            {
                var validationCurrency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
                    ? request.CurrencyCode
                    : paymentIntent.Currency ?? "USD";
                expectedMinorUnits = ConvertToStripeAmount(request.Amount.Value, validationCurrency);
                if (paymentIntent.Amount != expectedMinorUnits.Value)
                {
                    logger.LogWarning(
                        "Stripe PaymentIntent {PaymentIntentId} amount mismatch. Expected {ExpectedMinorUnits}, got {ActualMinorUnits}.",
                        paymentIntent.Id, expectedMinorUnits.Value, paymentIntent.Amount);
                    return PaymentMismatch.Create(
                        IsMoneyTaken(paymentIntent),
                        "PaymentIntent amount does not match invoice amount.",
                        "amount_mismatch",
                        paymentIntent.Id);
                }
            }

            var status = paymentIntent.Status?.ToLowerInvariant();

            if (status is "requires_payment_method" or "canceled")
            {
                return NotPaid($"Payment failed with status: {paymentIntent.Status}", paymentIntent);
            }

            if (status is "requires_action" or "requires_confirmation")
            {
                return new PaymentResult
                {
                    Success = false,
                    TransactionId = paymentIntent.Id,
                    Status = PaymentResultStatus.RequiresAction,
                    ErrorCode = status,
                    ErrorMessage = status == "requires_action"
                        ? "Payment requires additional customer authentication (3D Secure)."
                        : "Payment has not been confirmed yet."
                };
            }

            if (status == "succeeded" &&
                expectedMinorUnits.HasValue &&
                expectedMinorUnits.Value > 0 &&
                paymentIntent.AmountReceived < expectedMinorUnits.Value)
            {
                logger.LogWarning(
                    "Stripe PaymentIntent {PaymentIntentId} received amount {AmountReceived} is less than expected {ExpectedMinorUnits}.",
                    paymentIntent.Id, paymentIntent.AmountReceived, expectedMinorUnits.Value);
                return PaymentMismatch.Create(
                    isMoneyTaken: true,
                    "PaymentIntent received amount is less than expected invoice amount.",
                    "amount_mismatch",
                    paymentIntent.Id);
            }

            var refunds = await GetRefundsAsync(client, paymentIntent.LatestCharge, cancellationToken);
            if (FindReasonNotToRecord(paymentIntent, paymentIntent.LatestCharge, refunds) is { } notPaid)
            {
                return notPaid;
            }

            // The payment is made. When the card cannot be saved, that is no reason to call the payment failed.
            VaultConfirmResult? vaultDetails = null;
            if (request.SavePaymentMethod && status is "succeeded" or "requires_capture" or "processing")
            {
                try
                {
                    vaultDetails = await SaveCardOfPaymentAsync(client, paymentIntent, request, cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Stripe payment {PaymentIntentId} was made, but its card could not be saved.", paymentIntent.Id);
                }
            }

            vaultDetails ??= GetMethodKeptForOrder(paymentIntent);

            if (status == "succeeded")
            {
                var receivedMinorUnits = paymentIntent.AmountReceived > 0
                    ? paymentIntent.AmountReceived
                    : paymentIntent.Amount;
                var chargeInfo = await TryGetChargeInfoAsync(config, paymentIntent.Id, cancellationToken);
                return new PaymentResult
                {
                    Success = true,
                    TransactionId = paymentIntent.Id,
                    Amount = ConvertFromStripeAmount(receivedMinorUnits, paymentIntent.Currency),
                    Status = PaymentResultStatus.Completed,
                    SettlementCurrency = chargeInfo.SettlementCurrency,
                    SettlementExchangeRate = chargeInfo.SettlementExchangeRate,
                    SettlementAmount = chargeInfo.SettlementAmount,
                    RiskScore = chargeInfo.RiskScore,
                    RiskScoreSource = chargeInfo.RiskScoreSource,
                    Refunds = refunds,
                    VaultedMethodDetails = vaultDetails
                };
            }

            if (status == "requires_capture")
            {
                return new PaymentResult
                {
                    Success = true,
                    TransactionId = paymentIntent.Id,
                    Amount = ConvertFromStripeAmount(paymentIntent.Amount, paymentIntent.Currency),
                    Status = PaymentResultStatus.Authorized,
                    VaultedMethodDetails = vaultDetails
                };
            }

            if (status == "processing")
            {
                return new PaymentResult
                {
                    Success = true,
                    TransactionId = paymentIntent.Id,
                    Amount = ConvertFromStripeAmount(paymentIntent.Amount, paymentIntent.Currency),
                    Status = PaymentResultStatus.Pending,
                    VaultedMethodDetails = vaultDetails
                };
            }

            return PaymentResult.Failed($"Unexpected Stripe payment status: {paymentIntent.Status}", paymentIntent.Status);
        }
        catch (StripeException ex)
        {
            return FromStripeException(ex);
        }
    }

    private async Task<VaultConfirmResult?> SaveCardOfPaymentAsync(
        StripeClient client,
        PaymentIntent paymentIntent,
        ProcessPaymentRequest request,
        CancellationToken cancellationToken)
    {
        VaultConfirmResult? vaultDetails = null;
        if (request.CustomerId.HasValue && !string.IsNullOrWhiteSpace(request.CustomerEmail))
        {
            var paymentMethodService = new PaymentMethodService(client);
            var paymentMethod = paymentIntent.PaymentMethod as PaymentMethod;

            if (paymentMethod is null && !string.IsNullOrEmpty(paymentIntent.PaymentMethodId))
            {
                paymentMethod = await paymentMethodService.GetAsync(
                    paymentIntent.PaymentMethodId,
                    cancellationToken: cancellationToken);
            }

            if (paymentMethod != null &&
                !IsSingleUseNonVaultablePaymentMethod(paymentMethod.Type))
            {
                var stripeCustomerId = !string.IsNullOrEmpty(paymentIntent.CustomerId)
                    ? paymentIntent.CustomerId
                    : await GetOrCreateStripeCustomerAsync(
                        client,
                        request.CustomerId.Value,
                        request.CustomerEmail,
                        request.CustomerName,
                        cancellationToken,
                        OrderPaymentMethod.IsForOrder(request.CustomerId, request.InvoiceId));

                var isAttachedToCustomer = true;

                if (string.IsNullOrEmpty(paymentMethod.CustomerId))
                {
                    try
                    {
                        await paymentMethodService.AttachAsync(
                            paymentMethod.Id,
                            new PaymentMethodAttachOptions { Customer = stripeCustomerId },
                            cancellationToken: cancellationToken);
                    }
                    catch (StripeException ex)
                    {
                        isAttachedToCustomer = false;
                        logger.LogWarning(
                            ex,
                            "Failed to attach Stripe PaymentMethod {PaymentMethodId} to customer {StripeCustomerId}; skipping vault save.",
                            paymentMethod.Id, stripeCustomerId);
                        vaultDetails = VaultConfirmResult.Failed($"Failed to save payment method: {SanitizeStripeError(ex, "Unable to save payment method.")}");
                    }
                }
                else if (!string.Equals(paymentMethod.CustomerId, stripeCustomerId, StringComparison.Ordinal))
                {
                    isAttachedToCustomer = false;
                    logger.LogWarning(
                        "Stripe PaymentMethod {PaymentMethodId} belongs to a different customer than {StripeCustomerId}; skipping vault save.",
                        paymentMethod.Id, stripeCustomerId);
                    vaultDetails = VaultConfirmResult.Failed("Payment method belongs to a different Stripe customer.");
                }

                if (isAttachedToCustomer)
                {
                    var card = paymentMethod.Card;
                    vaultDetails = new VaultConfirmResult
                    {
                        Success = true,
                        ProviderMethodId = paymentMethod.Id,
                        ProviderCustomerId = stripeCustomerId,
                        IsForOrderOnly = IsKeptForOrder(paymentIntent.Metadata) || OrderPaymentMethod.IsForOrder(request.CustomerId, request.InvoiceId),
                        MethodType = card != null ? SavedPaymentMethodType.Card : SavedPaymentMethodType.Other,
                        CardBrand = card?.Brand,
                        Last4 = card?.Last4,
                        ExpiryMonth = (int?)card?.ExpMonth,
                        ExpiryYear = (int?)card?.ExpYear,
                        DisplayLabel = card != null
                            ? $"{FormatCardBrand(card.Brand)} ending in {card.Last4}"
                            : paymentMethod.Type ?? "Saved payment method",
                        ExtendedData = card == null
                            ? null
                            : new Dictionary<string, object>
                            {
                                ["fingerprint"] = card.Fingerprint ?? string.Empty,
                                ["funding"] = card.Funding ?? string.Empty,
                                ["country"] = card.Country ?? string.Empty
                            }
                    };
                }
            }
        }

        return vaultDetails;
    }

    // =====================================================
    // Express Checkout (Apple Pay, Google Pay, Link)
    // =====================================================

    /// <inheritdoc />
    /// <remarks>
    /// Returns Stripe.js SDK configuration for the Express Checkout Element.
    /// The Express Checkout Element supports Apple Pay, Google Pay, and Link inline without redirects.
    /// See: https://docs.stripe.com/elements/express-checkout-element
    /// </remarks>
    public override Task<ExpressCheckoutClientConfig?> GetExpressCheckoutClientConfigAsync(
        string methodAlias,
        decimal amount,
        string currency,
        CancellationToken cancellationToken = default)
    {
        // Express checkout requires configuration
        var config = _config;
        if (config is null || string.IsNullOrEmpty(config.PublishableKey))
        {
            return Task.FromResult<ExpressCheckoutClientConfig?>(null);
        }

        var normalizedAlias = methodAlias.ToLowerInvariant();

        // Redirect-only wallets (Amazon Pay, PayPal, Klarna) are disabled in stripe-express-adapter.ts
        // because no invoice exists until /api/merchello/checkout/express completes after wallet confirmation.
        var isInlineExpressSupported = normalizedAlias is "applepay" or "googlepay" or "link";

        // Map method alias to Stripe payment method type for filtering
        var walletType = normalizedAlias switch
        {
            "applepay" => "applePay",
            "googlepay" => "googlePay",
            "link" => "link",
            "amazonpay" => "amazon_pay",
            "paypal" => "paypal",
            "klarna" => "klarna",
            _ => null
        };

        // Get method type for frontend
        var methodType = normalizedAlias switch
        {
            "applepay" => PaymentMethodTypes.ApplePay,
            "googlepay" => PaymentMethodTypes.GooglePay,
            "link" => PaymentMethodTypes.Link,
            "amazonpay" => PaymentMethodTypes.AmazonPay,
            "paypal" => PaymentMethodTypes.PayPal,
            "klarna" => PaymentMethodTypes.BuyNowPayLater,
            _ => (string?)null
        };

        var clientConfig = new ExpressCheckoutClientConfig
        {
            ProviderAlias = Metadata.Alias,
            MethodAlias = methodAlias,
            MethodType = methodType,
            SdkUrl = StripeJsSdkUrl,
            CustomAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/stripe-express-adapter.js",
            SdkConfig = new Dictionary<string, object>
            {
                ["publishableKey"] = config.PublishableKey,
                ["mode"] = "payment",
                ["captureMethod"] = config.CaptureMode,
                ["amount"] = ConvertToStripeAmount(amount, currency),
                ["currency"] = currency.ToLowerInvariant(),
                // Wallet type to show (or empty to show all available)
                ["walletType"] = walletType ?? string.Empty,
                // Appearance customization (matches checkout MerchelloExpressConfig.buttonHeight = 44 so Stripe + PayPal align cleanly)
                ["buttonHeight"] = 44,
                ["buttonTheme"] = normalizedAlias == "applepay" ? "black" : "default"
            },
            IsAvailable = isInlineExpressSupported,
            UnavailableMessage = isInlineExpressSupported
                ? null
                : "Not supported in Stripe Express Checkout Element (redirect wallets require standard checkout)."
        };

        return Task.FromResult<ExpressCheckoutClientConfig?>(clientConfig);
    }

    /// <inheritdoc />
    /// <remarks>
    /// For Stripe express checkout, the payment is confirmed client-side via stripe.confirmPayment().
    /// This method verifies the PaymentIntent status and returns the result.
    /// The webhook will provide final confirmation for async payment methods.
    /// </remarks>
    public override async Task<ExpressCheckoutResult> ProcessExpressCheckoutAsync(
        ExpressCheckoutRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is null)
        {
            return ExpressCheckoutResult.Failed("Stripe is not configured.");
        }

        try
        {
            var client = CreateStripeClient(config);
            var paymentIntentService = new PaymentIntentService(client);

            // The PaymentIntent ID is passed as the PaymentToken from the frontend
            // after stripe.confirmPayment() completes
            var paymentIntentId = request.PaymentToken;

            // If the token looks like a PaymentIntent ID, retrieve it
            // Otherwise, it might be a payment method token that needs confirmation
            if (paymentIntentId.StartsWith("pi_", StringComparison.Ordinal))
            {
                // The charge says whether the money was given back since
                var paymentIntent = await paymentIntentService.GetAsync(
                    paymentIntentId,
                    new PaymentIntentGetOptions { Expand = ["latest_charge"] },
                    cancellationToken: cancellationToken);

                // Validate currency and amount against the checkout request
                if (!string.IsNullOrWhiteSpace(request.Currency) &&
                    !string.Equals(paymentIntent.Currency, request.Currency, StringComparison.OrdinalIgnoreCase))
                {
                    return ExpressCheckoutResult.Failed(
                        "PaymentIntent currency does not match checkout currency.",
                        errorCode: "currency_mismatch");
                }

                var expectedMinorUnits = ConvertToStripeAmount(request.Amount, request.Currency);
                if (paymentIntent.Amount != expectedMinorUnits)
                {
                    return ExpressCheckoutResult.Failed(
                        "PaymentIntent amount does not match checkout total.",
                        errorCode: "amount_mismatch");
                }

                var expectedInvoiceId = Guid.Empty;
                var hasExpectedInvoiceId =
                    request.ProviderData != null &&
                    request.ProviderData.TryGetValue("invoiceId", out var expectedInvoiceIdStr) &&
                    Guid.TryParse(expectedInvoiceIdStr, out expectedInvoiceId) &&
                    expectedInvoiceId != Guid.Empty;

                // Prevent replaying a PaymentIntent created for a different invoice
                var parsedInvoiceId = Guid.Empty;
                var hasIntentInvoiceId =
                    paymentIntent.Metadata != null &&
                    paymentIntent.Metadata.TryGetValue("invoiceId", out var intentInvoiceId) &&
                    Guid.TryParse(intentInvoiceId, out parsedInvoiceId) &&
                    parsedInvoiceId != Guid.Empty;

                if (hasIntentInvoiceId)
                {
                    if (!hasExpectedInvoiceId || parsedInvoiceId != expectedInvoiceId)
                    {
                        return ExpressCheckoutResult.Failed(
                            "PaymentIntent belongs to a different invoice.",
                            errorCode: "invoice_mismatch");
                    }
                }

                // Prevent replaying an express PaymentIntent minted for a different basket
                if (request.BasketId != Guid.Empty &&
                    paymentIntent.Metadata != null &&
                    paymentIntent.Metadata.TryGetValue("basketId", out var intentBasketId) &&
                    Guid.TryParse(intentBasketId, out var parsedBasketId) &&
                    parsedBasketId != Guid.Empty &&
                    parsedBasketId != request.BasketId)
                {
                    return ExpressCheckoutResult.Failed(
                        "PaymentIntent belongs to a different basket.",
                        errorCode: "basket_mismatch");
                }

                if (paymentIntent.Status is "succeeded" or "requires_capture" or "processing" &&
                    !hasIntentInvoiceId && hasExpectedInvoiceId)
                {
                    // Stamp the newly created invoiceId onto express PaymentIntent metadata so subsequent
                    // webhooks (refunds, disputes, late settlement) correlate cleanly with the invoice.
                    try
                    {
                        await paymentIntentService.UpdateAsync(
                            paymentIntent.Id,
                            new PaymentIntentUpdateOptions
                            {
                                Metadata = new Dictionary<string, string>
                                {
                                    ["invoiceId"] = expectedInvoiceId.ToString()
                                }
                            },
                            cancellationToken: cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (StripeException ex)
                    {
                        logger.LogWarning(
                            ex,
                            "Failed to stamp invoiceId {InvoiceId} onto Stripe Express PaymentIntent {PaymentIntentId}.",
                            expectedInvoiceId, paymentIntent.Id);
                    }
                }

                if (paymentIntent.Status == "succeeded")
                {
                    if (expectedMinorUnits > 0 && paymentIntent.AmountReceived < expectedMinorUnits)
                    {
                        return ExpressCheckoutResult.Failed(
                            "PaymentIntent received amount is less than checkout total.",
                            errorCode: "amount_mismatch");
                    }

                    var receivedMinorUnits = paymentIntent.AmountReceived > 0
                        ? paymentIntent.AmountReceived
                        : paymentIntent.Amount;
                    var chargeInfo = await TryGetChargeInfoAsync(config, paymentIntent.Id, cancellationToken);
                    var current = chargeInfo.PaymentIntent ?? paymentIntent;
                    if (FindReasonNotToRecord(current, current.LatestCharge, refunds: null) is { } notPaid)
                    {
                        return ToExpressFailure(notPaid);
                    }

                    var expressResult = ExpressCheckoutResult.Completed(
                        transactionId: paymentIntent.Id,
                        amount: ConvertFromStripeAmount(receivedMinorUnits, paymentIntent.Currency));
                    expressResult.SettlementCurrency = chargeInfo.SettlementCurrency;
                    expressResult.SettlementExchangeRate = chargeInfo.SettlementExchangeRate;
                    expressResult.SettlementAmount = chargeInfo.SettlementAmount;
                    expressResult.RiskScore = chargeInfo.RiskScore;
                    expressResult.RiskScoreSource = chargeInfo.RiskScoreSource;
                    return expressResult;
                }

                return paymentIntent.Status switch
                {
                    "requires_capture" => new ExpressCheckoutResult
                    {
                        Success = true,
                        Status = PaymentResultStatus.Authorized,
                        TransactionId = paymentIntent.Id,
                        Amount = ConvertFromStripeAmount(paymentIntent.Amount, paymentIntent.Currency)
                    },

                    "processing" => ExpressCheckoutResult.Pending(
                        transactionId: paymentIntent.Id,
                        amount: ConvertFromStripeAmount(paymentIntent.Amount, paymentIntent.Currency)),

                    "requires_action" or "requires_confirmation" => ExpressCheckoutResult.Failed(
                        "Payment requires additional authentication or confirmation.",
                        errorCode: paymentIntent.Status),

                    "requires_payment_method" => ToExpressFailure(NotPaid("Payment method required. Please try again.", paymentIntent)),

                    "canceled" => ToExpressFailure(NotPaid("Payment was canceled.", paymentIntent)),

                    _ => ExpressCheckoutResult.Failed(
                        $"Unexpected payment status: {paymentIntent.Status}",
                        errorCode: paymentIntent.Status)
                };
            }

            // If it's a payment method token (pm_*), we need to confirm the PaymentIntent
            // This shouldn't happen with Express Checkout Element as confirmation happens client-side
            return ExpressCheckoutResult.Failed(
                "Invalid payment token. Expected PaymentIntent ID.",
                errorCode: "invalid_token");
        }
        catch (StripeException ex)
        {
            return IsUnknownOutcome(ex, createsCharge: false)
                ? ExpressCheckoutResult.TransientFailure(SanitizeStripeError(ex), ex.StripeError?.Code)
                : ExpressCheckoutResult.Failed(SanitizeStripeError(ex), ex.StripeError?.Code);
        }
    }

    private static ExpressCheckoutResult ToExpressFailure(PaymentResult notPaid) => new()
    {
        Success = false,
        Status = PaymentResultStatus.Failed,
        ErrorMessage = notPaid.ErrorMessage,
        ErrorCode = notPaid.ErrorCode,
        TransactionId = notPaid.TransactionId,
        IsTransientFailure = notPaid.IsTransientFailure,
        IsDefinitive = notPaid.IsDefinitive
    };

    /// <summary>
    /// Verifies that a Stripe PaymentIntent belongs to a Merchello express checkout session for the specified
    /// basket (and store, when bound) before automatic compensation void/refund may execute. Fails closed.
    /// </summary>
    public async Task<bool> VerifyExpressIntentOwnershipForCompensationAsync(
        string paymentIntentId,
        Guid expectedBasketId,
        Guid? expectedStoreId = null,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is null ||
            string.IsNullOrWhiteSpace(paymentIntentId) ||
            !paymentIntentId.StartsWith("pi_", StringComparison.Ordinal) ||
            expectedBasketId == Guid.Empty)
        {
            return false;
        }

        try
        {
            var paymentIntentService = new PaymentIntentService(CreateStripeClient(config));
            var paymentIntent = await paymentIntentService.GetAsync(
                paymentIntentId,
                cancellationToken: cancellationToken);

            var metadata = paymentIntent?.Metadata;
            if (metadata is null)
            {
                return false;
            }

            if (!metadata.TryGetValue("source", out var source) ||
                !string.Equals(source, "merchello", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!metadata.TryGetValue("expressCheckout", out var expressFlag) ||
                !string.Equals(expressFlag, "true", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!metadata.TryGetValue("basketId", out var basketIdStr) ||
                !Guid.TryParse(basketIdStr, out var intentBasketId) ||
                intentBasketId != expectedBasketId)
            {
                return false;
            }

            if (expectedStoreId is Guid storeId &&
                storeId != Guid.Empty &&
                metadata.TryGetValue("storeId", out var storeIdStr) &&
                Guid.TryParse(storeIdStr, out var intentStoreId) &&
                intentStoreId != Guid.Empty &&
                intentStoreId != storeId)
            {
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to verify Stripe Express PaymentIntent {PaymentIntentId} ownership for compensation; failing closed.",
                paymentIntentId);
            return false;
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
        var config = _config;
        if (config is null)
        {
            return PaymentCaptureResult.Failure("Stripe is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentCaptureResult.Failure("Transaction ID is required for capture.");
        }

        if (amount is <= 0m)
        {
            return PaymentCaptureResult.Failure("Capture amount must be greater than zero.");
        }

        var paymentIntentService = new PaymentIntentService(CreateStripeClient(config));
        try
        {
            var captureOptions = new PaymentIntentCaptureOptions();

            // If partial capture amount specified, convert to Stripe amount
            if (amount.HasValue)
            {
                var effectiveCurrency = currencyCode;
                if (string.IsNullOrWhiteSpace(effectiveCurrency))
                {
                    var paymentIntent = await paymentIntentService.GetAsync(transactionId, cancellationToken: cancellationToken);
                    effectiveCurrency = paymentIntent.Currency;
                }

                captureOptions.AmountToCapture = ConvertToStripeAmount(amount.Value, effectiveCurrency ?? "USD");
            }

            var idempotencyKey = request.IdempotencyKey ?? (captureOptions.AmountToCapture.HasValue
                ? $"capture-{transactionId}-{captureOptions.AmountToCapture.Value.ToString(CultureInfo.InvariantCulture)}"
                : $"capture-{transactionId}-full");
            var requestOptions = new RequestOptions { IdempotencyKey = idempotencyKey };

            var captures = new PaymentIntentService(CreateMoneyClient(config));
            var capturedIntent = await SendMoneyRequestAsync(
                () => captures.CaptureAsync(transactionId, captureOptions, requestOptions, cancellationToken),
                cancellationToken);

            if (!string.Equals(capturedIntent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
            {
                var message = $"Stripe capture did not succeed. Status: {capturedIntent.Status}";
                return capturedIntent.Status is "requires_capture" or "canceled"
                    ? PaymentCaptureResult.Failure(message, capturedIntent.Status)
                    : CaptureFailure.Unclear(message);
            }

            var capturedMinorUnits = capturedIntent.AmountReceived > 0
                ? capturedIntent.AmountReceived
                : capturedIntent.Amount;

            return PaymentCaptureResult.Successful(
                transactionId: capturedIntent.Id,
                amount: ConvertFromStripeAmount(capturedMinorUnits, capturedIntent.Currency));
        }
        catch (Exception ex) when (HasNoClearCaptureAnswer(ex, cancellationToken))
        {
            var payment = await LookUpAsync(() => paymentIntentService.GetAsync(transactionId, cancellationToken: cancellationToken));
            return payment?.Status == "succeeded"
                ? PaymentCaptureResult.Successful(payment.Id, ConvertFromStripeAmount(payment.AmountReceived, payment.Currency))
                : PaymentCaptureResult.Failure($"Stripe gave no clear answer to this capture. {CheckStripeFirst}", PaymentCaptureErrorCodes.OutcomeUnknown);
        }
        catch (StripeException ex)
        {
            return PaymentCaptureResult.Failure(
                errorMessage: SanitizeStripeError(ex, "Payment capture failed."),
                errorCode: ex.StripeError?.Code);
        }
    }

    /// <inheritdoc />
    public override async Task<PaymentVoidResult> VoidPaymentAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is null)
        {
            return PaymentVoidResult.Failure("Stripe is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentVoidResult.Failure("Transaction ID is required to void authorization.");
        }

        var paymentIntentService = new PaymentIntentService(CreateStripeClient(config));
        try
        {
            var cancelled = await paymentIntentService.CancelAsync(
                transactionId,
                cancellationToken: cancellationToken);

            return PaymentVoidResult.Successful(cancelled.Id);
        }
        catch (Exception ex) when (ex is StripeException || HasNoClearAnswer(ex, cancellationToken))
        {
            // The answer to the first request may have been lost, and this is only about its repeat
            var stripeException = ex as StripeException;
            var payment = await LookUpAsync<PaymentIntent>(async () => await paymentIntentService.GetAsync(transactionId, cancellationToken: cancellationToken));
            if (payment?.Status == "canceled")
            {
                return PaymentVoidResult.Successful(payment.Id);
            }

            if (HasNoClearAnswer(ex, cancellationToken) || (payment == null && stripeException?.HttpStatusCode != HttpStatusCode.NotFound))
            {
                logger.LogWarning(ex, "Stripe gave no clear answer when voiding {TransactionId}.", transactionId);
                return PaymentVoidResult.Failure($"Stripe gave no clear answer to this void. {CheckStripeFirst}", stripeException?.StripeError?.Code);
            }

            return PaymentVoidResult.Failure(
                errorMessage: SanitizeStripeError(stripeException!, "Payment void failed."),
                errorCode: stripeException!.StripeError?.Code);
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
        if (config is null)
        {
            return RefundResult.Refused("Stripe is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Refused("Transaction ID is required for refund.");
        }

        if (request.Amount is <= 0m)
        {
            return RefundResult.Refused("Refund amount must be greater than zero.");
        }

        var client = CreateStripeClient(config);
        var refundService = new RefundService(client);
        var effectiveTransactionId = request.TransactionId.Trim();
        var idempotencyKey = GetKeyOrNew(request.IdempotencyKey);
        try
        {
            // Backward-compatible fallback for historical subscription renewals whose Payment.TransactionId
            // was stored as the Stripe invoice ID (in_*) instead of the underlying PaymentIntent (pi_*) or Charge (ch_*).
            if (effectiveTransactionId.StartsWith("in_", StringComparison.Ordinal))
            {
                var resolvedTarget = await ResolveRefundTargetFromInvoiceIdAsync(
                    client,
                    effectiveTransactionId,
                    cancellationToken);
                if (string.IsNullOrWhiteSpace(resolvedTarget))
                {
                    return RefundResult.Refused(
                        $"Unable to resolve a refundable PaymentIntent or Charge for Stripe invoice '{effectiveTransactionId}'.");
                }

                effectiveTransactionId = resolvedTarget;
            }

            var isChargeId = effectiveTransactionId.StartsWith("ch_", StringComparison.Ordinal);

            var refundOptions = new RefundCreateOptions
            {
                Charge = isChargeId ? effectiveTransactionId : null,
                PaymentIntent = isChargeId ? null : effectiveTransactionId,
                Reason = MapRefundReason(request.Reason)
            };

            // If amount specified, it's a partial refund
            if (request.Amount.HasValue)
            {
                var effectiveCurrency = request.CurrencyCode;
                if (string.IsNullOrWhiteSpace(effectiveCurrency))
                {
                    if (isChargeId)
                    {
                        var chargeService = new ChargeService(client);
                        var charge = await chargeService.GetAsync(effectiveTransactionId, cancellationToken: cancellationToken);
                        effectiveCurrency = charge.Currency;
                    }
                    else
                    {
                        var paymentIntentService = new PaymentIntentService(client);
                        var paymentIntent = await paymentIntentService.GetAsync(
                            effectiveTransactionId,
                            cancellationToken: cancellationToken);
                        effectiveCurrency = paymentIntent.Currency;
                    }
                }

                refundOptions.Amount = ConvertToStripeAmount(request.Amount.Value, effectiveCurrency ?? "USD");
            }

            // Add metadata
            if (request.Metadata is not null)
            {
                refundOptions.Metadata = request.Metadata;
            }

            refundOptions.Metadata = new Dictionary<string, string>(refundOptions.Metadata ?? []);
            var refunds = new RefundService(CreateMoneyClient(config));
            return ToRefundResult(await CreateWithKeyAsync(
                refundOptions.Metadata,
                idempotencyKey,
                requestOptions => refunds.CreateAsync(refundOptions, requestOptions, cancellationToken),
                cancellationToken));
        }
        catch (Exception ex) when (HasNoClearAnswer(ex, cancellationToken))
        {
            var refund = await FindRefundByKeyAsync(refundService, effectiveTransactionId, idempotencyKey, cancellationToken);
            return refund != null
                ? ToRefundResult(refund)
                : RefundResult.Failure($"Stripe gave no clear answer to this refund. {CheckStripeFirst}", (ex as StripeException)?.StripeError?.Code);
        }
        catch (StripeException ex)
        {
            return RefundResult.Refused(
                errorMessage: SanitizeStripeError(ex, "Refund processing failed."),
                errorCode: ex.StripeError?.Code);
        }
    }

    private RefundResult ToRefundResult(Refund refund)
    {
        if (string.Equals(refund.Status, "failed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(refund.Status, "canceled", StringComparison.OrdinalIgnoreCase))
        {
            var failureMessage = !string.IsNullOrWhiteSpace(refund.FailureReason)
                ? $"Stripe refund {refund.Status}: {refund.FailureReason}"
                : $"Stripe refund {refund.Status}.";
            return RefundResult.Refused(
                errorMessage: failureMessage,
                errorCode: refund.FailureReason ?? refund.Status);
        }

        return RefundResult.Successful(
            refundTransactionId: refund.Id,
            amount: ConvertFromStripeAmount(refund.Amount, refund.Currency));
    }

    private async Task<Refund?> FindRefundByKeyAsync(
        RefundService refunds,
        string transactionId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var isCharge = transactionId.StartsWith("ch_", StringComparison.Ordinal);
        return await LookUpAsync(async () => await refunds
            .ListAutoPagingAsync(
                new RefundListOptions
                {
                    Charge = isCharge ? transactionId : null,
                    PaymentIntent = isCharge ? null : transactionId,
                    Limit = 100
                },
                cancellationToken: cancellationToken)
            .FirstOrDefaultAsync(r => HasIdempotencyKey(r.Metadata, idempotencyKey), cancellationToken));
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
        if (_config is not { WebhookSecrets: { Count: > 0 } webhookSecrets })
        {
            logger.LogWarning("Stripe webhook validation failed: webhook secret is not configured");
            return Task.FromResult(false);
        }

        try
        {
            // Get the Stripe-Signature header
            if (!headers.TryGetValue("Stripe-Signature", out var signature) &&
                !headers.TryGetValue("stripe-signature", out signature))
            {
                logger.LogWarning("Stripe webhook validation failed: Stripe-Signature header not found. Headers: {Headers}",
                    string.Join(", ", headers.Keys));
                return Task.FromResult(false);
            }

            // Validate the signature - this throws if invalid
            ReadSignedEvent(payload, signature, webhookSecrets);
            return Task.FromResult(true);
        }
        catch (StripeException ex)
        {
            logger.LogWarning(ex, "Stripe webhook signature validation failed: {Message}", ex.Message);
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

        var config = _config;
        if (config is not { WebhookSecrets.Count: > 0 })
        {
            return WebhookProcessingResult.Failure("Webhook secret not configured.");
        }

        try
        {
            // Get signature header
            if (!headers.TryGetValue("Stripe-Signature", out var signature) &&
                !headers.TryGetValue("stripe-signature", out signature))
            {
                return WebhookProcessingResult.Failure("Missing Stripe-Signature header.");
            }

            // Parse and validate the event
            var stripeEvent = ReadSignedEvent(payload, signature, config.WebhookSecrets);

            return await ProcessStripeEventAsync(config, stripeEvent, cancellationToken);
        }
        catch (StripeException ex)
        {
            logger.LogWarning(ex, "Stripe webhook processing failed: {Message}", ex.Message);
            return WebhookProcessingResult.Failure($"Stripe error: {SanitizeStripeError(ex, "Webhook signature validation failed.")}");
        }
    }

    /// <summary>
    /// Process a test webhook payload (without signature validation).
    /// Parses the JSON payload directly.
    /// </summary>
    private WebhookProcessingResult ProcessTestWebhook(string payload)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(payload);
            var root = doc.RootElement;

            // Extract event type
            var eventType = root.GetProperty("type").GetString();
            if (string.IsNullOrEmpty(eventType))
            {
                return WebhookProcessingResult.Failure("Could not parse event type from test payload.");
            }

            // Extract event ID, transaction/payment intent ID, invoiceId, and amount if present
            string? eventId = root.TryGetProperty("id", out var eventIdProp) ? eventIdProp.GetString() : null;
            string? transactionId = null;
            string? disputeId = null;
            string? originalTransactionId = null;
            string? currencyCode = null;
            string? disputeStatus = null;
            string? disputeReason = null;
            Guid? invoiceId = null;
            decimal? amount = null;

            if (root.TryGetProperty("data", out var data) &&
                data.TryGetProperty("object", out var obj))
            {
                if (obj.TryGetProperty("id", out var rawIdProp) && rawIdProp.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    disputeId = rawIdProp.GetString();
                }

                if (obj.TryGetProperty("payment_intent", out var piProp) && piProp.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    transactionId = piProp.GetString();
                    originalTransactionId = transactionId;
                }
                else if (obj.TryGetProperty("charge", out var chargeProp) && chargeProp.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    originalTransactionId = chargeProp.GetString();
                    transactionId = disputeId ?? originalTransactionId;
                }
                else if (disputeId != null)
                {
                    transactionId = disputeId;
                }

                string? currency = obj.TryGetProperty("currency", out var currProp) ? currProp.GetString() : "usd";
                currencyCode = string.IsNullOrWhiteSpace(currency) ? null : currency.Trim().ToUpperInvariant();
                if (obj.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    disputeStatus = statusProp.GetString();
                }

                if (obj.TryGetProperty("reason", out var reasonProp) && reasonProp.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    disputeReason = reasonProp.GetString();
                }

                if (obj.TryGetProperty("amount_total", out var amountTotalProp) && amountTotalProp.TryGetInt64(out var totalMinor))
                {
                    amount = ConvertFromStripeAmount(totalMinor, currency);
                }
                else if (obj.TryGetProperty("amount", out var amountProp) && amountProp.TryGetInt64(out var amountMinor))
                {
                    amount = ConvertFromStripeAmount(amountMinor, currency);
                }

                if (obj.TryGetProperty("metadata", out var metadataProp) &&
                    metadataProp.TryGetProperty("invoiceId", out var invoiceIdProp) &&
                    Guid.TryParse(invoiceIdProp.GetString(), out var parsedInvoiceId))
                {
                    invoiceId = parsedInvoiceId;
                }
            }

            transactionId ??= $"test_{DateTime.UtcNow:yyyyMMddHHmmss}";

            // Map Stripe event type to Merchello event type
            var merchelloEventType = eventType switch
            {
                "checkout.session.completed" or "checkout.session.async_payment_succeeded" or "payment_intent.succeeded" or "payment_intent.amount_capturable_updated" => WebhookEventType.PaymentCompleted,
                "checkout.session.async_payment_failed" or "payment_intent.payment_failed" => WebhookEventType.PaymentFailed,
                "payment_intent.canceled" or "checkout.session.expired" => WebhookEventType.PaymentCancelled,
                "charge.refunded" or "refund.created" or "refund.updated" => WebhookEventType.RefundCompleted,
                "refund.failed" => WebhookEventType.RefundFailed,
                "charge.dispute.created" => WebhookEventType.DisputeOpened,
                "charge.dispute.closed" => WebhookEventType.DisputeResolved,
                "invoice.paid" => WebhookEventType.SubscriptionRenewed,
                "invoice.payment_failed" => WebhookEventType.SubscriptionPaymentFailed,
                "customer.subscription.deleted" => WebhookEventType.SubscriptionCancelled,
                "customer.subscription.paused" => WebhookEventType.SubscriptionPaused,
                "customer.subscription.resumed" => WebhookEventType.SubscriptionResumed,
                "customer.subscription.trial_will_end" => WebhookEventType.SubscriptionTrialEnding,
                "customer.subscription.updated" => WebhookEventType.SubscriptionResumed,
                _ => WebhookEventType.Unknown
            };

            var isAuthorizedOnly = string.Equals(eventType, "payment_intent.amount_capturable_updated", StringComparison.OrdinalIgnoreCase);

            SubscriptionWebhookData? subData = null;
            if (merchelloEventType is WebhookEventType.SubscriptionRenewed or WebhookEventType.SubscriptionPaymentFailed or
                WebhookEventType.SubscriptionCancelled or WebhookEventType.SubscriptionPaused or WebhookEventType.SubscriptionResumed or
                WebhookEventType.SubscriptionTrialEnding &&
                root.TryGetProperty("data", out var subDataWrap) &&
                subDataWrap.TryGetProperty("object", out var subObj))
            {
                var subId = subObj.TryGetProperty("subscription", out var sProp) && sProp.ValueKind == System.Text.Json.JsonValueKind.String
                    ? sProp.GetString()
                    : (subObj.TryGetProperty("id", out var sidProp) ? sidProp.GetString() : null);
                var invId = eventType.StartsWith("invoice.", StringComparison.OrdinalIgnoreCase) &&
                            subObj.TryGetProperty("id", out var invIdProp)
                    ? invIdProp.GetString()
                    : null;
                var curr = subObj.TryGetProperty("currency", out var currEl) ? currEl.GetString() : null;
                decimal? paidAmt = amount;
                if (!paidAmt.HasValue && subObj.TryGetProperty("amount_paid", out var apEl) && apEl.TryGetInt64(out var apMinor))
                {
                    paidAmt = ConvertFromStripeAmount(apMinor, curr ?? "usd");
                }

                if (!string.IsNullOrWhiteSpace(subId))
                {
                    bool? cancelAtPeriodEnd = subObj.TryGetProperty("cancel_at_period_end", out var capeEl) &&
                                              capeEl.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
                        ? capeEl.GetBoolean()
                        : null;
                    DateTime? trialEndsAt = subObj.TryGetProperty("trial_end", out var trialEndEl) &&
                                            trialEndEl.TryGetInt64(out var trialUnix) && trialUnix > 0
                        ? DateTimeOffset.FromUnixTimeSeconds(trialUnix).UtcDateTime
                        : null;
                    subData = new SubscriptionWebhookData
                    {
                        ProviderSubscriptionId = subId,
                        ProviderInvoiceId = invId,
                        Amount = paidAmt,
                        CurrencyCode = curr?.ToUpperInvariant(),
                        CancelAtPeriodEnd = cancelAtPeriodEnd,
                        TrialEndsAtUtc = trialEndsAt
                    };
                }
            }

            if (merchelloEventType is WebhookEventType.DisputeOpened or WebhookEventType.DisputeResolved)
            {
                string? disputeOutcome = null;
                if (merchelloEventType == WebhookEventType.DisputeResolved)
                {
                    disputeOutcome = disputeStatus?.Trim().ToLowerInvariant() switch
                    {
                        "won" or "warning_closed" => "won",
                        "lost" => "lost",
                        null or "" => "lost",
                        var other => other
                    };
                }

                return WebhookProcessingResult.Successful(
                    eventType: merchelloEventType,
                    transactionId: disputeId ?? transactionId,
                    invoiceId: invoiceId,
                    amount: amount,
                    eventId: eventId,
                    currencyCode: currencyCode,
                    originalTransactionId: originalTransactionId ?? transactionId,
                    reason: disputeReason,
                    disputeOutcome: disputeOutcome);
            }

            return WebhookProcessingResult.Successful(
                eventType: merchelloEventType,
                transactionId: transactionId,
                subscriptionData: subData,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                isAuthorizedOnly: isAuthorizedOnly);
        }
        catch (Exception ex)
        {
            return WebhookProcessingResult.Failure($"Failed to parse test webhook: {ex.Message}");
        }
    }

    /// <summary>
    /// Process a validated Stripe event.
    /// </summary>
    private async Task<WebhookProcessingResult> ProcessStripeEventAsync(
        StripeConfig config,
        Event stripeEvent,
        CancellationToken cancellationToken)
    {
        switch (stripeEvent.Type)
        {
            case "checkout.session.completed":
            case "checkout.session.async_payment_succeeded":
                return await HandleCheckoutSessionCompletedAsync(config, stripeEvent, cancellationToken);

            case "checkout.session.async_payment_failed":
                return HandleCheckoutSessionAsyncPaymentFailed(stripeEvent);

            case "checkout.session.expired":
                return HandleCheckoutSessionExpired(stripeEvent);

            case "setup_intent.succeeded":
                return await HandleSetupIntentSucceededAsync(config, stripeEvent, cancellationToken);

            case "payment_intent.succeeded":
                return WithIdempotencyKey(await HandlePaymentIntentSucceededAsync(config, stripeEvent, cancellationToken), stripeEvent);

            case "payment_intent.amount_capturable_updated":
                return WithIdempotencyKey(HandlePaymentIntentAmountCapturableUpdated(stripeEvent), stripeEvent);

            case "payment_intent.payment_failed":
                return WithIdempotencyKey(HandlePaymentIntentFailed(stripeEvent), stripeEvent);

            case "payment_intent.canceled":
                return WithIdempotencyKey(HandlePaymentIntentCanceled(stripeEvent), stripeEvent);

            case "charge.refunded":
                return await HandleChargeRefundedAsync(config, stripeEvent, cancellationToken);

            case "refund.created":
            case "refund.updated":
            case "refund.failed":
                return HandleRefundEvent(stripeEvent);

            case "charge.dispute.created":
                return HandleDisputeCreated(stripeEvent);

            case "charge.dispute.closed":
                return HandleDisputeClosed(stripeEvent);

            case "invoice.paid":
                return await HandleStripeSubscriptionInvoiceEventAsync(config, stripeEvent, isFailed: false, cancellationToken);

            case "invoice.payment_failed":
                return await HandleStripeSubscriptionInvoiceEventAsync(config, stripeEvent, isFailed: true, cancellationToken);

            case "customer.subscription.deleted":
                return HandleStripeSubscriptionLifecycleEvent(stripeEvent, WebhookEventType.SubscriptionCancelled);

            case "customer.subscription.paused":
                return HandleStripeSubscriptionLifecycleEvent(stripeEvent, WebhookEventType.SubscriptionPaused);

            case "customer.subscription.resumed":
                return HandleStripeSubscriptionLifecycleEvent(stripeEvent, WebhookEventType.SubscriptionResumed);

            case "customer.subscription.trial_will_end":
                return HandleStripeSubscriptionLifecycleEvent(stripeEvent, WebhookEventType.SubscriptionTrialEnding);

            case "customer.subscription.updated":
                return HandleStripeSubscriptionUpdatedEvent(stripeEvent);

            default:
                // Acknowledge but don't process unknown events
                return WebhookProcessingResult.Successful(
                    WebhookEventType.Unknown,
                    transactionId: stripeEvent.Id,
                    eventId: stripeEvent.Id);
        }
    }

    private async Task<WebhookProcessingResult> HandleStripeSubscriptionInvoiceEventAsync(
        StripeConfig config,
        Event stripeEvent,
        bool isFailed,
        CancellationToken cancellationToken)
    {
        if (stripeEvent.Data.Object is not global::Stripe.Invoice stripeInvoice)
        {
            return WebhookProcessingResult.Successful(WebhookEventType.Unknown, transactionId: stripeEvent.Id, eventId: stripeEvent.Id);
        }

        var subId = stripeInvoice.Parent?.SubscriptionDetails?.SubscriptionId;
        if (string.IsNullOrWhiteSpace(subId))
        {
            return WebhookProcessingResult.Successful(WebhookEventType.Unknown, transactionId: stripeInvoice.Id ?? stripeEvent.Id, eventId: stripeEvent.Id);
        }

        // Ignore initial subscription creation invoice ($0 trial or Day-1 anchor invoice) to prevent duplicate Day-1 renewals and premature trial termination
        if (!isFailed && string.Equals(stripeInvoice.BillingReason, "subscription_create", StringComparison.OrdinalIgnoreCase))
        {
            return WebhookProcessingResult.Successful(WebhookEventType.Unknown, transactionId: stripeInvoice.Id ?? stripeEvent.Id, eventId: stripeEvent.Id);
        }

        var currency = stripeInvoice.Currency?.ToUpperInvariant();
        var minorAmount = isFailed ? stripeInvoice.AmountDue : stripeInvoice.AmountPaid;
        var majorAmount = ConvertFromStripeAmount(minorAmount, currency ?? "usd");
        var lines = stripeInvoice.Lines?.Data ?? [];
        var firstLine = lines.FirstOrDefault(IsPeriodLine) ?? lines.FirstOrDefault();
        var isBetweenPeriods = false;
        if (!isFailed && stripeInvoice.BillingReason is "subscription_update" or "manual" or "automatic_pending_invoice_item_invoice")
        {
            // Such an invoice is for a change, not for the next period: a new trial end, which is how a delivery is skipped,
            // makes one of 0.00. Only a change of the interval or the billing date starts a period, which is billed in full.
            isBetweenPeriods = !lines.Any(line => IsPeriodLine(line) && line.Amount > 0);
            if (stripeInvoice.AmountPaid <= 0 && (isBetweenPeriods || stripeInvoice.Total <= 0))
            {
                return WebhookProcessingResult.Successful(WebhookEventType.Unknown, transactionId: stripeInvoice.Id ?? stripeEvent.Id, eventId: stripeEvent.Id);
            }
        }

        var subData = new SubscriptionWebhookData
        {
            ProviderSubscriptionId = subId,
            ProviderCustomerId = stripeInvoice.CustomerId,
            ProviderInvoiceId = stripeInvoice.Id,
            Amount = majorAmount,
            CurrencyCode = currency,
            Quantity = firstLine?.Quantity is > 0 ? (int)firstLine.Quantity.Value : null,
            CurrentPeriodStartUtc = firstLine?.Period?.Start ?? stripeInvoice.PeriodStart,
            CurrentPeriodEndUtc = firstLine?.Period?.End ?? stripeInvoice.PeriodEnd,
            NextBillingDateUtc = firstLine?.Period?.End ?? stripeInvoice.PeriodEnd,
            IsRegularRenewal = stripeInvoice.BillingReason == "subscription_cycle",
            IsBetweenPeriods = isBetweenPeriods,
            // Stripe Tax records an invoice with automatic tax when it is finalized, and its refunds as well:
            // https://docs.stripe.com/tax/reports#tax-calculations-recorded-in-reports
            IsTaxReportedByProvider = stripeInvoice.AutomaticTax?.Enabled == true,
            HasNoPrice = minorAmount <= 0 && !lines.Any(line => IsPeriodLine(line) && Math.Max(line.Amount, line.Subtotal) > 0),
            SkippedUntilUtc = ReadSkipDate(stripeInvoice.Parent?.SubscriptionDetails?.Metadata)
        };

        // Resolve the underlying refundable PaymentIntent (pi_*) or Charge (ch_*) ID so backoffice/RMA refunds
        // and Stripe charge.refunded / charge.dispute.* webhooks correlate directly, while preserving in_* on ProviderInvoiceId.
        var paymentTransactionId = ExtractPaymentTransactionIdFromInvoice(stripeInvoice);
        if (string.IsNullOrWhiteSpace(paymentTransactionId) &&
            !isFailed &&
            !string.IsNullOrWhiteSpace(stripeInvoice.Id) &&
            !string.IsNullOrWhiteSpace(config.SecretKey))
        {
            try
            {
                var client = CreateStripeClient(config);
                paymentTransactionId = await ResolveRefundTargetFromInvoiceIdAsync(client, stripeInvoice.Id, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Unable to resolve PaymentIntent/Charge ID for Stripe subscription invoice {StripeInvoiceId}; falling back to invoice ID.",
                    stripeInvoice.Id);
            }
        }

        return WebhookProcessingResult.Successful(
            eventType: isFailed ? WebhookEventType.SubscriptionPaymentFailed : WebhookEventType.SubscriptionRenewed,
            transactionId: paymentTransactionId ?? stripeInvoice.Id ?? stripeEvent.Id,
            subscriptionData: subData,
            amount: majorAmount,
            eventId: stripeEvent.Id,
            currencyCode: currency,
            reason: isFailed ? stripeInvoice.LastFinalizationError?.Message : null);
    }

    /// <summary>
    /// Whether an invoice line is for the subscription's period, and not a proration or an extra item.
    /// </summary>
    private static bool IsPeriodLine(InvoiceLineItem line) =>
        line.Parent?.InvoiceItemDetails == null && line.Parent?.SubscriptionItemDetails?.Proration != true;

    private static string? ExtractPaymentTransactionIdFromInvoice(global::Stripe.Invoice stripeInvoice)
    {
        var invoicePayments = stripeInvoice.Payments?.Data;
        if (invoicePayments is { Count: > 0 })
        {
            var paidPayment = invoicePayments
                .Where(p => string.Equals(p.Status, "paid", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.IsDefault)
                .FirstOrDefault()
                ?? invoicePayments.OrderByDescending(p => p.IsDefault).FirstOrDefault();

            var candidate = paidPayment?.Payment?.PaymentIntentId ?? paidPayment?.Payment?.ChargeId;
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate;
            }
        }

        // Legacy Stripe webhook API versions (< 2025-03-31) include top-level payment_intent / charge on the invoice JSON.
        var rawPaymentIntent = ExtractRawStripeId(stripeInvoice.RawJsonElement, "payment_intent");
        if (!string.IsNullOrWhiteSpace(rawPaymentIntent))
        {
            return rawPaymentIntent;
        }

        var rawCharge = ExtractRawStripeId(stripeInvoice.RawJsonElement, "charge");
        if (!string.IsNullOrWhiteSpace(rawCharge))
        {
            return rawCharge;
        }

        return null;
    }

    private async Task<string?> ResolveRefundTargetFromInvoiceIdAsync(
        StripeClient client,
        string stripeInvoiceId,
        CancellationToken cancellationToken)
    {
        try
        {
            var invoicePaymentService = new InvoicePaymentService(client);
            var paidPayments = await invoicePaymentService.ListAsync(
                new InvoicePaymentListOptions
                {
                    Invoice = stripeInvoiceId,
                    Status = "paid",
                    Limit = 5
                },
                cancellationToken: cancellationToken);

            var paidEntry = paidPayments?.Data?
                .OrderByDescending(p => p.IsDefault)
                .FirstOrDefault();
            var fromInvoicePayments = paidEntry?.Payment?.PaymentIntentId ?? paidEntry?.Payment?.ChargeId;
            if (!string.IsNullOrWhiteSpace(fromInvoicePayments))
            {
                return fromInvoicePayments;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (StripeException ex)
        {
            logger.LogDebug(
                ex,
                "Stripe InvoicePaymentService lookup for invoice {StripeInvoiceId} failed; falling back to InvoiceService.GetAsync.",
                stripeInvoiceId);
        }

        var invoiceService = new InvoiceService(client);
        var fetchedInvoice = await invoiceService.GetAsync(
            stripeInvoiceId,
            new InvoiceGetOptions
            {
                Expand = ["payments"]
            },
            cancellationToken: cancellationToken);

        return fetchedInvoice != null ? ExtractPaymentTransactionIdFromInvoice(fetchedInvoice) : null;
    }

    private static string? ExtractRawStripeId(JsonElement? raw, string propertyName)
    {
        if (raw is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            var value = prop.GetString();
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        if (prop.ValueKind == JsonValueKind.Object &&
            prop.TryGetProperty("id", out var idProp) &&
            idProp.ValueKind == JsonValueKind.String)
        {
            var nestedValue = idProp.GetString();
            return string.IsNullOrWhiteSpace(nestedValue) ? null : nestedValue.Trim();
        }

        return null;
    }

    private static IReadOnlyList<string>? BuildFallbackOriginalTransactionIds(params string?[] candidates)
    {
        List<string>? result = null;
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var trimmed = candidate.Trim();
            result ??= [];
            if (!result.Contains(trimmed, StringComparer.Ordinal))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private WebhookProcessingResult HandleStripeSubscriptionLifecycleEvent(Event stripeEvent, WebhookEventType eventType)
    {
        if (stripeEvent.Data.Object is not global::Stripe.Subscription sub)
        {
            return WebhookProcessingResult.Successful(WebhookEventType.Unknown, transactionId: stripeEvent.Id, eventId: stripeEvent.Id);
        }

        var firstItem = sub.Items?.Data?.FirstOrDefault();
        var itemCurrency = (firstItem?.Price?.Currency ?? sub.Currency)?.Trim().ToUpperInvariant();
        decimal? unitAmount = firstItem?.Price?.UnitAmount is long minorUnitAmount && minorUnitAmount > 0
            ? ConvertFromStripeAmount(minorUnitAmount, itemCurrency ?? "usd")
            : null;
        var isSkipDeliveryShift = IsMerchelloSkipDeliveryShift(sub);
        if (eventType == WebhookEventType.SubscriptionTrialEnding && isSkipDeliveryShift)
        {
            return WebhookProcessingResult.Successful(
                WebhookEventType.Unknown,
                transactionId: sub.Id,
                eventId: stripeEvent.Id);
        }

        var resolvedStatus = sub.PauseCollection != null
            ? SubscriptionStatus.Paused
            : isSkipDeliveryShift && string.Equals(sub.Status, "trialing", StringComparison.OrdinalIgnoreCase)
                ? SubscriptionStatus.Active
                : MapStripeSubscriptionStatus(sub.Status);
        var subData = new SubscriptionWebhookData
        {
            ProviderSubscriptionId = sub.Id,
            ProviderCustomerId = sub.CustomerId,
            ProviderPlanId = firstItem?.Price?.Id,
            Status = resolvedStatus,
            Amount = unitAmount,
            CurrencyCode = itemCurrency,
            Quantity = firstItem?.Quantity is > 0 ? (int)firstItem.Quantity : null,
            CurrentPeriodStartUtc = firstItem?.CurrentPeriodStart ?? sub.StartDate,
            CurrentPeriodEndUtc = firstItem?.CurrentPeriodEnd,
            NextBillingDateUtc = sub.TrialEnd ?? firstItem?.CurrentPeriodEnd,
            TrialEndsAtUtc = isSkipDeliveryShift ? null : sub.TrialEnd,
            CancelAtPeriodEnd = sub.CancelAtPeriodEnd,
            CancellationReason = sub.CancellationDetails?.Comment ?? sub.CancellationDetails?.Reason,
            ResumeAtUtc = sub.PauseCollection?.ResumesAt
        };

        return WebhookProcessingResult.Successful(
            eventType: eventType,
            transactionId: sub.Id,
            subscriptionData: subData,
            eventId: stripeEvent.Id);
    }

    private WebhookProcessingResult HandleStripeSubscriptionUpdatedEvent(Event stripeEvent)
    {
        if (stripeEvent.Data.Object is not global::Stripe.Subscription sub)
        {
            return WebhookProcessingResult.Successful(WebhookEventType.Unknown, transactionId: stripeEvent.Id, eventId: stripeEvent.Id);
        }

        var eventType = sub.PauseCollection != null || string.Equals(sub.Status, "paused", StringComparison.OrdinalIgnoreCase)
            ? WebhookEventType.SubscriptionPaused
            : sub.Status?.ToLowerInvariant() switch
            {
                "canceled" => WebhookEventType.SubscriptionCancelled,
                "incomplete_expired" => WebhookEventType.SubscriptionEnded,
                "past_due" or "unpaid" => WebhookEventType.SubscriptionPaymentFailed,
                "active" or "trialing" => WebhookEventType.SubscriptionResumed,
                _ => WebhookEventType.Unknown
            };

        return HandleStripeSubscriptionLifecycleEvent(stripeEvent, eventType);
    }

    private async Task<WebhookProcessingResult> HandleCheckoutSessionCompletedAsync(
        StripeConfig config,
        Event stripeEvent,
        CancellationToken cancellationToken)
    {
        var session = stripeEvent.Data.Object as Session;
        if (session is null)
        {
            return WebhookProcessingResult.Failure("Could not parse checkout session.");
        }

        // Extract invoice ID from metadata
        Guid? invoiceId = null;
        if (session.Metadata?.TryGetValue("invoiceId", out var invoiceIdStr) == true &&
            Guid.TryParse(invoiceIdStr, out var parsedInvoiceId))
        {
            invoiceId = parsedInvoiceId;
        }

        // Use PaymentIntent ID (or SetupIntent ID for $0 trials) as the transaction ID
        var transactionId = session.PaymentIntentId ?? session.SetupIntentId ?? session.Id;

        var expandedIntentStatus = session.PaymentIntent?.Status;
        var isExpandedRequiresCapture = string.Equals(expandedIntentStatus, "requires_capture", StringComparison.OrdinalIgnoreCase);
        var isPaid = string.Equals(session.PaymentStatus, "paid", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(session.PaymentStatus, "no_payment_required", StringComparison.OrdinalIgnoreCase);

        if (string.Equals(session.Mode, "setup", StringComparison.OrdinalIgnoreCase))
        {
            if (!isPaid && !string.Equals(session.Status, "complete", StringComparison.OrdinalIgnoreCase))
            {
                return WebhookProcessingResult.Successful(
                    eventType: WebhookEventType.Unknown,
                    transactionId: transactionId,
                    invoiceId: invoiceId,
                    eventId: stripeEvent.Id);
            }

            VaultConfirmResult? setupVaultDetails = null;
            if (!string.IsNullOrWhiteSpace(session.SetupIntentId))
            {
                setupVaultDetails = await TryExtractSetupIntentVaultDetailsAsync(
                    config,
                    session.SetupIntentId,
                    session.CustomerId,
                    cancellationToken);
            }

            return new WebhookProcessingResult
            {
                Success = true,
                EventType = WebhookEventType.PaymentCompleted,
                TransactionId = transactionId,
                InvoiceId = invoiceId,
                Amount = 0m,
                EventId = stripeEvent.Id,
                CurrencyCode = session.Currency,
                IsAuthorizedOnly = false,
                VaultedMethodDetails = setupVaultDetails
            };
        }

        // Delayed-notification payment methods (SEPA, ACH, Boleto, etc.) fire checkout.session.completed
        // with payment_status="unpaid"; only record payment when paid, no_payment_required, or manual-capture authorized.
        if (!isPaid && !isExpandedRequiresCapture)
        {
            if (config.IsManualCapture && transactionId.StartsWith("pi_", StringComparison.Ordinal))
            {
                var authChargeInfo = await TryGetChargeInfoAsync(config, transactionId, cancellationToken);
                if (string.Equals(authChargeInfo.PaymentIntent?.Status, "requires_capture", StringComparison.OrdinalIgnoreCase))
                {
                    return WebhookProcessingResult.Successful(
                        eventType: WebhookEventType.PaymentCompleted,
                        transactionId: transactionId,
                        invoiceId: invoiceId,
                        amount: session.AmountTotal.HasValue
                            ? ConvertFromStripeAmount(session.AmountTotal.Value, session.Currency)
                            : null,
                        settlementCurrency: authChargeInfo.SettlementCurrency,
                        settlementExchangeRate: authChargeInfo.SettlementExchangeRate,
                        settlementAmount: authChargeInfo.SettlementAmount,
                        riskScore: authChargeInfo.RiskScore,
                        riskScoreSource: authChargeInfo.RiskScoreSource,
                        eventId: stripeEvent.Id,
                        currencyCode: session.Currency,
                        isAuthorizedOnly: true).WithVaultedMethod(GetMethodKeptForOrder(authChargeInfo.PaymentIntent));
                }
            }

            logger.LogInformation(
                "Stripe checkout session {SessionId} event {EventType} has payment_status '{PaymentStatus}'; awaiting settlement before recording payment.",
                session.Id, stripeEvent.Type, session.PaymentStatus);

            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.Unknown,
                transactionId: transactionId,
                invoiceId: invoiceId,
                eventId: stripeEvent.Id);
        }

        var chargeInfo = await TryGetChargeInfoAsync(config, transactionId, cancellationToken);
        var resolvedIntentStatus = expandedIntentStatus ?? chargeInfo.PaymentIntent?.Status;
        var isAuthorizedOnly = string.Equals(resolvedIntentStatus, "requires_capture", StringComparison.OrdinalIgnoreCase);

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentCompleted,
            transactionId: transactionId,
            invoiceId: invoiceId,
            amount: session.AmountTotal.HasValue
                ? ConvertFromStripeAmount(session.AmountTotal.Value, session.Currency)
                : null,
            settlementCurrency: chargeInfo.SettlementCurrency,
            settlementExchangeRate: chargeInfo.SettlementExchangeRate,
            settlementAmount: chargeInfo.SettlementAmount,
            riskScore: chargeInfo.RiskScore,
            riskScoreSource: chargeInfo.RiskScoreSource,
            eventId: stripeEvent.Id,
            currencyCode: session.Currency,
            isAuthorizedOnly: isAuthorizedOnly).WithVaultedMethod(GetMethodKeptForOrder(chargeInfo.PaymentIntent));
    }

    private WebhookProcessingResult HandleCheckoutSessionAsyncPaymentFailed(Event stripeEvent)
    {
        var session = stripeEvent.Data.Object as Session;
        if (session is null)
        {
            return WebhookProcessingResult.Failure("Could not parse checkout session.");
        }

        Guid? invoiceId = null;
        if (session.Metadata?.TryGetValue("invoiceId", out var invoiceIdStr) == true &&
            Guid.TryParse(invoiceIdStr, out var parsedInvoiceId))
        {
            invoiceId = parsedInvoiceId;
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentFailed,
            transactionId: session.PaymentIntentId ?? session.Id,
            invoiceId: invoiceId,
            amount: session.AmountTotal.HasValue
                ? ConvertFromStripeAmount(session.AmountTotal.Value, session.Currency)
                : null,
            eventId: stripeEvent.Id,
            currencyCode: session.Currency,
            reason: "Async bank payment failed");
    }

    private WebhookProcessingResult HandleCheckoutSessionExpired(Event stripeEvent)
    {
        var session = stripeEvent.Data.Object as Session;
        if (session is null)
        {
            return WebhookProcessingResult.Failure("Could not parse checkout session.");
        }

        Guid? invoiceId = null;
        if (session.Metadata?.TryGetValue("invoiceId", out var invoiceIdStr) == true &&
            Guid.TryParse(invoiceIdStr, out var parsedInvoiceId))
        {
            invoiceId = parsedInvoiceId;
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentCancelled,
            transactionId: session.PaymentIntentId ?? session.Id,
            invoiceId: invoiceId,
            amount: session.AmountTotal.HasValue
                ? ConvertFromStripeAmount(session.AmountTotal.Value, session.Currency)
                : null,
            eventId: stripeEvent.Id,
            currencyCode: session.Currency,
            reason: "Checkout session expired");
    }

    private static WebhookProcessingResult WithIdempotencyKey(WebhookProcessingResult result, Event stripeEvent)
    {
        if (stripeEvent.Data.Object is PaymentIntent { Metadata: { } metadata })
        {
            result.IdempotencyKey = metadata.GetValueOrDefault(IdempotencyKeyMetadataKey);
        }

        result.OccurredAtUtc = stripeEvent.Created;
        return result;
    }

    private async Task<WebhookProcessingResult> HandlePaymentIntentSucceededAsync(
        StripeConfig config,
        Event stripeEvent,
        CancellationToken cancellationToken)
    {
        var paymentIntent = stripeEvent.Data.Object as PaymentIntent;
        if (paymentIntent is null)
        {
            return WebhookProcessingResult.Failure("Could not parse payment intent.");
        }

        // Extract invoice ID from metadata
        Guid? invoiceId = null;
        if (paymentIntent.Metadata?.TryGetValue("invoiceId", out var invoiceIdStr) == true &&
            Guid.TryParse(invoiceIdStr, out var parsedInvoiceId))
        {
            invoiceId = parsedInvoiceId;
        }

        var chargeInfo = await TryGetChargeInfoAsync(config, paymentIntent.Id, cancellationToken);
        var receivedMinorUnits = paymentIntent.AmountReceived > 0
            ? paymentIntent.AmountReceived
            : paymentIntent.Amount;

        // An event can arrive long after the payment, and one about a refund before it was recorded changed nothing
        var refunds = await GetRefundsAsync(CreateStripeClient(config), chargeInfo.PaymentIntent?.LatestCharge, cancellationToken);
        return new WebhookProcessingResult
        {
            Success = true,
            EventType = WebhookEventType.PaymentCompleted,
            EventId = stripeEvent.Id,
            TransactionId = paymentIntent.Id,
            InvoiceId = invoiceId,
            Amount = ConvertFromStripeAmount(receivedMinorUnits, paymentIntent.Currency),
            CurrencyCode = paymentIntent.Currency?.ToUpperInvariant(),
            SettlementCurrency = chargeInfo.SettlementCurrency,
            SettlementExchangeRate = chargeInfo.SettlementExchangeRate,
            SettlementAmount = chargeInfo.SettlementAmount,
            RiskScore = chargeInfo.RiskScore,
            RiskScoreSource = chargeInfo.RiskScoreSource,
            RefundEntries = refunds,
            VaultedMethodDetails = GetMethodKeptForOrder(paymentIntent)
        };
    }

    private WebhookProcessingResult HandlePaymentIntentAmountCapturableUpdated(Event stripeEvent)
    {
        var paymentIntent = stripeEvent.Data.Object as PaymentIntent;
        if (paymentIntent is null)
        {
            return WebhookProcessingResult.Failure("Could not parse payment intent.");
        }

        Guid? invoiceId = null;
        if (paymentIntent.Metadata?.TryGetValue("invoiceId", out var invoiceIdStr) == true &&
            Guid.TryParse(invoiceIdStr, out var parsedInvoiceId))
        {
            invoiceId = parsedInvoiceId;
        }

        var capturableMinorUnits = paymentIntent.AmountCapturable > 0
            ? paymentIntent.AmountCapturable
            : paymentIntent.Amount;

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentCompleted,
            transactionId: paymentIntent.Id,
            invoiceId: invoiceId,
            amount: ConvertFromStripeAmount(capturableMinorUnits, paymentIntent.Currency),
            eventId: stripeEvent.Id,
            currencyCode: paymentIntent.Currency,
            isAuthorizedOnly: true).WithVaultedMethod(GetMethodKeptForOrder(paymentIntent));
    }

    private WebhookProcessingResult HandlePaymentIntentFailed(Event stripeEvent)
    {
        var paymentIntent = stripeEvent.Data.Object as PaymentIntent;
        if (paymentIntent is null)
        {
            return WebhookProcessingResult.Failure("Could not parse payment intent.");
        }

        // Extract invoice ID from metadata
        Guid? invoiceId = null;
        if (paymentIntent.Metadata?.TryGetValue("invoiceId", out var invoiceIdStr) == true &&
            Guid.TryParse(invoiceIdStr, out var parsedInvoiceId))
        {
            invoiceId = parsedInvoiceId;
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentFailed,
            transactionId: paymentIntent.Id,
            invoiceId: invoiceId,
            amount: paymentIntent.Amount > 0 ? ConvertFromStripeAmount(paymentIntent.Amount, paymentIntent.Currency) : null,
            eventId: stripeEvent.Id,
            currencyCode: paymentIntent.Currency,
            reason: paymentIntent.LastPaymentError?.Message);
    }

    private WebhookProcessingResult HandlePaymentIntentCanceled(Event stripeEvent)
    {
        var paymentIntent = stripeEvent.Data.Object as PaymentIntent;
        if (paymentIntent is null)
        {
            return WebhookProcessingResult.Failure("Could not parse payment intent.");
        }

        Guid? invoiceId = null;
        if (paymentIntent.Metadata?.TryGetValue("invoiceId", out var invoiceIdStr) == true &&
            Guid.TryParse(invoiceIdStr, out var parsedInvoiceId))
        {
            invoiceId = parsedInvoiceId;
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentCancelled,
            transactionId: paymentIntent.Id,
            invoiceId: invoiceId,
            amount: paymentIntent.Amount > 0 ? ConvertFromStripeAmount(paymentIntent.Amount, paymentIntent.Currency) : null,
            eventId: stripeEvent.Id,
            currencyCode: paymentIntent.Currency,
            reason: paymentIntent.CancellationReason);
    }

    private WebhookProcessingResult HandleRefundEvent(Event stripeEvent)
    {
        if (stripeEvent.Data.Object is not Refund refund)
        {
            return WebhookProcessingResult.Failure("Could not parse refund.");
        }

        // Bank-based refunds (e.g. Pay by Bank) settle asynchronously and can fail after Stripe accepted them.
        if (refund.Status is "failed" or "canceled" && !string.IsNullOrWhiteSpace(refund.Id))
        {
            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.RefundFailed,
                transactionId: refund.Id,
                amount: refund.Amount > 0 && !string.IsNullOrWhiteSpace(refund.Currency) ? ConvertFromStripeAmount(refund.Amount, refund.Currency) : null,
                eventId: stripeEvent.Id,
                currencyCode: refund.Currency,
                originalTransactionId: refund.PaymentIntentId ?? refund.ChargeId,
                reason: refund.FailureReason ?? refund.Status);
        }

        // Only emit RefundCompleted once the refund has succeeded (ignore pending).
        if (!string.Equals(refund.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
        {
            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.Unknown,
                transactionId: refund.Id ?? stripeEvent.Id,
                eventId: stripeEvent.Id,
                originalTransactionId: refund.PaymentIntentId ?? refund.ChargeId,
                reason: refund.FailureReason ?? refund.Reason);
        }

        Guid? invoiceId = null;
        if (refund.Metadata?.TryGetValue("invoiceId", out var invoiceIdStr) == true &&
            Guid.TryParse(invoiceIdStr, out var parsedInvoiceId))
        {
            invoiceId = parsedInvoiceId;
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.RefundCompleted,
            transactionId: refund.Id,
            invoiceId: invoiceId,
            amount: ConvertFromStripeAmount(refund.Amount, refund.Currency),
            eventId: stripeEvent.Id,
            currencyCode: refund.Currency,
            originalTransactionId: refund.PaymentIntentId ?? refund.ChargeId,
            reason: refund.Reason,
            isCumulativeRefundAmount: false);
    }

    private async Task<WebhookProcessingResult> HandleChargeRefundedAsync(
        StripeConfig config,
        Event stripeEvent,
        CancellationToken cancellationToken)
    {
        var charge = stripeEvent.Data.Object as Charge;
        if (charge is null)
        {
            return WebhookProcessingResult.Failure("Could not parse charge.");
        }

        Guid? invoiceId = null;
        if (charge.Metadata?.TryGetValue("invoiceId", out var invoiceIdStr) == true &&
            Guid.TryParse(invoiceIdStr, out var parsedInvoiceId))
        {
            invoiceId = parsedInvoiceId;
        }

        var primaryOriginalTxId = charge.PaymentIntentId ?? charge.Id;
        var legacyStripeInvoiceId = ExtractRawStripeId(charge.RawJsonElement, "invoice");
        var fallbackOriginalTxIds = BuildFallbackOriginalTransactionIds(
            !string.IsNullOrWhiteSpace(charge.PaymentIntentId) ? charge.Id : null,
            legacyStripeInvoiceId);

        // Gather all succeeded refunds when the legacy refunds list is expanded
        List<Refund> succeededRefunds = charge.Refunds?.Data?
            .Where(r => string.Equals(r.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
            .ToList() ?? [];
        var hasMoreRefunds = charge.Refunds?.HasMore == true;

        // Modern Stripe API (>= 2022-11-15) omits charge.refunds by default; query RefundService to resolve all
        // canonical re_* refund IDs so rapid/out-of-order partial refunds are never dropped and deduplicate cleanly
        // with backoffice-initiated refunds and refund.created webhooks.
        if (succeededRefunds.Count == 0 &&
            charge.AmountRefunded > 0 &&
            !string.IsNullOrWhiteSpace(charge.Id) &&
            !string.IsNullOrWhiteSpace(config.SecretKey))
        {
            try
            {
                var refundService = new RefundService(CreateStripeClient(config));
                var refundList = await refundService.ListAsync(
                    new RefundListOptions
                    {
                        Charge = charge.Id,
                        Limit = 100
                    },
                    cancellationToken: cancellationToken);
                succeededRefunds = refundList?.Data?
                    .Where(r => string.Equals(r.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
                    .ToList() ?? [];
                hasMoreRefunds = refundList?.HasMore == true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Unable to retrieve refunds for Stripe charge {ChargeId} during charge.refunded webhook; falling back to cumulative charge amount.",
                    charge.Id);
            }
        }

        if (succeededRefunds.Count == 1 && !hasMoreRefunds && succeededRefunds[0].Amount == charge.AmountRefunded)
        {
            var singleRefund = succeededRefunds[0];
            var refundCurrency = singleRefund.Currency ?? charge.Currency;
            return new WebhookProcessingResult
            {
                Success = true,
                EventType = WebhookEventType.RefundCompleted,
                TransactionId = singleRefund.Id,
                InvoiceId = invoiceId,
                Amount = ConvertFromStripeAmount(singleRefund.Amount, refundCurrency),
                EventId = stripeEvent.Id,
                CurrencyCode = string.IsNullOrWhiteSpace(refundCurrency) ? null : refundCurrency.Trim().ToUpperInvariant(),
                OriginalTransactionId = primaryOriginalTxId,
                FallbackOriginalTransactionIds = fallbackOriginalTxIds,
                Reason = singleRefund.Reason,
                IsCumulativeRefundAmount = false
            };
        }

        if (succeededRefunds.Count > 0)
        {
            var orderedEntries = succeededRefunds
                .OrderBy(r => r.Created)
                .ThenBy(r => r.Id, StringComparer.Ordinal)
                .Select(r =>
                {
                    var entryCurrency = r.Currency ?? charge.Currency;
                    return new WebhookRefundEntry
                    {
                        TransactionId = r.Id,
                        Amount = ConvertFromStripeAmount(r.Amount, entryCurrency),
                        CurrencyCode = string.IsNullOrWhiteSpace(entryCurrency) ? null : entryCurrency.Trim().ToUpperInvariant(),
                        Reason = r.Reason
                    };
                })
                .ToList();

            var fetchedMinorSum = succeededRefunds.Sum(r => r.Amount);
            var needsCumulativeFallback = hasMoreRefunds || fetchedMinorSum < charge.AmountRefunded;
            var latestEntry = orderedEntries[^1];
            var summaryCurrency = needsCumulativeFallback ? charge.Currency : (latestEntry.CurrencyCode ?? charge.Currency);

            return new WebhookProcessingResult
            {
                Success = true,
                EventType = WebhookEventType.RefundCompleted,
                TransactionId = needsCumulativeFallback ? $"ch-ref-{stripeEvent.Id}" : latestEntry.TransactionId,
                InvoiceId = invoiceId,
                Amount = needsCumulativeFallback
                    ? ConvertFromStripeAmount(charge.AmountRefunded, charge.Currency)
                    : latestEntry.Amount,
                EventId = stripeEvent.Id,
                CurrencyCode = string.IsNullOrWhiteSpace(summaryCurrency) ? null : summaryCurrency.Trim().ToUpperInvariant(),
                OriginalTransactionId = primaryOriginalTxId,
                FallbackOriginalTransactionIds = fallbackOriginalTxIds,
                Reason = latestEntry.Reason,
                IsCumulativeRefundAmount = needsCumulativeFallback,
                RefundEntries = orderedEntries
            };
        }

        if (charge.AmountRefunded <= 0)
        {
            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.Unknown,
                transactionId: $"ch-ref-{stripeEvent.Id}",
                invoiceId: invoiceId,
                eventId: stripeEvent.Id,
                originalTransactionId: primaryOriginalTxId);
        }

        // Fallback when Stripe refunds list could not be fetched: use a unique per-event
        // transaction ID with cumulative amount so 2nd+ partial refunds are never deduplicated as duplicates.
        return new WebhookProcessingResult
        {
            Success = true,
            EventType = WebhookEventType.RefundCompleted,
            TransactionId = $"ch-ref-{stripeEvent.Id}",
            InvoiceId = invoiceId,
            Amount = ConvertFromStripeAmount(charge.AmountRefunded, charge.Currency),
            EventId = stripeEvent.Id,
            CurrencyCode = string.IsNullOrWhiteSpace(charge.Currency) ? null : charge.Currency.Trim().ToUpperInvariant(),
            OriginalTransactionId = primaryOriginalTxId,
            FallbackOriginalTransactionIds = fallbackOriginalTxIds,
            IsCumulativeRefundAmount = true
        };
    }

    private WebhookProcessingResult HandleDisputeCreated(Event stripeEvent)
    {
        var dispute = stripeEvent.Data.Object as Dispute;
        if (dispute is null)
        {
            return WebhookProcessingResult.Failure("Could not parse dispute.");
        }

        var fallbackOriginalTxIds = BuildFallbackOriginalTransactionIds(
            !string.IsNullOrWhiteSpace(dispute.PaymentIntentId) ? dispute.ChargeId : null,
            ExtractRawStripeId(dispute.Charge?.RawJsonElement, "invoice"));

        return new WebhookProcessingResult
        {
            Success = true,
            EventType = WebhookEventType.DisputeOpened,
            TransactionId = dispute.Id,
            Amount = ConvertFromStripeAmount(dispute.Amount, dispute.Currency),
            EventId = stripeEvent.Id,
            CurrencyCode = string.IsNullOrWhiteSpace(dispute.Currency) ? null : dispute.Currency.Trim().ToUpperInvariant(),
            OriginalTransactionId = dispute.PaymentIntentId ?? dispute.ChargeId,
            FallbackOriginalTransactionIds = fallbackOriginalTxIds,
            Reason = dispute.Reason
        };
    }

    private WebhookProcessingResult HandleDisputeClosed(Event stripeEvent)
    {
        var dispute = stripeEvent.Data.Object as Dispute;
        if (dispute is null)
        {
            return WebhookProcessingResult.Failure("Could not parse dispute.");
        }

        var fallbackOriginalTxIds = BuildFallbackOriginalTransactionIds(
            !string.IsNullOrWhiteSpace(dispute.PaymentIntentId) ? dispute.ChargeId : null,
            ExtractRawStripeId(dispute.Charge?.RawJsonElement, "invoice"));

        return new WebhookProcessingResult
        {
            Success = true,
            EventType = WebhookEventType.DisputeResolved,
            TransactionId = dispute.Id,
            Amount = ConvertFromStripeAmount(dispute.Amount, dispute.Currency),
            EventId = stripeEvent.Id,
            CurrencyCode = string.IsNullOrWhiteSpace(dispute.Currency) ? null : dispute.Currency.Trim().ToUpperInvariant(),
            OriginalTransactionId = dispute.PaymentIntentId ?? dispute.ChargeId,
            FallbackOriginalTransactionIds = fallbackOriginalTxIds,
            Reason = dispute.Reason,
            DisputeOutcome = dispute.Status
        };
    }

    // =====================================================
    // Webhook Testing (Simulation)
    // =====================================================

    /// <inheritdoc />
    /// <remarks>
    /// Returns the Stripe webhook events that can be simulated for testing.
    /// These match the events configured in the Stripe webhook endpoint.
    /// </remarks>
    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        List<WebhookEventTemplate> templates =
        [
            new()
            {
                EventType = "checkout.session.completed",
                DisplayName = "Checkout Session Completed",
                Description = "Fired when a customer completes a Stripe Checkout session. Used for redirect-based payments.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "checkout.session.async_payment_succeeded",
                DisplayName = "Checkout Session Async Payment Succeeded",
                Description = "Fired when an asynchronous redirect payment (such as Pay by Bank or bank transfer) settles.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "checkout.session.async_payment_failed",
                DisplayName = "Checkout Session Async Payment Failed",
                Description = "Fired when an asynchronous redirect payment (such as Pay by Bank or bank transfer) fails.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "payment_intent.succeeded",
                DisplayName = "Payment Intent Succeeded",
                Description = "Fired when a PaymentIntent is successfully confirmed. Used for Payment Element and Express Checkout.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "payment_intent.payment_failed",
                DisplayName = "Payment Intent Failed",
                Description = "Fired when a payment attempt fails due to card decline, insufficient funds, or other errors.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "charge.refunded",
                DisplayName = "Charge Refunded",
                Description = "Fired when a charge is refunded (full or partial). Contains refund details.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            },
            new()
            {
                EventType = "charge.dispute.created",
                DisplayName = "Dispute Created",
                Description = "Fired when a customer initiates a chargeback/dispute. Requires merchant response.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeOpened
            },
            new()
            {
                EventType = "charge.dispute.closed",
                DisplayName = "Dispute Closed",
                Description = "Fired when a dispute is resolved (won, lost, or withdrawn by customer).",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeResolved
            }
        ];

        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(templates);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Generates a realistic Stripe webhook payload for testing.
    /// The payload format matches Stripe's actual webhook format.
    /// See: https://stripe.com/docs/webhooks#webhook-endpoint-def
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
                    ["Stripe-Signature"] = "test_signature_for_simulation"
                }));
        }

        // Generate appropriate payload based on event type
        var transactionId = parameters.TransactionId ?? $"pi_test_{Guid.NewGuid():N}";
        var invoiceId = parameters.InvoiceId ?? Guid.NewGuid();
        var amount = ConvertToStripeAmount(parameters.Amount, parameters.Currency);
        var currency = parameters.Currency.ToLowerInvariant();
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var dataObject = parameters.EventType switch
        {
            "checkout.session.completed" => GenerateCheckoutSessionPayload(transactionId, invoiceId, amount, currency),
            "checkout.session.async_payment_succeeded" => GenerateCheckoutSessionPayload(transactionId, invoiceId, amount, currency),
            "checkout.session.async_payment_failed" => GenerateCheckoutSessionPayload(transactionId, invoiceId, amount, currency, paymentStatus: "unpaid"),
            "payment_intent.succeeded" => GeneratePaymentIntentPayload(transactionId, invoiceId, amount, currency, "succeeded"),
            "payment_intent.payment_failed" => GeneratePaymentIntentPayload(transactionId, invoiceId, amount, currency, "requires_payment_method"),
            "charge.refunded" => GenerateChargeRefundedPayload(transactionId, amount, currency),
            "charge.dispute.created" => GenerateDisputePayload(transactionId, invoiceId, amount, currency, "needs_response"),
            "charge.dispute.closed" => GenerateDisputePayload(
                transactionId,
                invoiceId,
                amount,
                currency,
                string.IsNullOrWhiteSpace(parameters.DisputeOutcome) ? "lost" : parameters.DisputeOutcome.Trim().ToLowerInvariant()),
            _ => GeneratePaymentIntentPayload(transactionId, invoiceId, amount, currency, "succeeded")
        };

        // Build the complete webhook event structure
        var payload = $$"""
            {
                "id": "evt_test_{{Guid.NewGuid():N}}",
                "object": "event",
                "api_version": "2024-12-18.acacia",
                "created": {{timestamp}},
                "data": {
                    "object": {{dataObject}}
                },
                "livemode": false,
                "pending_webhooks": 1,
                "request": {
                    "id": "req_test_{{Guid.NewGuid():N}}",
                    "idempotency_key": null
                },
                "type": "{{parameters.EventType}}"
            }
            """;

        var headers = new Dictionary<string, string>
        {
            ["Stripe-Signature"] = $"t={timestamp},v1=test_signature_for_simulation",
            ["Content-Type"] = "application/json"
        };

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
    }

    private static string GenerateCheckoutSessionPayload(
        string transactionId,
        Guid invoiceId,
        long amount,
        string currency,
        string paymentStatus = "paid")
    {
        var sessionId = $"cs_test_{Guid.NewGuid():N}";
        return $$"""
            {
                "id": "{{sessionId}}",
                "object": "checkout.session",
                "amount_subtotal": {{amount}},
                "amount_total": {{amount}},
                "currency": "{{currency}}",
                "customer_email": "test@example.com",
                "metadata": {
                    "invoiceId": "{{invoiceId}}",
                    "source": "merchello"
                },
                "mode": "payment",
                "payment_intent": "{{transactionId}}",
                "payment_status": "{{paymentStatus}}",
                "status": "complete",
                "success_url": "https://example.com/success",
                "cancel_url": "https://example.com/cancel"
            }
            """;
    }

    private static string GeneratePaymentIntentPayload(string transactionId, Guid invoiceId, long amount, string currency, string status)
    {
        return $$"""
            {
                "id": "{{transactionId}}",
                "object": "payment_intent",
                "amount": {{amount}},
                "amount_received": {{(status == "succeeded" ? amount : 0)}},
                "currency": "{{currency}}",
                "description": "Invoice #{{invoiceId}}",
                "metadata": {
                    "invoiceId": "{{invoiceId}}",
                    "source": "merchello"
                },
                "payment_method": "pm_test_{{Guid.NewGuid():N}}",
                "status": "{{status}}",
                "latest_charge": "ch_test_{{Guid.NewGuid():N}}"
            }
            """;
    }

    private static string GenerateChargeRefundedPayload(string transactionId, long amount, string currency)
    {
        var chargeId = $"ch_test_{Guid.NewGuid():N}";
        var refundId = $"re_test_{Guid.NewGuid():N}";
        return $$"""
            {
                "id": "{{chargeId}}",
                "object": "charge",
                "amount": {{amount}},
                "amount_refunded": {{amount}},
                "currency": "{{currency}}",
                "payment_intent": "{{transactionId}}",
                "refunded": true,
                "refunds": {
                    "object": "list",
                    "data": [
                        {
                            "id": "{{refundId}}",
                            "object": "refund",
                            "amount": {{amount}},
                            "currency": "{{currency}}",
                            "reason": "requested_by_customer",
                            "status": "succeeded"
                        }
                    ],
                    "has_more": false,
                    "total_count": 1
                },
                "status": "succeeded"
            }
            """;
    }

    private static string GenerateDisputePayload(string transactionId, Guid invoiceId, long amount, string currency, string status)
    {
        var disputeId = $"dp_test_{Guid.NewGuid():N}";
        var chargeId = $"ch_test_{Guid.NewGuid():N}";
        return $$"""
            {
                "id": "{{disputeId}}",
                "object": "dispute",
                "amount": {{amount}},
                "charge": "{{chargeId}}",
                "currency": "{{currency}}",
                "metadata": {
                    "invoiceId": "{{invoiceId}}",
                    "source": "merchello"
                },
                "payment_intent": "{{transactionId}}",
                "reason": "fraudulent",
                "status": "{{status}}",
                "evidence_details": {
                    "due_by": {{DateTimeOffset.UtcNow.AddDays(21).ToUnixTimeSeconds()}},
                    "has_evidence": false,
                    "submission_count": 0
                }
            }
            """;
    }

    // =====================================================
    // Payment Links
    // =====================================================

    /// <inheritdoc />
    /// <remarks>
    /// Creates a Stripe Payment Link that can be shared with customers.
    /// Uses Stripe's Payment Links API: https://docs.stripe.com/payment-links/api
    /// </remarks>
    public override async Task<PaymentLinkResult> CreatePaymentLinkAsync(
        PaymentLinkRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is null)
        {
            return PaymentLinkResult.Failed("Stripe is not configured. Please add your API keys.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentLinkResult.Failed("Payment link amount must be greater than zero.");
        }

        try
        {
            var client = CreateStripeClient(config);

            // First, create a Price for the payment (required for Payment Links)
            var priceService = new PriceService(client);
            var priceOptions = new PriceCreateOptions
            {
                Currency = request.Currency.ToLowerInvariant(),
                UnitAmount = ConvertToStripeAmount(request.Amount, request.Currency),
                ProductData = new PriceProductDataOptions
                {
                    Name = request.Description ?? "Invoice Payment"
                }
            };

            var price = await priceService.CreateAsync(priceOptions, cancellationToken: cancellationToken);

            var metadata = new Dictionary<string, string>
            {
                ["invoiceId"] = request.InvoiceId.ToString(),
                ["source"] = "merchello-payment-link"
            };

            // Merge any additional metadata from request
            if (request.Metadata is not null)
            {
                foreach (var kvp in request.Metadata)
                {
                    metadata[kvp.Key] = kvp.Value;
                }
            }

            // Create the single-use Payment Link with metadata propagated onto the underlying PaymentIntent
            var paymentLinkService = new PaymentLinkService(client);
            var linkOptions = new PaymentLinkCreateOptions
            {
                LineItems =
                [
                    new PaymentLinkLineItemOptions
                    {
                        Price = price.Id,
                        Quantity = 1
                    }
                ],
                Metadata = metadata,
                PaymentIntentData = new PaymentLinkPaymentIntentDataOptions
                {
                    Metadata = metadata,
                    Description = request.Description ?? $"Invoice #{request.InvoiceId}",
                    CaptureMethod = config.IsManualCapture ? CaptureModeManual : null
                },
                Restrictions = new PaymentLinkRestrictionsOptions
                {
                    CompletedSessions = new PaymentLinkRestrictionsCompletedSessionsOptions
                    {
                        Limit = 1
                    }
                },
                AfterCompletion = new PaymentLinkAfterCompletionOptions
                {
                    Type = "hosted_confirmation"
                }
            };

            var paymentLink = await paymentLinkService.CreateAsync(
                linkOptions,
                cancellationToken: cancellationToken);

            return PaymentLinkResult.Created(
                paymentUrl: paymentLink.Url,
                providerLinkId: paymentLink.Id);
        }
        catch (StripeException ex)
        {
            return PaymentLinkResult.Failed(SanitizeStripeError(ex, "Failed to create Stripe payment link."), ex.StripeError?.Code);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Deactivates a Stripe Payment Link by setting Active = false.
    /// The link URL will show an expiration message to customers.
    /// </remarks>
    public override async Task<bool> DeactivatePaymentLinkAsync(
        string providerLinkId,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is null || string.IsNullOrWhiteSpace(providerLinkId))
        {
            return false;
        }

        try
        {
            var client = CreateStripeClient(config);
            await new PaymentLinkService(client).UpdateAsync(
                providerLinkId,
                new PaymentLinkUpdateOptions { Active = false },
                cancellationToken: cancellationToken);
            await ExpireOpenSessionsAsync(client, providerLinkId, cancellationToken);
            return true;
        }
        catch (StripeException ex)
        {
            logger.LogWarning(ex, "Failed to deactivate Stripe Payment Link {PaymentLinkId}.", providerLinkId);
            return false;
        }
    }

    /// <summary>
    /// A customer who has the page of a payment link open could otherwise still pay there.
    /// See https://docs.stripe.com/api/checkout/sessions/expire
    /// </summary>
    private static async Task ExpireOpenSessionsAsync(IStripeClient client, string paymentLinkId, CancellationToken cancellationToken)
    {
        var sessions = new SessionService(client);
        var openSessions = sessions.ListAutoPagingAsync(
            new SessionListOptions { PaymentLink = paymentLinkId, Status = "open", Limit = 100 },
            cancellationToken: cancellationToken);
        await foreach (var session in openSessions)
        {
            try
            {
                await sessions.ExpireAsync(session.Id, cancellationToken: cancellationToken);
            }
            catch (StripeException) when (!cancellationToken.IsCancellationRequested)
            {
                // It may just have been paid or have expired
                if ((await sessions.GetAsync(session.Id, cancellationToken: cancellationToken)).Status == "open")
                {
                    throw;
                }
            }
        }
    }

    // =====================================================
    // Helpers
    // =====================================================

    /// <summary>
    /// Stripe backwards-compatible zero-decimal currencies that must be passed as whole units * 100 (ending in 00).
    /// </summary>
    private static readonly HashSet<string> StripeTwoDecimalWholeUnitCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "UGX", "ISK"
    };

    /// <summary>
    /// Converts a decimal amount to Stripe's smallest currency unit, honoring Stripe-specific
    /// currency rules (UGX/ISK whole units * 100, and 3-decimal currencies rounded to nearest 10 minor units).
    /// </summary>
    internal long ConvertToStripeAmount(decimal amount, string currency)
    {
        var normalized = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
        if (StripeTwoDecimalWholeUnitCurrencies.Contains(normalized))
        {
            var wholeUnits = Math.Round(amount, 0, MidpointRounding.AwayFromZero);
            return decimal.ToInt64(wholeUnits * 100m);
        }

        var minorUnits = _currencyService.ToMinorUnits(amount, normalized);
        if (_currencyService.GetDecimalPlaces(normalized) == 3)
        {
            // Stripe requires three-decimal currencies (BHD, JOD, KWD, OMR, TND) to end in 0
            return decimal.ToInt64(Math.Round(minorUnits / 10m, 0, MidpointRounding.AwayFromZero) * 10m);
        }

        return minorUnits;
    }

    /// <summary>
    /// Converts Stripe's smallest currency unit back to decimal.
    /// Uses USD as safe default if currency is null (handles Stripe special cases and 0/2/3 decimal currencies).
    /// </summary>
    internal decimal ConvertFromStripeAmount(long amount, string? currency)
    {
        var normalized = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
        if (StripeTwoDecimalWholeUnitCurrencies.Contains(normalized))
        {
            return amount / 100m;
        }

        return _currencyService.FromMinorUnits(amount, normalized);
    }

    private async Task<ChargeInfo> TryGetChargeInfoAsync(
        StripeConfig? config,
        string paymentIntentId,
        CancellationToken cancellationToken)
    {
        if (config is null ||
            string.IsNullOrWhiteSpace(paymentIntentId) ||
            !paymentIntentId.StartsWith("pi_", StringComparison.Ordinal))
        {
            return new ChargeInfo(null, null, null, null, null);
        }

        try
        {
            var paymentIntentService = new PaymentIntentService(CreateStripeClient(config));
            var paymentIntent = await paymentIntentService.GetAsync(
                paymentIntentId,
                new PaymentIntentGetOptions
                {
                    Expand = ["latest_charge.balance_transaction"]
                },
                cancellationToken: cancellationToken);

            var charge = paymentIntent.LatestCharge;
            if (charge is null)
            {
                return new ChargeInfo(null, null, null, null, null, paymentIntent);
            }

            // Extract settlement info from expanded balance transaction
            var balance = charge.BalanceTransaction;
            var settlementCurrency = string.IsNullOrWhiteSpace(balance?.Currency)
                ? null
                : balance.Currency.Trim().ToUpperInvariant();
            var settlementExchangeRate = balance?.ExchangeRate;
            var settlementAmount = balance != null && !string.IsNullOrWhiteSpace(settlementCurrency)
                ? ConvertFromStripeAmount(balance.Net, settlementCurrency)
                : (decimal?)null;

            // Extract risk info from charge outcome (Stripe Radar)
            var outcome = charge.Outcome;
            var riskScore = MapStripeRiskScore(outcome?.RiskScore, outcome?.RiskLevel);
            var riskScoreSource = riskScore.HasValue ? "stripe-radar" : null;

            return new ChargeInfo(
                settlementCurrency,
                settlementExchangeRate,
                settlementAmount,
                riskScore,
                riskScoreSource,
                paymentIntent);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (StripeException ex)
        {
            if (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                logger.LogDebug(ex, "Stripe PaymentIntent {PaymentIntentId} was not found during charge enrichment.", paymentIntentId);
            }
            else
            {
                logger.LogWarning(ex, "Failed to enrich charge details for Stripe PaymentIntent {PaymentIntentId}.", paymentIntentId);
            }

            return new ChargeInfo(null, null, null, null, null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unexpected error enriching charge details for Stripe PaymentIntent {PaymentIntentId}.", paymentIntentId);
            return new ChargeInfo(null, null, null, null, null);
        }
    }

    /// <summary>
    /// Maps a refund reason string to Stripe's reason enum.
    /// </summary>
    private static string? MapRefundReason(string? reason)
    {
        if (string.IsNullOrEmpty(reason))
        {
            return null;
        }

        // Stripe accepts: duplicate, fraudulent, requested_by_customer
        return reason.ToLowerInvariant() switch
        {
            "duplicate" => "duplicate",
            "fraud" or "fraudulent" => "fraudulent",
            _ => "requested_by_customer"
        };
    }

    /// <summary>
    /// Maps Stripe Radar risk data to our 0-100 scale.
    /// Uses actual risk_score when available (Radar for Fraud Teams subscription),
    /// otherwise maps risk_level to approximate score.
    /// </summary>
    /// <param name="riskScore">The numeric risk score from Stripe (0-99), requires Radar for Fraud Teams.</param>
    /// <param name="riskLevel">The risk level string from Stripe (normal, elevated, highest).</param>
    /// <returns>Risk score on 0-100 scale, or null if no risk data available.</returns>
    private static decimal? MapStripeRiskScore(long? riskScore, string? riskLevel)
    {
        // If we have the actual numeric score (Radar for Fraud Teams), use it
        // Stripe uses 0-99 scale, we use 0-100, so convert directly with defensive clamp
        if (riskScore.HasValue)
        {
            return Math.Min(riskScore.Value, 100);
        }

        // Otherwise, map the risk_level to approximate scores
        // These levels are always available with Stripe Radar (free)
        return riskLevel?.ToLowerInvariant() switch
        {
            "normal" => 10m,
            "elevated" => 60m,
            "highest" => 90m,
            _ => null
        };
    }

    // =====================================================
    // Vaulted Payments
    // =====================================================

    /// <inheritdoc />
    /// <remarks>
    /// Stripe only accepts <c>setup_future_usage</c> when a PaymentIntent is created or updated server-side (the
    /// browser's confirm call rejects it), so the checkout calls this when the shopper ticks or unticks "save payment
    /// method" after the card form has loaded. The Payment Element then picks the change up with
    /// <c>elements.fetchUpdates()</c> and keeps whatever has been typed.
    /// </remarks>
    public async Task<PaymentSessionVaultUpdateResult> UpdatePaymentSessionVaultAsync(
        PaymentSessionVaultUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        // SetupIntents always save the payment method for off-session use ($0 trial / subscription setup).
        if (!string.IsNullOrWhiteSpace(request.SessionId) &&
            request.SessionId.StartsWith("seti_", StringComparison.Ordinal))
        {
            return request.SavePaymentMethod
                ? PaymentSessionVaultUpdateResult.Succeeded()
                : PaymentSessionVaultUpdateResult.Failed("A payment method must be saved to start a subscription trial.");
        }

        // Only PaymentIntent-backed sessions (Payment Element / Card Elements) can be updated in place.
        if (string.IsNullOrWhiteSpace(request.SessionId) ||
            !request.SessionId.StartsWith("pi_", StringComparison.Ordinal))
        {
            return PaymentSessionVaultUpdateResult.Failed("This payment session cannot be updated in place.");
        }

        if (request.InvoiceId == Guid.Empty)
        {
            return PaymentSessionVaultUpdateResult.Failed("InvoiceId is required.");
        }

        var config = _config;
        if (config is null)
        {
            return PaymentSessionVaultUpdateResult.Failed("Stripe is not configured. Please add your API keys.");
        }

        try
        {
            var client = CreateStripeClient(config);
            var paymentIntentService = new PaymentIntentService(client);
            var paymentIntent = await paymentIntentService.GetAsync(request.SessionId, cancellationToken: cancellationToken);

            // Never touch a PaymentIntent that was created for a different invoice.
            var belongsToInvoice =
                paymentIntent.Metadata != null &&
                paymentIntent.Metadata.TryGetValue("invoiceId", out var intentInvoiceId) &&
                Guid.TryParse(intentInvoiceId, out var parsedInvoiceId) &&
                parsedInvoiceId == request.InvoiceId;
            if (!belongsToInvoice)
            {
                return PaymentSessionVaultUpdateResult.Failed("PaymentIntent belongs to a different invoice.");
            }

            if (paymentIntent.Status is not ("requires_payment_method" or "requires_confirmation"))
            {
                return PaymentSessionVaultUpdateResult.Failed("This payment can no longer be changed.");
            }

            var options = new PaymentIntentUpdateOptions();
            if (request.SavePaymentMethod)
            {
                options.SetupFutureUsage = "off_session";
                if (request.CustomerId is { } customerId &&
                    customerId != Guid.Empty &&
                    !string.IsNullOrWhiteSpace(request.CustomerEmail))
                {
                    var isForOrder = OrderPaymentMethod.IsForOrder(customerId, request.InvoiceId);
                    options.Customer = await GetOrCreateStripeCustomerAsync(
                        client,
                        customerId,
                        request.CustomerEmail,
                        request.CustomerName,
                        cancellationToken,
                        isForOrder);
                    if (isForOrder || IsKeptForOrder(paymentIntent.Metadata))
                    {
                        // An empty value removes the key
                        options.Metadata = new Dictionary<string, string> { [KeptForMetadataKey] = isForOrder ? KeptForOrder : string.Empty };
                    }
                }
            }
            else
            {
                // An empty value clears setup_future_usage, so the card is not stored against the shopper's wishes.
                options.SetupFutureUsage = string.Empty;
            }

            await paymentIntentService.UpdateAsync(paymentIntent.Id, options, cancellationToken: cancellationToken);
            return PaymentSessionVaultUpdateResult.Succeeded();
        }
        catch (StripeException ex)
        {
            logger.LogWarning(ex, "Failed to update save-payment-method on Stripe PaymentIntent {PaymentIntentId}", request.SessionId);
            return PaymentSessionVaultUpdateResult.Failed(SanitizeStripeError(ex, "Unable to update the payment session."));
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Creates a Stripe SetupIntent for saving a payment method without charging.
    /// Uses the SetupIntents API: https://docs.stripe.com/api/setup_intents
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

        var config = _config;
        if (config is null)
        {
            return VaultSetupResult.Failed("Stripe is not configured. Please add your API keys.");
        }

        try
        {
            var client = CreateStripeClient(config);

            // First, get or create a Stripe Customer for this Merchello customer
            var stripeCustomerId = await GetOrCreateStripeCustomerAsync(
                client,
                request.CustomerId,
                request.CustomerEmail,
                request.CustomerName,
                cancellationToken);

            // Create a SetupIntent for saving the payment method
            var setupIntentService = new SetupIntentService(client);
            var options = new SetupIntentCreateOptions
            {
                Customer = stripeCustomerId,
                AllowedPaymentMethodTypes = ["card"],
                Usage = "off_session", // Important: enables off-session charges
                Metadata = new Dictionary<string, string>
                {
                    ["merchelloCustomerId"] = request.CustomerId.ToString(),
                    ["source"] = "merchello-vault"
                }
            };

            var setupIntent = await setupIntentService.CreateAsync(options, cancellationToken: cancellationToken);

            return new VaultSetupResult
            {
                Success = true,
                SetupSessionId = setupIntent.Id,
                ClientSecret = setupIntent.ClientSecret,
                ProviderCustomerId = stripeCustomerId,
                SdkConfig = new Dictionary<string, object>
                {
                    ["publishableKey"] = config.PublishableKey ?? string.Empty,
                    ["jsSdkUrl"] = StripeJsSdkUrl,
                    ["returnUrl"] = request.ReturnUrl ?? string.Empty
                }
            };
        }
        catch (StripeException ex)
        {
            return VaultSetupResult.Failed(SanitizeStripeError(ex, "Failed to initialize saved payment method setup."));
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Confirms a SetupIntent and retrieves the saved payment method details.
    /// The SetupIntent should have been confirmed client-side via stripe.confirmCardSetup().
    /// </remarks>
    public override async Task<VaultConfirmResult> ConfirmVaultSetupAsync(
        VaultConfirmRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.CustomerId == Guid.Empty)
        {
            return VaultConfirmResult.Failed("CustomerId is required.");
        }

        if (string.IsNullOrWhiteSpace(request.SetupSessionId))
        {
            return VaultConfirmResult.Failed("SetupSessionId is required.");
        }

        var config = _config;
        if (config is null)
        {
            return VaultConfirmResult.Failed("Stripe is not configured.");
        }

        try
        {
            // Retrieve the SetupIntent to validate ownership and retrieve the payment method
            var setupIntentService = new SetupIntentService(CreateStripeClient(config));
            var setupIntent = await setupIntentService.GetAsync(
                request.SetupSessionId,
                new SetupIntentGetOptions { Expand = ["payment_method"] },
                cancellationToken: cancellationToken);

            // Fail closed on customer ownership mismatch (prevents SetupIntent IDOR)
            if (setupIntent.Metadata == null ||
                !setupIntent.Metadata.TryGetValue("merchelloCustomerId", out var metadataCustomerId) ||
                !Guid.TryParse(metadataCustomerId, out var parsedCustomerId) ||
                parsedCustomerId != request.CustomerId)
            {
                logger.LogWarning(
                    "Stripe SetupIntent {SetupIntentId} customer mismatch. Expected {ExpectedCustomerId}.",
                    setupIntent.Id, request.CustomerId);
                return VaultConfirmResult.Failed("SetupIntent does not belong to this customer.");
            }

            if (!string.IsNullOrWhiteSpace(request.ProviderCustomerId) &&
                !string.Equals(setupIntent.CustomerId, request.ProviderCustomerId, StringComparison.Ordinal))
            {
                logger.LogWarning(
                    "Stripe SetupIntent {SetupIntentId} provider customer mismatch. Expected {ExpectedProviderCustomerId}, got {ActualProviderCustomerId}.",
                    setupIntent.Id, request.ProviderCustomerId, setupIntent.CustomerId);
                return VaultConfirmResult.Failed("SetupIntent does not belong to this Stripe customer.");
            }

            // If not confirmed yet and a payment method was provided (test flow), confirm server-side
            if (setupIntent.Status != "succeeded" && !string.IsNullOrWhiteSpace(request.PaymentMethodToken))
            {
                setupIntent = await setupIntentService.ConfirmAsync(
                    request.SetupSessionId,
                    new SetupIntentConfirmOptions
                    {
                        PaymentMethod = request.PaymentMethodToken
                    },
                    cancellationToken: cancellationToken);

                // Ensure payment method details are expanded
                if (setupIntent.PaymentMethod is null && !string.IsNullOrEmpty(setupIntent.PaymentMethodId))
                {
                    setupIntent = await setupIntentService.GetAsync(
                        request.SetupSessionId,
                        new SetupIntentGetOptions { Expand = ["payment_method"] },
                        cancellationToken: cancellationToken);
                }
            }

            if (setupIntent.Status != "succeeded")
            {
                return VaultConfirmResult.Failed($"SetupIntent not completed. Status: {setupIntent.Status}");
            }

            var paymentMethod = setupIntent.PaymentMethod;
            if (paymentMethod is null)
            {
                return VaultConfirmResult.Failed("No payment method attached to SetupIntent.");
            }

            var card = paymentMethod.Card;

            return new VaultConfirmResult
            {
                Success = true,
                ProviderMethodId = paymentMethod.Id,
                ProviderCustomerId = setupIntent.CustomerId,
                MethodType = card != null ? SavedPaymentMethodType.Card : SavedPaymentMethodType.Other,
                CardBrand = card?.Brand,
                Last4 = card?.Last4,
                ExpiryMonth = (int?)card?.ExpMonth,
                ExpiryYear = (int?)card?.ExpYear,
                DisplayLabel = card != null
                    ? $"{FormatCardBrand(card.Brand)} ending in {card.Last4}"
                    : paymentMethod.Type ?? "Saved payment method",
                ExtendedData = card == null
                    ? null
                    : new Dictionary<string, object>
                    {
                        ["fingerprint"] = card.Fingerprint ?? string.Empty,
                        ["funding"] = card.Funding ?? string.Empty,
                        ["country"] = card.Country ?? string.Empty
                    }
            };
        }
        catch (StripeException ex)
        {
            return VaultConfirmResult.Failed(SanitizeStripeError(ex, "Failed to confirm saved payment method."));
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Charges a saved payment method off-session using the PaymentIntents API.
    /// Uses off-session confirmation: https://docs.stripe.com/payments/save-and-reuse
    /// </remarks>
    public override async Task<PaymentResult> ChargeVaultedMethodAsync(
        ChargeVaultedMethodRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderMethodId))
        {
            return PaymentResult.Failed("ProviderMethodId is required.");
        }

        if (string.IsNullOrWhiteSpace(request.ProviderCustomerId))
        {
            return PaymentResult.Failed("ProviderCustomerId is required for Stripe vaulted charges.");
        }

        if (request.Amount <= 0)
        {
            return PaymentResult.Failed("Amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.CurrencyCode))
        {
            return PaymentResult.Failed("CurrencyCode is required.");
        }

        var config = _config;
        if (config is null)
        {
            return PaymentResult.Failed("Stripe is not configured.");
        }

        var paymentIntentService = new PaymentIntentService(CreateStripeClient(config));
        var expectedMinorUnits = ConvertToStripeAmount(request.Amount, request.CurrencyCode);
        try
        {
            PaymentIntent? paymentIntent;

            if (!string.IsNullOrWhiteSpace(request.ConfirmedPaymentIntentId) &&
                request.ConfirmedPaymentIntentId.StartsWith("pi_", StringComparison.Ordinal))
            {
                // Verify an on-session 3DS / SCA confirmed PaymentIntent belonging to this customer & invoice
                paymentIntent = await paymentIntentService.GetAsync(
                    request.ConfirmedPaymentIntentId,
                    cancellationToken: cancellationToken);

                if (string.IsNullOrEmpty(paymentIntent.CustomerId))
                {
                    return PaymentMismatch.CreateWithoutReference(!IsMoneyTaken(paymentIntent), paymentIntent.Id);
                }

                if (!string.Equals(paymentIntent.CustomerId, request.ProviderCustomerId, StringComparison.Ordinal))
                {
                    return PaymentResult.Failed(
                        "PaymentIntent does not belong to this customer.",
                        "customer_mismatch");
                }

                var intentInvoiceId = paymentIntent.Metadata?.GetValueOrDefault("invoiceId");
                if (string.IsNullOrWhiteSpace(intentInvoiceId))
                {
                    return PaymentMismatch.CreateWithoutReference(!IsMoneyTaken(paymentIntent), paymentIntent.Id);
                }

                if (!Guid.TryParse(intentInvoiceId, out var parsedInvoiceId) || parsedInvoiceId != request.InvoiceId)
                {
                    return PaymentResult.Failed(
                        "PaymentIntent does not belong to this invoice.",
                        "invoice_mismatch");
                }

                if (paymentIntent.Amount != expectedMinorUnits)
                {
                    return PaymentMismatch.Create(
                        IsMoneyTaken(paymentIntent),
                        "PaymentIntent amount does not match invoice amount.",
                        "amount_mismatch",
                        paymentIntent.Id);
                }
            }
            else
            {
                var metadata = new Dictionary<string, string>();
                if (request.Metadata is not null)
                {
                    foreach (var kvp in request.Metadata)
                    {
                        metadata[kvp.Key] = kvp.Value;
                    }
                }

                metadata["invoiceId"] = request.InvoiceId.ToString();
                metadata["merchelloCustomerId"] = request.CustomerId.ToString();
                metadata["source"] = "merchello-vaulted";

                var options = new PaymentIntentCreateOptions
                {
                    Amount = expectedMinorUnits,
                    Currency = request.CurrencyCode.ToLowerInvariant(),
                    Customer = request.ProviderCustomerId,
                    PaymentMethod = request.ProviderMethodId,
                    CaptureMethod = config.IsManualCapture ? CaptureModeManual : null,
                    OffSession = true, // Critical for off-session charges
                    Confirm = true,    // Immediately confirm the payment
                    Description = request.Description ?? $"Invoice #{request.InvoiceId}",
                    Metadata = metadata
                };

                var charges = new PaymentIntentService(CreateMoneyClient(config));
                var sent = await CreateWithKeyAsync(
                    metadata,
                    GetKeyOrNew(request.IdempotencyKey),
                    requestOptions => charges.CreateAsync(options, requestOptions, cancellationToken),
                    cancellationToken);
                // A repeated answer is from back then. The payment may have failed, been refunded or been completed since.
                paymentIntent = !IsRepeated(sent)
                    ? sent
                    : await LookUpAsync<PaymentIntent>(async () => await paymentIntentService.GetAsync(
                        sent.Id,
                        new PaymentIntentGetOptions { Expand = ["latest_charge"] },
                        cancellationToken: cancellationToken));
                if (paymentIntent == null)
                {
                    return new PaymentResult
                    {
                        Success = false,
                        Status = PaymentResultStatus.Failed,
                        ErrorMessage = "Stripe knows this payment, but could not say what became of it.",
                        TransactionId = sent.Id,
                        IsTransientFailure = true
                    };
                }
            }

            return await ToVaultedPaymentResultAsync(config, request, paymentIntent, expectedMinorUnits, cancellationToken);
        }
        catch (StripeException ex)
        {
            // Handle authentication required errors specially, surfacing PaymentIntent ClientSecret for on-session SCA/3DS recovery
            if (ex.StripeError?.Code == "authentication_required")
            {
                var failedPi = ex.StripeError.PaymentIntent;
                return new PaymentResult
                {
                    Success = false,
                    Status = PaymentResultStatus.RequiresAction,
                    TransactionId = failedPi?.Id,
                    ErrorMessage = "This payment requires additional authentication. Customer must complete payment on-session.",
                    ErrorCode = ex.StripeError.Code,
                    ActionRequired = !string.IsNullOrWhiteSpace(failedPi?.ClientSecret)
                        ? new PaymentActionRequired
                        {
                            Type = "3ds_challenge",
                            ClientSecret = failedPi.ClientSecret,
                            ChallengeData = new Dictionary<string, string?>
                            {
                                ["clientSecret"] = failedPi.ClientSecret,
                                ["paymentIntentId"] = failedPi.Id,
                                ["publishableKey"] = config.PublishableKey,
                                ["providerAlias"] = "stripe"
                            }
                        }
                        : null
                };
            }

            if (string.IsNullOrWhiteSpace(request.ConfirmedPaymentIntentId) && (IsKeyReused(ex) || (int)ex.HttpStatusCode >= 500))
            {
                return await SettleFirstPaymentAsync(config, paymentIntentService, request, expectedMinorUnits, ex, cancellationToken);
            }

            return FromStripeException(ex, createsCharge: string.IsNullOrWhiteSpace(request.ConfirmedPaymentIntentId));
        }
        catch (Exception ex) when (HasNoClearAnswer(ex, cancellationToken))
        {
            logger.LogWarning(ex, "The connection to Stripe was lost during a saved card payment for invoice {InvoiceId}.", request.InvoiceId);
            return PaymentResult.TransientFailure("Stripe gave no clear answer to this payment.");
        }
    }

    private async Task<PaymentResult> ToVaultedPaymentResultAsync(
        StripeConfig config,
        ChargeVaultedMethodRequest request,
        PaymentIntent paymentIntent,
        long expectedMinorUnits,
        CancellationToken cancellationToken)
    {
        if (paymentIntent.Status is "requires_payment_method" or "canceled")
        {
            return NotPaid($"Payment failed with status: {paymentIntent.Status}", paymentIntent);
        }

        if (!string.IsNullOrWhiteSpace(paymentIntent.Currency) &&
            !string.Equals(paymentIntent.Currency, request.CurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return PaymentMismatch.Create(
                IsMoneyTaken(paymentIntent),
                $"Stripe PaymentIntent currency ({paymentIntent.Currency.ToUpperInvariant()}) did not match requested currency ({request.CurrencyCode.ToUpperInvariant()}).",
                "currency_mismatch",
                paymentIntent.Id);
        }

        if (paymentIntent.Status == "succeeded")
        {
            if (expectedMinorUnits > 0 && paymentIntent.AmountReceived < expectedMinorUnits)
            {
                logger.LogWarning(
                    "Stripe vaulted PaymentIntent {PaymentIntentId} received amount {AmountReceived} is less than expected {ExpectedMinorUnits}.",
                    paymentIntent.Id, paymentIntent.AmountReceived, expectedMinorUnits);
                return PaymentMismatch.Create(
                    isMoneyTaken: true,
                    "PaymentIntent received amount is less than expected invoice amount.",
                    "amount_mismatch",
                    paymentIntent.Id);
            }

            var receivedMinorUnits = paymentIntent.AmountReceived > 0
                ? paymentIntent.AmountReceived
                : paymentIntent.Amount;
            var chargeInfo = await TryGetChargeInfoAsync(config, paymentIntent.Id, cancellationToken);
            var current = chargeInfo.PaymentIntent ?? paymentIntent;
            var refunds = await GetRefundsAsync(CreateStripeClient(config), current.LatestCharge, cancellationToken);
            if (FindReasonNotToRecord(current, current.LatestCharge, refunds) is { } notPaid)
            {
                return notPaid;
            }

            return new PaymentResult
            {
                Success = true,
                TransactionId = paymentIntent.Id,
                Amount = ConvertFromStripeAmount(receivedMinorUnits, paymentIntent.Currency),
                Status = PaymentResultStatus.Completed,
                SettlementCurrency = chargeInfo.SettlementCurrency,
                SettlementExchangeRate = chargeInfo.SettlementExchangeRate,
                SettlementAmount = chargeInfo.SettlementAmount,
                RiskScore = chargeInfo.RiskScore,
                RiskScoreSource = chargeInfo.RiskScoreSource,
                Refunds = refunds
            };
        }

        return paymentIntent.Status switch
        {
            "requires_capture" => PaymentResult.Authorized(
                paymentIntent.Id,
                ConvertFromStripeAmount(paymentIntent.Amount, paymentIntent.Currency)),
            "processing" => PaymentResult.Pending(
                paymentIntent.Id,
                ConvertFromStripeAmount(paymentIntent.Amount, paymentIntent.Currency)),
            "requires_action" => new PaymentResult
            {
                Success = false,
                Status = PaymentResultStatus.RequiresAction,
                TransactionId = paymentIntent.Id,
                ErrorMessage = "Payment requires additional authentication. Customer must complete payment on-session.",
                ActionRequired = !string.IsNullOrWhiteSpace(paymentIntent.ClientSecret)
                    ? new PaymentActionRequired
                    {
                        Type = "3ds_challenge",
                        ClientSecret = paymentIntent.ClientSecret,
                        ChallengeData = new Dictionary<string, string?>
                        {
                            ["clientSecret"] = paymentIntent.ClientSecret,
                            ["paymentIntentId"] = paymentIntent.Id,
                            ["publishableKey"] = config.PublishableKey,
                            ["providerAlias"] = "stripe"
                        }
                    }
                    : null
            },
            _ => PaymentResult.Failed($"Payment failed with status: {paymentIntent.Status}")
        };
    }

    /// <summary>
    /// Sends a request with its idempotency key, and the key in the metadata so that it can be found later. An earlier
    /// version of Merchello did not send that metadata. Stripe then refuses the key as used with other details, so the
    /// request is sent once more as that version sent it: with a known key, Stripe charges nothing and repeats its answer.
    /// See https://docs.stripe.com/api/idempotent_requests
    /// </summary>
    private async Task<T> CreateWithKeyAsync<T>(
        Dictionary<string, string> metadata,
        string idempotencyKey,
        Func<RequestOptions, Task<T>> createAsync,
        CancellationToken cancellationToken)
    {
        metadata[IdempotencyKeyMetadataKey] = idempotencyKey;
        try
        {
            return await SendMoneyRequestAsync(() => createAsync(new RequestOptions { IdempotencyKey = idempotencyKey }), cancellationToken);
        }
        catch (StripeException reused) when (IsKeyReused(reused))
        {
            metadata.Remove(IdempotencyKeyMetadataKey);
            try
            {
                return await SendMoneyRequestAsync(() => createAsync(new RequestOptions { IdempotencyKey = idempotencyKey }), cancellationToken);
            }
            catch (StripeException ex) when (!IsRefusedByBank(ex) && !IsKeyReused(ex))
            {
                // Stripe knows the key, so there was a first request, and this error says nothing about it
                logger.LogWarning(ex, "Stripe gave no answer about the first request with a reused idempotency key.");
                ExceptionDispatchInfo.Throw(reused);
                throw;
            }
        }
    }

    /// <summary>
    /// Whether Stripe did nothing for this request but repeat an earlier answer.
    /// See https://docs.stripe.com/error-low-level
    /// </summary>
    private static bool IsRepeated(StripeEntity entity) =>
        entity.StripeResponse?.Headers.TryGetValues("Idempotent-Replayed", out var values) == true &&
        values.Contains("true", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A payment that once succeeded pays for nothing when its money has been given back, or is being claimed back.
    /// </summary>
    private static PaymentResult? FindReasonNotToRecord(PaymentIntent paymentIntent, Charge? charge, IReadOnlyList<WebhookRefundEntry>? refunds)
    {
        if (paymentIntent.Status == "canceled")
        {
            return NotPaid("Payment was cancelled.", paymentIntent);
        }

        if (charge?.Refunded == true)
        {
            return NotPaid("Your earlier payment was refunded. Please pay again.", paymentIntent, refunds);
        }

        // Refunds that cannot be listed, or a dispute, are for staff to sort out
        return charge is { Disputed: true } or { AmountRefunded: > 0 } && (charge.Disputed || refunds is not { Count: > 0 })
            ? new PaymentResult
            {
                Success = false,
                Status = PaymentResultStatus.Failed,
                ErrorMessage = "The payment was taken, but it was disputed or partly refunded since.",
                TransactionId = paymentIntent.Id,
                GatewayReference = paymentIntent.Id,
                IsTransientFailure = true,
                NeedsSettlement = charge.Disputed
            }
            : null;
    }

    private static PaymentResult NotPaid(string message, PaymentIntent paymentIntent, IReadOnlyList<WebhookRefundEntry>? refunds = null) => new()
    {
        Success = false,
        Status = PaymentResultStatus.Failed,
        ErrorMessage = message,
        ErrorCode = paymentIntent.Status,
        TransactionId = paymentIntent.Id,
        IsDefinitive = true,
        Refunds = refunds
    };

    /// <summary>
    /// The refunds of a charge, or null when it has none or Stripe could not list them.
    /// </summary>
    private async Task<IReadOnlyList<WebhookRefundEntry>?> GetRefundsAsync(StripeClient client, Charge? charge, CancellationToken cancellationToken)
    {
        if (charge is not { AmountRefunded: > 0 })
        {
            return null;
        }

        var refunds = await LookUpAsync(async () => await new RefundService(client).ListAsync(
            new RefundListOptions { Charge = charge.Id, Limit = 100 },
            cancellationToken: cancellationToken));
        return refunds?.Data
            .Where(r => r.Status is not ("failed" or "canceled"))
            .Select(r => new WebhookRefundEntry
            {
                TransactionId = r.Id,
                Amount = ConvertFromStripeAmount(r.Amount, r.Currency),
                CurrencyCode = r.Currency,
                Reason = r.Reason
            })
            .ToList();
    }

    /// <summary>
    /// Asks Stripe what became of the first payment with this idempotency key. Stripe repeats a server error for a key it
    /// knows, and refuses a key that comes with other details, so sending the payment again gives no answer.
    /// See https://docs.stripe.com/error-low-level#content-errors
    /// </summary>
    private async Task<PaymentResult> SettleFirstPaymentAsync(
        StripeConfig config,
        PaymentIntentService paymentIntents,
        ChargeVaultedMethodRequest request,
        long expectedMinorUnits,
        StripeException error,
        CancellationToken cancellationToken)
    {
        var isKeyReused = IsKeyReused(error);
        var first = await FindPaymentByKeyAsync(paymentIntents, request, cancellationToken);
        if (isKeyReused && first?.Status is "requires_action" or "requires_confirmation" or "requires_payment_method")
        {
            // It took no money, but an open 3D Secure window could still complete it. Once cancelled it cannot.
            first = await LookUpAsync(() => paymentIntents.CancelAsync(first.Id, cancellationToken: cancellationToken)) ?? first;
        }

        if (isKeyReused && (first?.Status is "requires_payment_method" or "canceled" || first?.LatestCharge?.Refunded == true))
        {
            return new PaymentResult
            {
                Success = false,
                Status = PaymentResultStatus.Failed,
                ErrorMessage = "Your earlier payment didn't go through, and you haven't been charged now. Please try again.",
                ErrorCode = "earlier_payment_failed",
                TransactionId = first.Id,
                IsDefinitive = true
            };
        }

        if (first != null && IsPaymentFor(first, request, expectedMinorUnits))
        {
            logger.LogInformation(
                "Stripe payment {PaymentIntentId} already exists for this idempotency key. It now pays for invoice {InvoiceId}.",
                first.Id,
                request.InvoiceId);
            await LookUpAsync(() => paymentIntents.UpdateAsync(
                first.Id,
                new PaymentIntentUpdateOptions { Metadata = new Dictionary<string, string> { ["invoiceId"] = request.InvoiceId.ToString() } },
                cancellationToken: cancellationToken));
            return await ToVaultedPaymentResultAsync(config, request, first, expectedMinorUnits, cancellationToken);
        }

        return new PaymentResult
        {
            Success = false,
            Status = PaymentResultStatus.Failed,
            ErrorMessage = SanitizeStripeError(error),
            ErrorCode = error.StripeError?.Code ?? error.StripeError?.Type,
            GatewayReference = first?.Id,
            IsTransientFailure = true,
            NeedsSettlement = isKeyReused
        };
    }

    private static bool IsPaymentFor(PaymentIntent payment, ChargeVaultedMethodRequest request, long expectedMinorUnits) =>
        payment.Status is "succeeded" or "requires_capture" or "processing" &&
        payment.Amount == expectedMinorUnits &&
        (payment.Status != "succeeded" || payment.AmountReceived >= expectedMinorUnits) &&
        string.Equals(payment.Currency, request.CurrencyCode, StringComparison.OrdinalIgnoreCase) &&
        payment.LatestCharge is not ({ AmountRefunded: > 0 } or { Disputed: true });

    /// <summary>
    /// Uses the list and not the search, because search results can lag behind.
    /// See https://docs.stripe.com/search#data-freshness
    /// </summary>
    private async Task<PaymentIntent?> FindPaymentByKeyAsync(
        PaymentIntentService paymentIntents,
        ChargeVaultedMethodRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.IdempotencyKey))
        {
            return null;
        }

        return await LookUpAsync(async () => await paymentIntents
            .ListAutoPagingAsync(
                new PaymentIntentListOptions
                {
                    Customer = request.ProviderCustomerId,
                    Created = new DateRangeOptions { GreaterThanOrEqual = DateTime.UtcNow - KeyLookUpWindow },
                    Limit = 100,
                    Expand = ["data.latest_charge"]
                },
                cancellationToken: cancellationToken)
            .FirstOrDefaultAsync(p => HasIdempotencyKey(p.Metadata, request.IdempotencyKey), cancellationToken));
    }

    private static string GetKeyOrNew(string? idempotencyKey) =>
        string.IsNullOrEmpty(idempotencyKey) ? Guid.NewGuid().ToString("N") : idempotencyKey;

    private static bool HasIdempotencyKey(Dictionary<string, string>? metadata, string idempotencyKey) =>
        metadata != null &&
        metadata.TryGetValue(IdempotencyKeyMetadataKey, out var key) &&
        string.Equals(key, idempotencyKey, StringComparison.Ordinal);

    /// <summary>
    /// A follow-up call after an unclear answer. When it fails too, the outcome simply stays unknown.
    /// </summary>
    private async Task<T?> LookUpAsync<T>(Func<Task<T?>> lookUp)
        where T : class
    {
        try
        {
            return await lookUp();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Stripe could not tell what became of an earlier request.");
            return null;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Detaches a payment method from a Stripe customer.
    /// See: https://docs.stripe.com/api/payment_methods/detach
    /// </remarks>
    public override async Task<bool> DeleteVaultedMethodAsync(
        string providerMethodId,
        string? providerCustomerId = null,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is null || string.IsNullOrWhiteSpace(providerMethodId))
        {
            return false;
        }

        try
        {
            var paymentMethodService = new PaymentMethodService(CreateStripeClient(config));
            await paymentMethodService.DetachAsync(providerMethodId, cancellationToken: cancellationToken);
            return true;
        }
        catch (StripeException ex)
        {
            logger.LogWarning(ex, "Failed to detach Stripe PaymentMethod {PaymentMethodId}.", providerMethodId);
            return false;
        }
    }

    /// <summary>
    /// Gets or creates a Stripe Customer for the given Merchello customer, or for one order.
    /// A Stripe customer without our ID is never used because its email address matches: anybody can type an address, and
    /// Stripe may show the cards it keeps.
    /// </summary>
    private async Task<string> GetOrCreateStripeCustomerAsync(
        StripeClient client,
        Guid ownerId,
        string email,
        string? name,
        CancellationToken cancellationToken,
        bool isForOrder = false)
    {
        var customerService = new CustomerService(client);
        var ownerKey = isForOrder ? OrderMetadataKey : CustomerMetadataKey;

        // Search for existing customer by our ID in metadata
        var searchResults = await customerService.SearchAsync(new CustomerSearchOptions
        {
            Query = $"metadata['{ownerKey}']:'{ownerId}'"
        }, cancellationToken: cancellationToken);

        var matchedByMetadata = searchResults.Data.FirstOrDefault(c => c.Deleted != true);
        if (matchedByMetadata is not null)
        {
            return matchedByMetadata.Id;
        }

        // Stripe's search can be a minute behind, a list is not
        var emailCustomers = await customerService.ListAsync(new CustomerListOptions
        {
            Email = email,
            Limit = 10
        }, cancellationToken: cancellationToken);

        var matchedByEmail = emailCustomers.Data.FirstOrDefault(c =>
            c.Deleted != true &&
            Guid.TryParse(c.Metadata?.GetValueOrDefault(ownerKey), out var existingOwnerId) &&
            existingOwnerId == ownerId);
        if (matchedByEmail is not null)
        {
            return matchedByEmail.Id;
        }

        // Create new customer
        var newCustomer = await customerService.CreateAsync(new CustomerCreateOptions
        {
            Email = email,
            Name = name,
            Metadata = new Dictionary<string, string>
            {
                [ownerKey] = ownerId.ToString(),
                ["source"] = "merchello"
            }
        }, cancellationToken: cancellationToken);

        return newCustomer.Id;
    }

    /// <summary>
    /// Resolves or creates a Stripe customer for checkout PaymentIntent vaulting.
    /// </summary>
    private async Task<string?> TryGetOrCreateStripeCustomerForPaymentAsync(
        StripeClient client,
        PaymentRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.CustomerEmail))
        {
            return null;
        }

        if (request.CustomerId.HasValue && request.CustomerId.Value != Guid.Empty)
        {
            return await GetOrCreateStripeCustomerAsync(
                client,
                request.CustomerId.Value,
                request.CustomerEmail,
                request.CustomerName,
                cancellationToken,
                OrderPaymentMethod.IsForOrder(request.CustomerId, request.InvoiceId));
        }

        // Nobody says whose it is, so it is always a new one
        var customerService = new CustomerService(client);
        var newCustomer = await customerService.CreateAsync(new CustomerCreateOptions
        {
            Email = request.CustomerEmail,
            Name = request.CustomerName,
            Metadata = new Dictionary<string, string>
            {
                ["source"] = "merchello"
            }
        }, cancellationToken: cancellationToken);

        return newCustomer.Id;
    }

    /// <summary>
    /// Format a card brand for display.
    /// </summary>
    private static string FormatCardBrand(string? brand) => brand?.ToLowerInvariant() switch
    {
        "visa" => "Visa",
        "mastercard" => "Mastercard",
        "amex" or "american_express" => "American Express",
        "discover" => "Discover",
        "diners" or "diners_club" => "Diners Club",
        "jcb" => "JCB",
        "unionpay" => "UnionPay",
        _ => brand ?? "Card"
    };

    // =========================================================================
    // ISubscriptionPaymentProvider (Stripe Billing — Milestone P5.1)
    // =========================================================================

    public SubscriptionProviderCapabilities SubscriptionCapabilities { get; } = new()
    {
        SupportsSubscriptions = true,
        SupportsPause = true,
        SupportsQuantityChange = true,
        SupportsCustomerPortal = true,
        SupportsTrialPeriods = true,
        SupportsCancelAtPeriodEnd = true,
        SupportsSkipNextBilling = true,
        SupportsPaymentMethodChange = true,
        SupportsRenewalShipping = true,
        SupportsSafeCreateRetry = true
    };

    public async Task<ProviderSubscriptionResult> CreateSubscriptionAsync(
        CreateProviderSubscriptionRequest request,
        CancellationToken ct = default)
    {
        var config = _config;
        if (config is null)
        {
            return ProviderSubscriptionResult.Failed("Stripe is not configured.");
        }

        try
        {
            var client = CreateStripeClient(config);
            var customerId = !string.IsNullOrWhiteSpace(request.ProviderCustomerId)
                ? request.ProviderCustomerId
                : await GetOrCreateStripeCustomerAsync(client, request.CustomerId, request.CustomerEmail, request.CustomerName, ct);

            var subIdempotencyKey = request.Metadata.TryGetValue("idempotencyKey", out var explicitKey) && !string.IsNullOrWhiteSpace(explicitKey)
                ? explicitKey
                : request.Metadata.TryGetValue("invoiceId", out var invoiceKey) && !string.IsNullOrWhiteSpace(invoiceKey)
                    ? $"sub-create-{invoiceKey}-{request.ProductId:N}"
                    : $"sub-create-{request.CustomerId:N}-{request.ProductId:N}-{Guid.NewGuid():N}";
            var subService = new global::Stripe.SubscriptionService(client);

            SubscriptionItemOptions itemOption;
            if (!string.IsNullOrWhiteSpace(request.ProviderPlanId))
            {
                itemOption = new SubscriptionItemOptions { Price = request.ProviderPlanId, Quantity = Math.Max(1, request.Quantity) };
            }
            else
            {
                var deterministicProductId = $"merchello_prod_{request.ProductId:N}";
                var productSvc = new global::Stripe.ProductService(client);
                global::Stripe.Product stripeProduct;
                try
                {
                    stripeProduct = await productSvc.GetAsync(deterministicProductId, cancellationToken: ct);
                }
                catch (StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound ||
                                                 string.Equals(ex.StripeError?.Code, "resource_missing", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        stripeProduct = await productSvc.CreateAsync(
                            new global::Stripe.ProductCreateOptions
                            {
                                Id = deterministicProductId,
                                Name = request.PlanName
                            },
                            new RequestOptions { IdempotencyKey = $"prod-create-{deterministicProductId}" },
                            cancellationToken: ct);
                    }
                    catch (StripeException createEx) when (IsKeyReused(createEx) || string.Equals(createEx.StripeError?.Code, "resource_already_exists", StringComparison.OrdinalIgnoreCase))
                    {
                        stripeProduct = await productSvc.GetAsync(deterministicProductId, cancellationToken: ct);
                    }
                }

                var billsShipping = request.ShippingAmount is > 0m;
                itemOption = new SubscriptionItemOptions
                {
                    Quantity = billsShipping ? 1 : Math.Max(1, request.Quantity),
                    PriceData = CreateRecurringPriceData(
                        stripeProduct.Id,
                        billsShipping ? request.RenewalTotal : request.UnitAmount,
                        request.CurrencyCode,
                        request.BillingInterval,
                        request.BillingIntervalCount)
                };
            }

            // Resolve a default payment method for Stripe Redirect checkouts where SetupFutureUsage attached a card
            // to the Stripe Customer without passing an explicit ProviderPaymentMethodId on the request.
            var effectiveDefaultPaymentMethodId = string.IsNullOrWhiteSpace(request.ProviderPaymentMethodId)
                ? await TryResolveCustomerDefaultPaymentMethodAsync(client, customerId, ct)
                : request.ProviderPaymentMethodId;

            var normalizedFirstBillingUtc = request.FirstBillingDateUtc.HasValue
                ? NormalizeToUtc(request.FirstBillingDateUtc.Value)
                : (DateTime?)null;
            var hasDeferredFirstBilling = normalizedFirstBillingUtc.HasValue &&
                                          normalizedFirstBillingUtc.Value > DateTime.UtcNow.AddMinutes(5);
            var options = new SubscriptionCreateOptions
            {
                Customer = customerId,
                DefaultPaymentMethod = effectiveDefaultPaymentMethodId,
                Items = [itemOption],
                TrialPeriodDays = !hasDeferredFirstBilling && request.TrialDays is > 0 ? request.TrialDays : null,
                TrialEnd = hasDeferredFirstBilling
                    ? normalizedFirstBillingUtc!.Value
                    : null,
                Metadata = new Dictionary<string, string>(request.Metadata)
                {
                    ["merchelloCustomerId"] = request.CustomerId.ToString(),
                    ["merchelloProductId"] = request.ProductId.ToString()
                }
            };

            var subscriptionSender = new global::Stripe.SubscriptionService(CreateMoneyClient(config));

            // Stripe forgets a key after a day and repeats the first error until then, so look before sending again
            global::Stripe.Subscription? created = null;
            if (request.IsRetry)
            {
                try
                {
                    created = await ReadSubscriptionByKeyAsync(subService, customerId, subIdempotencyKey, ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Stripe could not tell whether subscription {Key} exists.", subIdempotencyKey);
                    return ProviderSubscriptionResult.Unknown(
                        "Stripe could not be asked whether it already has this subscription, so nothing was sent. Please try again later.");
                }
            }

            if (created == null)
            {
                try
                {
                    created = await CreateWithKeyAsync(
                        options.Metadata,
                        subIdempotencyKey,
                        requestOptions => subscriptionSender.CreateAsync(options, requestOptions, ct),
                        ct);
                }
                catch (Exception ex) when (HasNoClearAnswer(ex, ct) || (ex is StripeException reused && IsKeyReused(reused)))
                {
                    // This request, or a first one with other details such as another card, may have made the subscription
                    logger.LogWarning(ex, "Stripe gave no clear answer about subscription {Key}.", subIdempotencyKey);
                    if (await FindSubscriptionByKeyAsync(subService, customerId, subIdempotencyKey, ct) is not { } first)
                    {
                        return ProviderSubscriptionResult.Unknown(
                            "Stripe may already have this subscription. Check the customer's subscriptions in Stripe before you try again.");
                    }

                    created = first;
                }
            }

            if (created.Status is "canceled" or "incomplete_expired")
            {
                return ProviderSubscriptionResult.Failed("Stripe already has this subscription, but it was cancelled there.");
            }

            var firstItem = created.Items?.Data?.FirstOrDefault();
            var periodStart = firstItem?.CurrentPeriodStart ?? created.StartDate;
            var periodEnd = firstItem?.CurrentPeriodEnd
                ?? Subscriptions.Factories.SubscriptionFactory.ComputeNextPeriodDate(periodStart, request.BillingInterval, request.BillingIntervalCount);

            var isDeferredPaidInitialCycle = hasDeferredFirstBilling && !(request.TrialDays > 0);
            var mappedStatus = MapStripeSubscriptionStatus(created.Status);
            if (isDeferredPaidInitialCycle && mappedStatus == SubscriptionStatus.Trialing)
            {
                mappedStatus = SubscriptionStatus.Active;
            }

            return ProviderSubscriptionResult.Succeeded(
                providerSubscriptionId: created.Id,
                status: mappedStatus,
                providerCustomerId: customerId,
                providerPlanId: firstItem?.Price?.Id ?? request.ProviderPlanId,
                currentPeriodStartUtc: periodStart,
                currentPeriodEndUtc: periodEnd,
                nextBillingDateUtc: created.TrialEnd ?? periodEnd,
                trialEndsAtUtc: isDeferredPaidInitialCycle ? null : created.TrialEnd,
                cancelAtPeriodEnd: created.CancelAtPeriodEnd);
        }
        catch (StripeException ex)
        {
            logger.LogWarning(ex, "Stripe CreateSubscriptionAsync failed for customer {CustomerId}", request.CustomerId);
            return ProviderSubscriptionResult.Failed(SanitizeStripeError(ex, "Failed to create Stripe subscription."));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Stripe CreateSubscriptionAsync failed for customer {CustomerId}", request.CustomerId);
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    private async Task<global::Stripe.Subscription?> FindSubscriptionByKeyAsync(
        global::Stripe.SubscriptionService subscriptions,
        string customerId,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        await LookUpAsync(() => ReadSubscriptionByKeyAsync(subscriptions, customerId, idempotencyKey, cancellationToken));

    private static async Task<global::Stripe.Subscription?> ReadSubscriptionByKeyAsync(
        global::Stripe.SubscriptionService subscriptions,
        string customerId,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        await subscriptions
            .ListAutoPagingAsync(new SubscriptionListOptions { Customer = customerId, Status = "all", Limit = 100 }, cancellationToken: cancellationToken)
            .FirstOrDefaultAsync(s => HasIdempotencyKey(s.Metadata, idempotencyKey), cancellationToken);

    public async Task<ProviderSubscriptionResult> CancelSubscriptionAsync(
        string providerSubscriptionId,
        bool cancelAtPeriodEnd = true,
        string? reason = null,
        CancellationToken ct = default)
    {
        var config = _config;
        if (config is null) return ProviderSubscriptionResult.Failed("Stripe is not configured.");
        try
        {
            var subService = new global::Stripe.SubscriptionService(CreateStripeClient(config));
            global::Stripe.Subscription sub;
            if (cancelAtPeriodEnd)
            {
                sub = await subService.UpdateAsync(
                    providerSubscriptionId,
                    new SubscriptionUpdateOptions
                    {
                        CancelAtPeriodEnd = true,
                        CancellationDetails = string.IsNullOrWhiteSpace(reason)
                            ? null
                            : new SubscriptionCancellationDetailsOptions { Comment = reason }
                    },
                    cancellationToken: ct);
            }
            else
            {
                var cancelOptions = string.IsNullOrWhiteSpace(reason)
                    ? null
                    : new SubscriptionCancelOptions
                    {
                        CancellationDetails = new SubscriptionCancellationDetailsOptions { Comment = reason }
                    };
                sub = await subService.CancelAsync(providerSubscriptionId, cancelOptions, cancellationToken: ct);
            }

            return ProviderSubscriptionResult.Succeeded(
                providerSubscriptionId: sub.Id,
                status: MapStripeSubscriptionStatus(sub.Status),
                cancelAtPeriodEnd: sub.CancelAtPeriodEnd);
        }
        catch (StripeException ex)
        {
            return ProviderSubscriptionResult.Failed(SanitizeStripeError(ex, "Failed to cancel Stripe subscription."));
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    public async Task<ProviderSubscriptionResult> PauseSubscriptionAsync(
        string providerSubscriptionId,
        DateTime? resumeAtUtc = null,
        CancellationToken ct = default)
    {
        var config = _config;
        if (config is null) return ProviderSubscriptionResult.Failed("Stripe is not configured.");
        try
        {
            var subService = new global::Stripe.SubscriptionService(CreateStripeClient(config));
            var sub = await subService.UpdateAsync(
                providerSubscriptionId,
                new SubscriptionUpdateOptions
                {
                    PauseCollection = new SubscriptionPauseCollectionOptions
                    {
                        Behavior = "void",
                        ResumesAt = resumeAtUtc.HasValue ? NormalizeToUtc(resumeAtUtc.Value) : null
                    }
                },
                cancellationToken: ct);
            return ProviderSubscriptionResult.Succeeded(sub.Id, SubscriptionStatus.Paused);
        }
        catch (StripeException ex)
        {
            return ProviderSubscriptionResult.Failed(SanitizeStripeError(ex, "Failed to pause Stripe subscription."));
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    public async Task<ProviderSubscriptionResult> ResumeSubscriptionAsync(
        string providerSubscriptionId,
        CancellationToken ct = default)
    {
        var config = _config;
        if (config is null) return ProviderSubscriptionResult.Failed("Stripe is not configured.");
        try
        {
            var subService = new global::Stripe.SubscriptionService(CreateStripeClient(config));
            var current = await subService.GetAsync(providerSubscriptionId, cancellationToken: ct);
            global::Stripe.Subscription sub;

            if (string.Equals(current.Status, "paused", StringComparison.OrdinalIgnoreCase))
            {
                sub = await subService.ResumeAsync(
                    providerSubscriptionId,
                    new SubscriptionResumeOptions(),
                    cancellationToken: ct);
            }
            else
            {
                var resumeOptions = new SubscriptionUpdateOptions { CancelAtPeriodEnd = false };
                if (current.PauseCollection != null)
                {
                    // Stripe requires an explicit empty string form param to clear pause_collection
                    resumeOptions.AddExtraParam("pause_collection", "");
                }

                sub = await subService.UpdateAsync(
                    providerSubscriptionId,
                    resumeOptions,
                    cancellationToken: ct);
            }

            return ProviderSubscriptionResult.Succeeded(
                sub.Id,
                sub.PauseCollection != null ? SubscriptionStatus.Paused : MapStripeSubscriptionStatus(sub.Status));
        }
        catch (StripeException ex)
        {
            return ProviderSubscriptionResult.Failed(SanitizeStripeError(ex, "Failed to resume Stripe subscription."));
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    public async Task<ProviderSubscriptionResult> UpdateSubscriptionQuantityAsync(
        string providerSubscriptionId,
        int quantity,
        CancellationToken ct = default)
    {
        var config = _config;
        if (config is null) return ProviderSubscriptionResult.Failed("Stripe is not configured.");
        try
        {
            var subService = new global::Stripe.SubscriptionService(CreateStripeClient(config));
            var current = await subService.GetAsync(providerSubscriptionId, cancellationToken: ct);
            var firstItem = current.Items?.Data?.FirstOrDefault();
            if (firstItem == null) return ProviderSubscriptionResult.Failed("Stripe subscription has no items.");

            var updated = await subService.UpdateAsync(
                providerSubscriptionId,
                new SubscriptionUpdateOptions
                {
                    Items = [new SubscriptionItemOptions { Id = firstItem.Id, Quantity = Math.Max(1, quantity) }],
                    ProrationBehavior = "none"
                },
                cancellationToken: ct);
            return ProviderSubscriptionResult.Succeeded(updated.Id, MapStripeSubscriptionStatus(updated.Status));
        }
        catch (Exception ex) when (HasNoClearAnswer(ex, ct))
        {
            logger.LogWarning(ex, "Stripe gave no clear answer about the new quantity of subscription {SubscriptionId}.", providerSubscriptionId);
            return await ReadNewItemAsync(
                config,
                providerSubscriptionId,
                item => item.Quantity == Math.Max(1, quantity),
                "Stripe did not confirm the new quantity. Please try again.",
                ct);
        }
        catch (StripeException ex)
        {
            return ProviderSubscriptionResult.Failed(SanitizeStripeError(ex, "Failed to update Stripe subscription quantity."));
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    private SubscriptionItemPriceDataOptions CreateRecurringPriceData(
        string stripeProductId,
        decimal amount,
        string currencyCode,
        BillingInterval billingInterval,
        int billingIntervalCount) => new()
    {
        Currency = currencyCode.Trim().ToLowerInvariant(),
        UnitAmount = ConvertToStripeAmount(amount, currencyCode),
        Product = stripeProductId,
        Recurring = new SubscriptionItemPriceDataRecurringOptions
        {
            Interval = billingInterval switch
            {
                BillingInterval.Daily => "day",
                BillingInterval.Weekly => "week",
                BillingInterval.Yearly => "year",
                _ => "month"
            },
            IntervalCount = Math.Max(1, billingIntervalCount)
        }
    };

    public async Task<ProviderSubscriptionResult> UpdateSubscriptionRenewalAmountAsync(
        UpdateProviderSubscriptionAmountRequest request,
        CancellationToken ct = default)
    {
        var config = _config;
        if (config is null) return ProviderSubscriptionResult.Failed("Stripe is not configured.");
        var subService = new global::Stripe.SubscriptionService(CreateStripeClient(config));
        try
        {
            var current = await subService.GetAsync(request.ProviderSubscriptionId, cancellationToken: ct);
            var item = current.Items?.Data?.FirstOrDefault();
            if (item == null) return ProviderSubscriptionResult.Failed("Stripe subscription has no items.");

            var updated = await subService.UpdateAsync(
                request.ProviderSubscriptionId,
                new SubscriptionUpdateOptions
                {
                    Items =
                    [
                        new SubscriptionItemOptions
                        {
                            Id = item.Id,
                            Quantity = 1,
                            PriceData = CreateRecurringPriceData(
                                item.Price?.ProductId ?? $"merchello_prod_{request.ProductId:N}",
                                request.RenewalTotal,
                                request.CurrencyCode,
                                request.BillingInterval,
                                request.BillingIntervalCount)
                        }
                    ],
                    ProrationBehavior = "none"
                },
                cancellationToken: ct);
            return ProviderSubscriptionResult.Succeeded(updated.Id, MapStripeSubscriptionStatus(updated.Status));
        }
        catch (Exception ex) when (HasNoClearAnswer(ex, ct))
        {
            logger.LogWarning(ex, "Stripe gave no clear answer about the new amount of subscription {SubscriptionId}.", request.ProviderSubscriptionId);
            return await ReadNewItemAsync(
                config,
                request.ProviderSubscriptionId,
                item => item.Quantity == 1 && item.Price?.UnitAmount == ConvertToStripeAmount(request.RenewalTotal, request.CurrencyCode),
                "Stripe did not confirm the new renewal amount. Please try again.",
                ct);
        }
        catch (StripeException ex)
        {
            return ProviderSubscriptionResult.Failed(SanitizeStripeError(ex, "Failed to update the Stripe renewal amount."));
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Looks up whether a change without a clear answer was made.
    /// </summary>
    private async Task<ProviderSubscriptionResult> ReadNewItemAsync(
        StripeConfig config,
        string providerSubscriptionId,
        Func<SubscriptionItem, bool> isChanged,
        string unknownMessage,
        CancellationToken ct)
    {
        try
        {
            var subService = new global::Stripe.SubscriptionService(CreateStripeClient(config));
            var current = await subService.GetAsync(providerSubscriptionId, cancellationToken: ct);
            if (current.Items?.Data?.FirstOrDefault() is { } item && isChanged(item))
            {
                return ProviderSubscriptionResult.Succeeded(current.Id, MapStripeSubscriptionStatus(current.Status));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Stripe subscription {SubscriptionId} could not be looked up.", providerSubscriptionId);
        }

        return ProviderSubscriptionResult.Unknown(unknownMessage);
    }

    public async Task<ProviderSubscriptionResult> SkipNextBillingAsync(
        string providerSubscriptionId,
        DateTime nextBillingDateUtc,
        CancellationToken ct = default)
    {
        var config = _config;
        if (config is null) return ProviderSubscriptionResult.Failed("Stripe is not configured.");
        try
        {
            var targetUtc = NormalizeToUtc(nextBillingDateUtc);
            if (targetUtc <= DateTime.UtcNow.AddMinutes(5))
            {
                return ProviderSubscriptionResult.Failed("Next billing date must be in the future.");
            }

            var subService = new global::Stripe.SubscriptionService(CreateStripeClient(config));
            var updated = await subService.UpdateAsync(
                providerSubscriptionId,
                new SubscriptionUpdateOptions
                {
                    TrialEnd = targetUtc,
                    ProrationBehavior = "none",
                    Metadata = new Dictionary<string, string>
                    {
                        [StripeSkipUntilMetadataKey] = targetUtc.ToString("O")
                    }
                },
                cancellationToken: ct);

            var firstItem = updated.Items?.Data?.FirstOrDefault();
            var effectiveNext = updated.TrialEnd ?? targetUtc;
            var mappedStatus = string.Equals(updated.Status, "trialing", StringComparison.OrdinalIgnoreCase)
                ? SubscriptionStatus.Active
                : MapStripeSubscriptionStatus(updated.Status);
            return ProviderSubscriptionResult.Succeeded(
                providerSubscriptionId: updated.Id,
                status: mappedStatus,
                providerCustomerId: updated.CustomerId,
                providerPlanId: firstItem?.Price?.Id,
                currentPeriodStartUtc: firstItem?.CurrentPeriodStart ?? updated.StartDate,
                currentPeriodEndUtc: effectiveNext,
                nextBillingDateUtc: effectiveNext,
                cancelAtPeriodEnd: updated.CancelAtPeriodEnd);
        }
        catch (StripeException ex)
        {
            return ProviderSubscriptionResult.Failed(SanitizeStripeError(ex, "Failed to skip next Stripe billing cycle."));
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
        var config = _config;
        if (config is null) return ProviderSubscriptionResult.Failed("Stripe is not configured.");
        if (string.IsNullOrWhiteSpace(providerPaymentMethodId))
        {
            return ProviderSubscriptionResult.Failed("Provider payment method ID is required.");
        }

        try
        {
            var subService = new global::Stripe.SubscriptionService(CreateStripeClient(config));
            var updated = await subService.UpdateAsync(
                providerSubscriptionId,
                new SubscriptionUpdateOptions
                {
                    DefaultPaymentMethod = providerPaymentMethodId.Trim()
                },
                cancellationToken: ct);

            return ProviderSubscriptionResult.Succeeded(
                providerSubscriptionId: updated.Id,
                status: MapStripeSubscriptionStatus(updated.Status),
                providerCustomerId: updated.CustomerId,
                cancelAtPeriodEnd: updated.CancelAtPeriodEnd);
        }
        catch (StripeException ex)
        {
            return ProviderSubscriptionResult.Failed(SanitizeStripeError(ex, "Failed to update Stripe subscription payment method."));
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    private const string StripeSkipUntilMetadataKey = "merchello_skip_until_utc";

    private static bool IsMerchelloSkipDeliveryShift(global::Stripe.Subscription sub) =>
        sub.TrialEnd is { } trialEnd &&
        ReadSkipDate(sub.Metadata) is { } skipUntilUtc &&
        Math.Abs((trialEnd.ToUniversalTime() - skipUntilUtc).TotalMinutes) <= 5;

    /// <summary>
    /// Until when Merchello skipped a delivery. Stripe copies the metadata of a subscription to its invoices.
    /// </summary>
    private static DateTime? ReadSkipDate(Dictionary<string, string>? metadata) =>
        metadata != null &&
        metadata.TryGetValue(StripeSkipUntilMetadataKey, out var rawSkipUntil) &&
        DateTime.TryParse(
            rawSkipUntil,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out var skipUntilUtc)
            ? skipUntilUtc
            : null;

    private async Task<WebhookProcessingResult> HandleSetupIntentSucceededAsync(
        StripeConfig config,
        Event stripeEvent,
        CancellationToken cancellationToken)
    {
        if (stripeEvent.Data.Object is not SetupIntent setupIntent)
        {
            return WebhookProcessingResult.Successful(
                WebhookEventType.Unknown,
                transactionId: stripeEvent.Id,
                eventId: stripeEvent.Id);
        }

        // Only invoice-bound SetupIntents represent $0 trial/subscription checkout confirmations;
        // standalone Account Portal "Add Payment Method" SetupIntents do not carry an invoiceId.
        if (setupIntent.Metadata == null ||
            !setupIntent.Metadata.TryGetValue("invoiceId", out var invoiceIdStr) ||
            !Guid.TryParse(invoiceIdStr, out var invoiceId) ||
            invoiceId == Guid.Empty)
        {
            return WebhookProcessingResult.Successful(
                WebhookEventType.Unknown,
                transactionId: setupIntent.Id ?? stripeEvent.Id,
                eventId: stripeEvent.Id);
        }

        if (!string.Equals(setupIntent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
        {
            return WebhookProcessingResult.Successful(
                WebhookEventType.Unknown,
                transactionId: setupIntent.Id ?? stripeEvent.Id,
                invoiceId: invoiceId,
                eventId: stripeEvent.Id);
        }

        var vaultDetails = await TryExtractSetupIntentVaultDetailsAsync(
            config,
            setupIntent.Id,
            setupIntent.CustomerId,
            cancellationToken);

        return new WebhookProcessingResult
        {
            Success = true,
            EventType = WebhookEventType.PaymentCompleted,
            TransactionId = setupIntent.Id,
            InvoiceId = invoiceId,
            Amount = 0m,
            EventId = stripeEvent.Id,
            IsAuthorizedOnly = false,
            VaultedMethodDetails = vaultDetails
        };
    }

    private async Task<VaultConfirmResult?> TryExtractSetupIntentVaultDetailsAsync(
        StripeConfig config,
        string setupIntentId,
        string? fallbackCustomerId,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = CreateStripeClient(config);
            var setupIntentService = new SetupIntentService(client);
            var setupIntent = await setupIntentService.GetAsync(
                setupIntentId,
                new SetupIntentGetOptions { Expand = ["payment_method"] },
                cancellationToken: cancellationToken);

            if (!string.Equals(setupIntent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var paymentMethodService = new PaymentMethodService(client);
            var paymentMethod = setupIntent.PaymentMethod as PaymentMethod;
            if (paymentMethod is null && !string.IsNullOrEmpty(setupIntent.PaymentMethodId))
            {
                paymentMethod = await paymentMethodService.GetAsync(
                    setupIntent.PaymentMethodId,
                    cancellationToken: cancellationToken);
            }

            if (paymentMethod is null)
            {
                return null;
            }

            var stripeCustomerId = !string.IsNullOrWhiteSpace(setupIntent.CustomerId)
                ? setupIntent.CustomerId
                : (!string.IsNullOrWhiteSpace(paymentMethod.CustomerId)
                    ? paymentMethod.CustomerId
                    : fallbackCustomerId);

            if (!string.IsNullOrWhiteSpace(stripeCustomerId) && string.IsNullOrEmpty(paymentMethod.CustomerId))
            {
                try
                {
                    await paymentMethodService.AttachAsync(
                        paymentMethod.Id,
                        new PaymentMethodAttachOptions { Customer = stripeCustomerId },
                        cancellationToken: cancellationToken);
                }
                catch (StripeException ex)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to attach Stripe PaymentMethod {PaymentMethodId} from SetupIntent {SetupIntentId} to customer {StripeCustomerId}.",
                        paymentMethod.Id,
                        setupIntentId,
                        stripeCustomerId);
                    return null;
                }
            }
            else if (!string.IsNullOrWhiteSpace(stripeCustomerId) &&
                     !string.IsNullOrWhiteSpace(paymentMethod.CustomerId) &&
                     !string.Equals(paymentMethod.CustomerId, stripeCustomerId, StringComparison.Ordinal))
            {
                logger.LogWarning(
                    "Stripe PaymentMethod {PaymentMethodId} on SetupIntent {SetupIntentId} belongs to customer {ActualCustomer}, expected {ExpectedCustomer}.",
                    paymentMethod.Id,
                    setupIntentId,
                    paymentMethod.CustomerId,
                    stripeCustomerId);
                return null;
            }

            var card = paymentMethod.Card;
            return new VaultConfirmResult
            {
                Success = true,
                ProviderMethodId = paymentMethod.Id,
                ProviderCustomerId = stripeCustomerId,
                IsForOrderOnly = IsKeptForOrder(setupIntent.Metadata),
                MethodType = card != null ? SavedPaymentMethodType.Card : SavedPaymentMethodType.Other,
                CardBrand = card?.Brand,
                Last4 = card?.Last4,
                ExpiryMonth = (int?)card?.ExpMonth,
                ExpiryYear = (int?)card?.ExpYear,
                DisplayLabel = card != null
                    ? $"{FormatCardBrand(card.Brand)} ending in {card.Last4}"
                    : paymentMethod.Type ?? "Saved payment method",
                ExtendedData = card == null
                    ? null
                    : new Dictionary<string, object>
                    {
                        ["fingerprint"] = card.Fingerprint ?? string.Empty,
                        ["funding"] = card.Funding ?? string.Empty,
                        ["country"] = card.Country ?? string.Empty
                    }
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to extract vaulted payment method details from Stripe SetupIntent {SetupIntentId}.", setupIntentId);
            return null;
        }
    }

    private async Task<PaymentResult> ProcessZeroTrialSetupIntentAsync(
        StripeConfig config,
        string setupIntentId,
        ProcessPaymentRequest request,
        CancellationToken cancellationToken)
    {
        // Fail closed: SetupIntents may NEVER settle non-zero invoices
        if (request.Amount is > 0m)
        {
            logger.LogWarning(
                "Blocked Stripe SetupIntent {SetupIntentId} for non-zero amount {Amount} on invoice {InvoiceId}.",
                setupIntentId, request.Amount, request.InvoiceId);
            return PaymentResult.Failed(
                "A payment method setup cannot be used to pay a non-zero invoice.",
                "amount_mismatch");
        }

        if (!request.SavePaymentMethod || !request.CustomerId.HasValue || string.IsNullOrWhiteSpace(request.CustomerEmail))
        {
            return PaymentResult.Failed(
                "A verified customer account is required to save a payment method for a free trial.",
                "customer_required");
        }

        try
        {
            var client = CreateStripeClient(config);
            var setupIntentService = new SetupIntentService(client);
            var setupIntent = await setupIntentService.GetAsync(
                setupIntentId,
                new SetupIntentGetOptions { Expand = ["payment_method"] },
                cancellationToken: cancellationToken);

            if (request.InvoiceId != Guid.Empty)
            {
                if (setupIntent.Metadata == null ||
                    !setupIntent.Metadata.TryGetValue("invoiceId", out var intentInvoiceId) ||
                    !Guid.TryParse(intentInvoiceId, out var parsedInvoiceId) ||
                    parsedInvoiceId != request.InvoiceId)
                {
                    logger.LogWarning(
                        "Stripe SetupIntent {SetupIntentId} invoiceId mismatch. Expected {ExpectedInvoiceId}.",
                        setupIntent.Id, request.InvoiceId);
                    return PaymentResult.Failed(
                        "SetupIntent does not match this invoice.",
                        "invoice_mismatch");
                }
            }

            var status = setupIntent.Status?.ToLowerInvariant();
            if (status is "requires_action" or "requires_confirmation")
            {
                return new PaymentResult
                {
                    Success = false,
                    TransactionId = setupIntent.Id,
                    Status = PaymentResultStatus.RequiresAction,
                    ErrorCode = status,
                    ErrorMessage = status == "requires_action"
                        ? "Payment method verification requires additional customer authentication (3D Secure)."
                        : "Payment method setup has not been confirmed yet."
                };
            }

            if (status != "succeeded")
            {
                return PaymentResult.Failed($"Payment method setup failed with status: {setupIntent.Status}", setupIntent.Status);
            }

            var stripeCustomerId = !string.IsNullOrEmpty(setupIntent.CustomerId)
                ? setupIntent.CustomerId
                : await GetOrCreateStripeCustomerAsync(
                    client,
                    request.CustomerId.Value,
                    request.CustomerEmail,
                    request.CustomerName,
                    cancellationToken,
                    OrderPaymentMethod.IsForOrder(request.CustomerId, request.InvoiceId));

            var paymentMethodService = new PaymentMethodService(client);
            var paymentMethod = setupIntent.PaymentMethod as PaymentMethod;
            if (paymentMethod is null && !string.IsNullOrEmpty(setupIntent.PaymentMethodId))
            {
                paymentMethod = await paymentMethodService.GetAsync(
                    setupIntent.PaymentMethodId,
                    cancellationToken: cancellationToken);
            }

            if (paymentMethod is null)
            {
                return PaymentResult.Failed("Stripe SetupIntent succeeded without an attached payment method.", "missing_payment_method");
            }

            if (string.IsNullOrEmpty(paymentMethod.CustomerId))
            {
                await paymentMethodService.AttachAsync(
                    paymentMethod.Id,
                    new PaymentMethodAttachOptions { Customer = stripeCustomerId },
                    cancellationToken: cancellationToken);
            }
            else if (!string.Equals(paymentMethod.CustomerId, stripeCustomerId, StringComparison.Ordinal))
            {
                return PaymentResult.Failed("Payment method belongs to a different Stripe customer.", "customer_mismatch");
            }

            var card = paymentMethod.Card;
            var vaultDetails = new VaultConfirmResult
            {
                Success = true,
                ProviderMethodId = paymentMethod.Id,
                ProviderCustomerId = stripeCustomerId,
                IsForOrderOnly = IsKeptForOrder(setupIntent.Metadata) || OrderPaymentMethod.IsForOrder(request.CustomerId, request.InvoiceId),
                MethodType = card != null ? SavedPaymentMethodType.Card : SavedPaymentMethodType.Other,
                CardBrand = card?.Brand,
                Last4 = card?.Last4,
                ExpiryMonth = (int?)card?.ExpMonth,
                ExpiryYear = (int?)card?.ExpYear,
                DisplayLabel = card != null
                    ? $"{FormatCardBrand(card.Brand)} ending in {card.Last4}"
                    : paymentMethod.Type ?? "Saved payment method",
                ExtendedData = card == null
                    ? null
                    : new Dictionary<string, object>
                    {
                        ["fingerprint"] = card.Fingerprint ?? string.Empty,
                        ["funding"] = card.Funding ?? string.Empty,
                        ["country"] = card.Country ?? string.Empty
                    }
            };

            return new PaymentResult
            {
                Success = true,
                TransactionId = setupIntent.Id,
                Amount = 0m,
                Status = PaymentResultStatus.Completed,
                VaultedMethodDetails = vaultDetails
            };
        }
        catch (StripeException ex)
        {
            return PaymentResult.Failed(SanitizeStripeError(ex, "Unable to verify Stripe payment method setup."), ex.StripeError?.Code);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error verifying Stripe SetupIntent {SetupIntentId}", setupIntentId);
            return PaymentResult.Failed("Unable to verify payment method setup.");
        }
    }

    public async Task<ProviderSubscriptionResult> GetProviderSubscriptionAsync(
        string providerSubscriptionId,
        CancellationToken ct = default)
    {
        var config = _config;
        if (config is null) return ProviderSubscriptionResult.Failed("Stripe is not configured.");
        try
        {
            var subService = new global::Stripe.SubscriptionService(CreateStripeClient(config));
            var sub = await subService.GetAsync(providerSubscriptionId, cancellationToken: ct);
            var firstItem = sub.Items?.Data?.FirstOrDefault();
            var effectiveStatus = sub.PauseCollection != null
                ? SubscriptionStatus.Paused
                : MapStripeSubscriptionStatus(sub.Status);

            return ProviderSubscriptionResult.Succeeded(
                providerSubscriptionId: sub.Id,
                status: effectiveStatus,
                providerCustomerId: sub.CustomerId,
                providerPlanId: firstItem?.Price?.Id,
                currentPeriodStartUtc: firstItem?.CurrentPeriodStart ?? sub.StartDate,
                currentPeriodEndUtc: firstItem?.CurrentPeriodEnd,
                nextBillingDateUtc: sub.TrialEnd ?? firstItem?.CurrentPeriodEnd,
                trialEndsAtUtc: sub.TrialEnd,
                cancelAtPeriodEnd: sub.CancelAtPeriodEnd);
        }
        catch (StripeException ex)
        {
            return ProviderSubscriptionResult.Failed(SanitizeStripeError(ex, "Failed to retrieve Stripe subscription."));
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    public async Task<ProviderPortalSessionResult> CreateCustomerPortalSessionAsync(
        string providerCustomerId,
        string returnUrl,
        CancellationToken ct = default)
    {
        var config = _config;
        if (config is null) return ProviderPortalSessionResult.Failed("Stripe is not configured.");
        try
        {
            var portalService = new global::Stripe.BillingPortal.SessionService(CreateStripeClient(config));
            var session = await portalService.CreateAsync(
                new global::Stripe.BillingPortal.SessionCreateOptions
                {
                    Customer = providerCustomerId,
                    ReturnUrl = returnUrl
                },
                cancellationToken: ct);
            return ProviderPortalSessionResult.Succeeded(session.Url);
        }
        catch (StripeException ex)
        {
            return ProviderPortalSessionResult.Failed(SanitizeStripeError(ex, "Failed to create Stripe customer portal session."));
        }
        catch (Exception ex)
        {
            return ProviderPortalSessionResult.Failed(ex.Message);
        }
    }

    private async Task<string?> TryResolveCustomerDefaultPaymentMethodAsync(
        StripeClient client,
        string stripeCustomerId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId))
        {
            return null;
        }

        try
        {
            var customerSvc = new global::Stripe.CustomerService(client);
            var customer = await customerSvc.GetAsync(stripeCustomerId, cancellationToken: ct);
            if (!string.IsNullOrWhiteSpace(customer?.InvoiceSettings?.DefaultPaymentMethodId))
            {
                return customer.InvoiceSettings.DefaultPaymentMethodId;
            }

            var pmSvc = new global::Stripe.PaymentMethodService(client);
            var pmList = await pmSvc.ListAsync(
                new PaymentMethodListOptions
                {
                    Customer = stripeCustomerId,
                    Type = "card",
                    Limit = 5
                },
                cancellationToken: ct);
            return pmList?.Data?.FirstOrDefault()?.Id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Unable to resolve default payment method for Stripe customer {StripeCustomerId}.", stripeCustomerId);
            return null;
        }
    }

    internal static SubscriptionStatus MapStripeSubscriptionStatus(string? status) =>
        status?.ToLowerInvariant() switch
        {
            "trialing" => SubscriptionStatus.Trialing,
            "active" => SubscriptionStatus.Active,
            "past_due" => SubscriptionStatus.PastDue,
            "paused" => SubscriptionStatus.Paused,
            "canceled" => SubscriptionStatus.Cancelled,
            "incomplete" or "unpaid" or "incomplete_expired" => SubscriptionStatus.Unpaid,
            _ => SubscriptionStatus.Unpaid
        };

    /// <summary>
    /// Maps a Stripe API error, flagging it as transient when it says nothing about whether the shopper paid.
    /// </summary>
    private static PaymentResult FromStripeException(StripeException ex, bool createsCharge = false)
    {
        return IsUnknownOutcome(ex, createsCharge)
            ? PaymentResult.TransientFailure(SanitizeStripeError(ex), ex.StripeError?.Code)
            : new PaymentResult
            {
                Success = false,
                Status = PaymentResultStatus.Failed,
                ErrorMessage = SanitizeStripeError(ex),
                ErrorCode = ex.StripeError?.Code,
                TransactionId = ex.StripeError?.PaymentIntent?.Id,
                IsDefinitive = IsRefusedByBank(ex)
            };
    }

    // Auth and throttling errors hide the outcome of an earlier payment, but prove a new charge never started
    private static bool IsUnknownOutcome(StripeException ex, bool createsCharge) =>
        IsKeyReused(ex) ||
        (int)ex.HttpStatusCode is 0 or (>= 200 and < 300) or 408 or 409 or >= 500 || // 2xx: done, but the answer is unreadable
        (!createsCharge && (int)ex.HttpStatusCode is 401 or 403 or 429);

    /// <summary>
    /// Whether a payment, capture, void or refund may have gone through although it ended with this error.
    /// </summary>
    private static bool HasNoClearAnswer(Exception ex, CancellationToken cancellationToken) => ex switch
    {
        StripeException stripeException => IsUnknownOutcome(stripeException, createsCharge: true),
        HttpRequestException => true,
        OperationCanceledException => !cancellationToken.IsCancellationRequested,
        _ => false
    };

    /// <summary>
    /// Whether the bank refused this very payment. Any other error is about the request.
    /// </summary>
    private static bool IsRefusedByBank(StripeException ex) =>
        string.Equals(ex.StripeError?.Type, "card_error", StringComparison.Ordinal);

    /// <summary>
    /// Whether Stripe has seen this idempotency key before, with other details. See https://docs.stripe.com/api/errors
    /// </summary>
    private static bool IsKeyReused(StripeException ex) =>
        string.Equals(ex.StripeError?.Type, "idempotency_error", StringComparison.Ordinal);

    private static bool IsSingleUseNonVaultablePaymentMethod(string? paymentMethodType)
        => !string.IsNullOrWhiteSpace(paymentMethodType) &&
           SingleUseNonVaultableMethodTypes.Contains(paymentMethodType.Trim());

    private sealed record StripeConfig(
        string SecretKey,
        StripeClient? FallbackClient,
        string? PublishableKey,
        IReadOnlyList<string> WebhookSecrets,
        string CaptureMode)
    {
        public bool IsManualCapture => string.Equals(CaptureMode, CaptureModeManual, StringComparison.OrdinalIgnoreCase);
    }
}
