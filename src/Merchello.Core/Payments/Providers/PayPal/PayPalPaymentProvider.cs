using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.PayPal.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Services;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Microsoft.Extensions.Logging;
using PaypalServerSdk.Standard;
using PaypalServerSdk.Standard.Authentication;
using PaypalServerSdk.Standard.Exceptions;
using PaypalServerSdk.Standard.Models;
using PaypalServerSdk.Standard.Utilities;

namespace Merchello.Core.Payments.Providers.PayPal;

/// <summary>
/// PayPal payment provider supporting PayPal Checkout and Pay Later options.
/// Uses the PayPal Server SDK for Orders V2 and Payments V2 APIs.
/// </summary>
/// <remarks>
/// Configuration required:
/// - clientId: PayPal Client ID
/// - clientSecret: PayPal Client Secret
/// - webhookId: PayPal Webhook ID (for signature verification)
///
/// Webhook endpoint: /umbraco/merchello/webhooks/payments/paypal
/// Required webhook events: CHECKOUT.ORDER.APPROVED, PAYMENT.CAPTURE.COMPLETED,
/// PAYMENT.CAPTURE.DENIED, PAYMENT.CAPTURE.DECLINED, PAYMENT.CAPTURE.REFUNDED, PAYMENT.REFUND.FAILED
/// </remarks>
public partial class PayPalPaymentProvider(
    IHttpClientFactory httpClientFactory,
    ICurrencyService? currencyService = null,
    ILogger<PayPalPaymentProvider>? logger = null) : PaymentProviderBase, ISubscriptionPaymentProvider, IDisposable
{
    private static readonly HashSet<string> PayPalZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "HUF", "JPY", "TWD", "KRW"
    };

    private static readonly TimeSpan MaxWebhookClockSkew = TimeSpan.FromMinutes(15);

    // PayPal retries for up to 3 days and doesn't document re-stamping retries. Rejecting them would lose paid
    // orders, and replays are already ignored by webhook event ID.
    private static readonly TimeSpan MaxWebhookAge = TimeSpan.FromDays(3) + MaxWebhookClockSkew;

    private static readonly JsonSerializerOptions WebhookJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly ICurrencyService? _currencyService = currencyService;
    private readonly ILogger<PayPalPaymentProvider>? _logger = logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private int _disposed;
    private PaypalServerSdkClient? _client;
    private string? _clientId;
    private string? _webhookId;
    private CheckoutPaymentIntent _captureIntent = CheckoutPaymentIntent.Capture;
    private string? _cachedAccessToken;
    private DateTimeOffset _accessTokenExpiresUtc = DateTimeOffset.MinValue;
    private string? _cachedTokenKey;

    /// <summary>
    /// Allows unit tests to inject a preconfigured SDK client (e.g., backed by a mock HTTP handler).
    /// </summary>
    internal void SetClientForTesting(PaypalServerSdkClient? client) => _client = client;

    /// <summary>
    /// PayPal JavaScript SDK URL for frontend integration.
    /// Client ID is appended dynamically in the SDK configuration.
    /// </summary>
    private const string PayPalJsSdkBaseUrl = "https://www.paypal.com/sdk/js";

    /// <summary>
    /// URL to the PayPal unified adapter script (handles both standard and express checkout).
    /// </summary>
    private const string PayPalPaymentAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/paypal-unified-adapter.js";

    /// <inheritdoc />
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = "paypal",
        DisplayName = "PayPal",
        Icon = "icon-paypal",
        IconHtml = ProviderBrandLogoCatalog.PayPal,
        Description = "Accept payments via PayPal. Supports PayPal Checkout and Pay Later options.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsRefundIdempotency = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = true,
        SupportsVaultedPayments = true,
        RequiresProviderCustomerId = false, // PayPal uses vault tokens directly
        SetupInstructions = """
            ## PayPal Setup Instructions

            ### 1. Create a PayPal Developer Account

            1. Go to [developer.paypal.com](https://developer.paypal.com)
            2. Log in with your PayPal account or create a new one
            3. Navigate to **Dashboard → My Apps & Credentials**

            ### 2. Create a REST API App

            1. Click **Create App** in the Sandbox section
            2. Enter an app name (e.g., "Merchello Store")
            3. Select **Merchant** as the app type
            4. Click **Create App**
            5. Copy your **Client ID** and **Secret** from the app details

            ### 3. Configure Webhooks

            1. In your app details, scroll to **Webhooks**
            2. Click **Add Webhook**
            3. Enter your webhook URL:
               ```
               https://your-site.com/umbraco/merchello/webhooks/payments/paypal
               ```
            4. Select these events:
               - `CHECKOUT.ORDER.APPROVED`
               - `PAYMENT.CAPTURE.COMPLETED`
               - `PAYMENT.CAPTURE.DENIED` and `PAYMENT.CAPTURE.DECLINED`
               - `PAYMENT.CAPTURE.REFUNDED`
               - `PAYMENT.REFUND.FAILED`
            5. Click **Save**
            6. Copy the **Webhook ID** from the webhook list

            ### 4. Test with Sandbox Accounts

            PayPal provides sandbox buyer and seller accounts for testing:

            1. Go to **Dashboard → Sandbox → Accounts**
            2. Use the default sandbox accounts or create new ones
            3. Note the sandbox buyer email and password for testing

            ### 5. Test Scenarios

            | Scenario | How to Test |
            |----------|-------------|
            | Successful payment | Log in with sandbox buyer account |
            | Declined payment | Use buyer account with no balance |
            | Cancelled payment | Click Cancel on PayPal popup |

            ### 6. Enable Pay Later

            Pay Later is automatically available in supported countries (US, UK, AU, FR, DE, ES, IT).
            No additional configuration required.

            ### 7. Going Live

            1. Create a Live app in the PayPal Developer Dashboard
            2. Complete the PayPal business account verification
            3. Copy your Live **Client ID** and **Secret**
            4. Create a new webhook endpoint for your production URL
            5. Update the configuration with live credentials
            6. Uncheck **Test Mode** in the provider settings
            """
    };

    /// <inheritdoc />
    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "paypal",
            DisplayName = "PayPal",
            Icon = "icon-paypal",
            IconHtml = ProviderBrandLogoCatalog.PayPal,
            Description = "Pay securely with your PayPal account or credit/debit card.",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = true,
            DefaultSortOrder = 5,
            MethodType = PaymentMethodTypes.PayPal
        },
        new PaymentMethodDefinition
        {
            Alias = "paylater",
            DisplayName = "Pay Later",
            Icon = "icon-paypal",
            IconHtml = ProviderBrandLogoCatalog.PayPal,
            Description = "Buy now and pay over time with PayPal Pay Later.",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = false,
            DefaultSortOrder = 15,
            MethodType = PaymentMethodTypes.BuyNowPayLater,
            // PayPal excludes recurring payment integrations from Pay Later
            SupportsSubscriptions = false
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
                Key = "clientId",
                Label = "Client ID",
                Description = "Your PayPal REST API Client ID",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "AWx..."
            },
            new()
            {
                Key = "clientSecret",
                Label = "Client Secret",
                Description = "Your PayPal REST API Client Secret",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "EHx..."
            },
            new()
            {
                Key = "webhookId",
                Label = "Webhook ID",
                Description = "Your PayPal Webhook ID for signature verification",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "1AB234..."
            },
            new()
            {
                Key = "brandName",
                Label = "Brand Name",
                Description = "Optional: Your brand name shown on PayPal checkout (max 127 characters)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "My Store"
            },
            new()
            {
                Key = "captureMode",
                Label = "Capture Mode",
                Description = "Choose whether PayPal orders are captured immediately or authorized for manual capture later.",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "CAPTURE",
                Options =
                [
                    new SelectOption { Value = "CAPTURE", Label = "Capture Immediately" },
                    new SelectOption { Value = "AUTHORIZE", Label = "Authorize Only (Manual Capture)" }
                ]
            }
        ]);
    }

    /// <inheritdoc />
    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        // Unconditionally reset SDK client, config fields, and instance-scoped OAuth token cache
        _client = null;
        _clientId = null;
        _webhookId = null;
        _captureIntent = CheckoutPaymentIntent.Capture;
        await ClearCachedAccessTokenAsync(cancellationToken);

        // Call base to set Configuration property
        await base.ConfigureAsync(configuration, cancellationToken);

        _clientId = configuration?.GetValue("clientId");
        var clientSecret = configuration?.GetValue("clientSecret");
        _webhookId = configuration?.GetValue("webhookId");
        _captureIntent = string.Equals(
            configuration?.GetValue("captureMode")?.Trim(),
            "AUTHORIZE",
            StringComparison.OrdinalIgnoreCase)
            ? CheckoutPaymentIntent.Authorize
            : CheckoutPaymentIntent.Capture;

        if (!string.IsNullOrEmpty(_clientId) && !string.IsNullOrEmpty(clientSecret))
        {
            _client = new PaypalServerSdkClient.Builder()
                .ClientCredentialsAuth(
                    new ClientCredentialsAuthModel.Builder(_clientId, clientSecret).Build())
                .Environment(IsTestMode
                    ? PaypalServerSdk.Standard.Environment.Sandbox
                    : PaypalServerSdk.Standard.Environment.Production)
                .Build();
        }
    }

    private string PayPalApiBaseUrl => IsTestMode
        ? "https://api-m.sandbox.paypal.com"
        : "https://api-m.paypal.com";

    private string IntentQueryValue => _captureIntent == CheckoutPaymentIntent.Authorize
        ? "authorize"
        : "capture";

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
        if (_client is null || string.IsNullOrEmpty(_clientId))
        {
            return PaymentSessionResult.Failed("PayPal is not configured. Please add your API credentials.");
        }

        // $0 upfront free trial: create a PayPal Vault Setup Token session instead of a $0 PayPal Order
        if (request.Amount <= 0m && request.SavePaymentMethod && request.CustomerId.HasValue && !string.IsNullOrWhiteSpace(request.CustomerEmail))
        {
            var vaultReturnUrl = AppendQueryParamsIfMissing(
                request.ReturnUrl,
                ("invoiceId", request.InvoiceId.ToString()),
                ("provider", "paypal"),
                ("vaultSetup", "true"),
                ("keptFor", OrderPaymentMethod.IsForOrder(request.CustomerId, request.InvoiceId) ? "order" : "customer"));
            var vaultSetup = await CreateVaultSetupSessionAsync(
                new VaultSetupRequest
                {
                    CustomerId = request.CustomerId.Value,
                    CustomerEmail = request.CustomerEmail,
                    CustomerName = request.CustomerName,
                    ReturnUrl = vaultReturnUrl,
                    CancelUrl = request.CancelUrl
                },
                cancellationToken);

            return vaultSetup.Success && !string.IsNullOrWhiteSpace(vaultSetup.RedirectUrl)
                ? PaymentSessionResult.Redirect(vaultSetup.RedirectUrl, vaultSetup.SetupSessionId)
                : PaymentSessionResult.Failed(vaultSetup.ErrorMessage ?? "Unable to initialize PayPal payment method setup.");
        }

        try
        {
            var brandName = Configuration?.GetValue("brandName");
            var isExpressOrder = request.InvoiceId == Guid.Empty;
            var experienceContext = new PaypalWalletExperienceContext()
            {
                BrandName = !string.IsNullOrEmpty(brandName)
                    ? (brandName.Length <= 127 ? brandName : brandName[..127])
                    : null,
                ShippingPreference = isExpressOrder
                    ? PaypalWalletContextShippingPreference.GetFromFile
                    : PaypalWalletContextShippingPreference.NoShipping,
                UserAction = PaypalExperienceUserAction.PayNow,
                ReturnUrl = TryGetValidAbsoluteHttpUrl(request.ReturnUrl),
                CancelUrl = TryGetValidAbsoluteHttpUrl(request.CancelUrl),
                LandingPage = PaypalExperienceLandingPage.Login
            };

            // Create the order request with purchase units
            var orderRequest = new OrderRequest()
            {
                Intent = _captureIntent,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest()
                    {
                        Amount = new AmountWithBreakdown()
                        {
                            CurrencyCode = request.Currency.ToUpperInvariant(),
                            MValue = FormatPayPalAmount(request.Amount, request.Currency)
                        },
                        ReferenceId = isExpressOrder ? "default" : request.InvoiceId.ToString(),
                        CustomId = isExpressOrder ? null : request.InvoiceId.ToString(),
                        Description = request.Description ?? (isExpressOrder ? "Checkout Order" : $"Order #{request.InvoiceId}")
                    }
                ],
                PaymentSource = new PaymentSource()
                {
                    Paypal = new PaypalWallet()
                    {
                        ExperienceContext = experienceContext
                    }
                }
            };

            if (request.SavePaymentMethod)
            {
                orderRequest.PaymentSource!.Paypal!.Attributes = new PaypalWalletAttributes
                {
                    Vault = new PaypalWalletVaultInstruction
                    {
                        StoreInVault = StoreInVaultInstruction.OnSuccess,
                        UsageType = PaypalPaymentTokenUsageType.Merchant
                    }
                };
            }

            // PayPal requires PayPal-Request-Id whenever payment_source is supplied
            var requestId = TruncateRequestId(
                isExpressOrder
                    ? $"exp-{Guid.NewGuid():N}"
                    : $"ord-{request.InvoiceId:N}-{Guid.NewGuid():N}");

            var createOrderInput = new CreateOrderInput()
            {
                Body = orderRequest,
                Prefer = "return=representation",
                PaypalRequestId = requestId
            };

            var response = await CreateOrderAsync(createOrderInput, request.IsSavingOptional, cancellationToken);
            var order = response.Data;

            if (order is null)
            {
                return PaymentSessionResult.Failed("Failed to create PayPal order.");
            }

            // Determine funding source based on method alias
            var fundingSource = request.MethodAlias switch
            {
                "paylater" => "paylater",
                _ => "paypal"
            };

            // Return Widget session with adapter configuration for PayPal buttons
            return PaymentSessionResult.Widget(
                providerAlias: Metadata.Alias,
                methodAlias: request.MethodAlias ?? "paypal",
                adapterUrl: PayPalPaymentAdapterUrl,
                jsSdkUrl: BuildPayPalJsSdkUrl(request.Currency, fundingSource),
                sdkConfig: new Dictionary<string, object>
                {
                    // PayPal SDK configuration
                    ["clientId"] = _clientId,
                    ["orderId"] = order.Id ?? string.Empty,
                    ["currency"] = request.Currency.ToUpperInvariant(),
                    ["intent"] = IntentQueryValue,

                    // Payment details
                    ["amount"] = request.Amount,
                    ["invoiceId"] = request.InvoiceId.ToString(),
                    ["savePaymentMethod"] = request.SavePaymentMethod,

                    // Funding source (paypal or paylater)
                    ["fundingSource"] = fundingSource,

                    // Enable/disable options based on method
                    ["enableFunding"] = "paylater",
                    ["disableFunding"] = fundingSource == "paylater" ? "card,credit" : "credit",

                    // URLs for frontend handling
                    ["returnUrl"] = request.ReturnUrl,
                    ["cancelUrl"] = request.CancelUrl
                },
                clientToken: order.Id,
                sessionId: order.Id);
        }
        catch (ApiException ex)
        {
            return PaymentSessionResult.Failed(
                errorMessage: DescribeRefusal(ex),
                errorCode: ex.ResponseCode.ToString());
        }
        catch (Exception ex)
        {
            return PaymentSessionResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Builds the PayPal JavaScript SDK URL with consistent parameters so switching between
    /// PayPal Express and Pay Later never reloads/destroys window.paypal.
    /// </summary>
    internal string BuildPayPalJsSdkUrl(string currency, string fundingSource)
    {
        List<string> parameters =
        [
            $"client-id={Uri.EscapeDataString(_clientId!)}",
            $"currency={Uri.EscapeDataString(currency.ToUpperInvariant())}",
            $"intent={IntentQueryValue}",
            "components=buttons,funding-eligibility",
            "enable-funding=paylater"
        ];

        return $"{PayPalJsSdkBaseUrl}?{string.Join("&", parameters)}";
    }

    private static string? TryGetValidAbsoluteHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            return uri.ToString();
        }

        return null;
    }

    /// <inheritdoc />
    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_client is null)
        {
            return PaymentResult.Failed("PayPal is not configured.");
        }

        // Accept AuthorizationToken (standard widget contract) or SessionId
        var orderId = !string.IsNullOrWhiteSpace(request.AuthorizationToken)
            ? request.AuthorizationToken
            : request.SessionId;
        if (string.IsNullOrEmpty(orderId))
        {
            return PaymentResult.Failed("PayPal order ID is required.");
        }

        // Until capture/authorize is sent nothing can have been charged, so only failures after that are ambiguous
        var paymentAttempted = false;

        try
        {
            var ordersController = _client.OrdersController;

            // Validate order binding (invoice, currency, amount) before capturing/authorizing funds.
            var existingOrderResponse = await ordersController.GetOrderAsync(
                new GetOrderInput { Id = orderId },
                cancellationToken);
            var existingOrder = existingOrderResponse.Data;
            if (existingOrder is null)
            {
                return PaymentResult.Failed("PayPal order not found.");
            }

            var preCaptureValidationError = ValidatePayPalOrderAgainstExpected(
                existingOrder,
                request.InvoiceId,
                request.Amount,
                request.CurrencyCode);
            if (preCaptureValidationError != null)
            {
                var takenId = FindTakenPayment(existingOrder, request.InvoiceId);
                return PaymentMismatch.Create(takenId != null, preCaptureValidationError, "ORDER_MISMATCH", takenId);
            }

            var isAlreadyFinalised = IsAlreadyFinalisedForInvoice(existingOrder, request.InvoiceId);
            var paypalRequestId = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
                ? TruncateRequestId(request.IdempotencyKey)
                : null;

            // Handle Authorize-only orders
            if (existingOrder.Intent == CheckoutPaymentIntent.Authorize ||
                (!isAlreadyFinalised && _captureIntent == CheckoutPaymentIntent.Authorize))
            {
                var authorizeInput = new AuthorizeOrderInput()
                {
                    Id = orderId,
                    Prefer = "return=representation",
                    PaypalRequestId = paypalRequestId
                };

                paymentAttempted = true;
                var authOrder = isAlreadyFinalised
                    ? ToAuthorizeResponse(existingOrder)
                    : (await ordersController.AuthorizeOrderAsync(authorizeInput, cancellationToken)).Data;
                if (authOrder is null)
                {
                    return PaymentResult.TransientFailure("PayPal did not confirm the authorization.");
                }

                if (authOrder.Status == OrderStatus.Completed)
                {
                    var purchaseUnit = authOrder.PurchaseUnits?.FirstOrDefault();
                    var authorization = purchaseUnit?.Payments?.Authorizations?.FirstOrDefault();
                    if (authorization?.Status is AuthorizationStatus.Denied or AuthorizationStatus.Voided)
                    {
                        return PaymentResult.Declined($"PayPal authorization status was {authorization.Status}.");
                    }

                    if (authorization?.Status is not (null or AuthorizationStatus.Created or AuthorizationStatus.Pending))
                    {
                        return PaymentResult.TransientFailure($"Unexpected PayPal authorization status: {authorization.Status}.");
                    }

                    var transactionId = authorization?.Id ?? authOrder.Id ?? orderId;
                    var authorizedAmount = decimal.TryParse(
                        authorization?.Amount?.MValue,
                        NumberStyles.Number,
                        CultureInfo.InvariantCulture,
                        out var amt)
                        ? amt
                        : request.Amount ?? 0m;

                    var authorizedCurrency = authorization?.Amount?.CurrencyCode ?? purchaseUnit?.Amount?.CurrencyCode;
                    var postAuthError = ValidatePayPalCapturedAmountAndCurrency(
                        authorizedAmount,
                        authorizedCurrency,
                        request.Amount,
                        request.CurrencyCode);
                    if (postAuthError != null)
                    {
                        return PaymentMismatch.Create(isMoneyTaken: true, postAuthError, "AMOUNT_MISMATCH", transactionId);
                    }

                    if (authorization?.Status == AuthorizationStatus.Pending)
                    {
                        return PaymentResult.Pending(transactionId, authorizedAmount);
                    }

                    var vaultDetails = ExtractVaultDetailsFromWallet(
                        authOrder.PaymentSource?.Paypal,
                        request.SavePaymentMethod);

                    return new PaymentResult
                    {
                        Success = true,
                        TransactionId = transactionId,
                        Amount = authorizedAmount,
                        Status = PaymentResultStatus.Authorized,
                        VaultedMethodDetails = vaultDetails
                    };
                }

                return authOrder.Status switch
                {
                    OrderStatus.Approved => PaymentResult.Failed(
                        "PayPal order was approved but authorization did not complete.",
                        "ORDER_NOT_AUTHORIZED"),
                    OrderStatus.Voided => PaymentResult.Declined("Payment was cancelled."),
                    null or OrderStatus._Unknown => PaymentResult.TransientFailure("PayPal returned an unrecognised order status."),
                    _ => PaymentResult.Failed($"Unexpected order status: {authOrder.Status}")
                };
            }

            // Capture the approved order
            var captureInput = new CaptureOrderInput()
            {
                Id = orderId,
                Prefer = "return=representation",
                PaypalRequestId = paypalRequestId
            };

            paymentAttempted = true;
            var order = isAlreadyFinalised
                ? existingOrder
                : (await ordersController.CaptureOrderAsync(captureInput, cancellationToken)).Data;

            if (order is null)
            {
                return PaymentResult.TransientFailure("PayPal did not confirm the capture.");
            }

            // Check if capture was successful
            if (order.Status == OrderStatus.Completed)
            {
                // Extract capture details
                var purchaseUnit = order.PurchaseUnits?.FirstOrDefault();
                var capture = purchaseUnit?.Payments?.Captures?.FirstOrDefault();
                if (capture?.Status is not null && capture.Status != CaptureStatus.Completed)
                {
                    return capture.Status switch
                    {
                        CaptureStatus.Pending => PaymentResult.Pending(capture.Id ?? order.Id ?? orderId, request.Amount ?? 0m),
                        CaptureStatus.Declined or CaptureStatus.Failed or CaptureStatus.Refunded =>
                            PaymentResult.Declined($"PayPal capture status was {capture.Status}."),
                        _ => PaymentResult.TransientFailure($"Unexpected PayPal capture status: {capture.Status}.")
                    };
                }

                var transactionId = capture?.Id ?? order.Id ?? orderId;
                var capturedAmount = decimal.TryParse(
                    capture?.Amount?.MValue,
                    NumberStyles.Number,
                    CultureInfo.InvariantCulture,
                    out var amt)
                    ? amt
                    : request.Amount ?? 0;

                var capturedCurrency = capture?.Amount?.CurrencyCode ?? purchaseUnit?.Amount?.CurrencyCode;
                var postCaptureValidationError = ValidatePayPalCapturedAmountAndCurrency(
                    capturedAmount,
                    capturedCurrency,
                    request.Amount,
                    request.CurrencyCode);
                if (postCaptureValidationError != null)
                {
                    return PaymentMismatch.Create(isMoneyTaken: true, postCaptureValidationError, "AMOUNT_MISMATCH", transactionId);
                }

                var vaultDetails = ExtractVaultDetailsFromWallet(
                    order.PaymentSource?.Paypal,
                    request.SavePaymentMethod);

                var (settlementCurrency, settlementAmount, settlementExchangeRate) = ExtractPayPalSettlement(capture?.SellerReceivableBreakdown);

                return new PaymentResult
                {
                    Success = true,
                    TransactionId = transactionId,
                    Amount = capturedAmount,
                    Status = PaymentResultStatus.Completed,
                    SettlementCurrency = settlementCurrency,
                    SettlementAmount = settlementAmount,
                    SettlementExchangeRate = settlementExchangeRate,
                    VaultedMethodDetails = vaultDetails
                };
            }

            // Handle other statuses - after calling CaptureOrderAsync, Approved means capture did not complete
            return order.Status switch
            {
                OrderStatus.Approved => PaymentResult.Failed(
                    "PayPal order was approved but capture did not complete.",
                    "ORDER_NOT_CAPTURED"),

                OrderStatus.Voided => PaymentResult.Declined(
                    "Payment was cancelled."),

                null or OrderStatus._Unknown => PaymentResult.TransientFailure(
                    "PayPal returned an unrecognised order status."),

                _ => PaymentResult.Failed(
                    $"Unexpected order status: {order.Status}")
            };
        }
        catch (ApiException ex) when (paymentAttempted && IsAmbiguousStatusCode(ex.ResponseCode))
        {
            return PaymentResult.TransientFailure(ex.Message, ex.ResponseCode.ToString());
        }
        catch (ApiException ex)
        {
            return IsDeclined(ex)
                ? PaymentResult.Declined(DescribeRefusal(ex), ex.ResponseCode.ToString())
                : PaymentResult.Failed(DescribeRefusal(ex), ex.ResponseCode.ToString());
        }
        catch (Exception ex)
        {
            return paymentAttempted
                ? PaymentResult.TransientFailure(ex.Message)
                : PaymentResult.Failed(ex.Message);
        }
    }

    private static VaultConfirmResult? ExtractVaultDetailsFromWallet(
        PaypalWalletResponse? paypalWallet,
        bool savePaymentMethod)
    {
        if (!savePaymentMethod || paypalWallet is null)
        {
            return null;
        }

        var vault = paypalWallet.Attributes?.Vault;
        if (string.IsNullOrEmpty(vault?.Id))
        {
            return null;
        }

        var email = paypalWallet.EmailAddress ?? vault.Customer?.EmailAddress;
        return new VaultConfirmResult
        {
            Success = true,
            ProviderMethodId = vault.Id,
            ProviderCustomerId = vault.Customer?.Id,
            MethodType = SavedPaymentMethodType.PayPal,
            DisplayLabel = $"PayPal - {email ?? "account"}",
            ExtendedData = new Dictionary<string, object>
            {
                ["email"] = email ?? string.Empty
            }
        };
    }

    // =====================================================
    // Express Checkout
    // =====================================================

    /// <summary>
    /// URL to the PayPal unified adapter script for express checkout.
    /// Uses the same adapter as standard checkout for consistency.
    /// </summary>
    private const string PayPalExpressAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/paypal-unified-adapter.js";

    /// <inheritdoc />
    /// <remarks>
    /// Returns PayPal JavaScript SDK configuration for express checkout methods (PayPal, Pay Later).
    /// Uses the PayPal JS SDK buttons component for a native checkout experience.
    /// </remarks>
    public override Task<ExpressCheckoutClientConfig?> GetExpressCheckoutClientConfigAsync(
        string methodAlias,
        decimal amount,
        string currency,
        CancellationToken cancellationToken = default)
    {
        // Express checkout requires configuration
        if (string.IsNullOrEmpty(_clientId))
        {
            return Task.FromResult<ExpressCheckoutClientConfig?>(null);
        }

        // Only provide config for express checkout methods
        var normalizedAlias = methodAlias.ToLowerInvariant();
        if (normalizedAlias != "paypal" && normalizedAlias != "paylater")
        {
            return Task.FromResult<ExpressCheckoutClientConfig?>(null);
        }

        // Map method alias to method type
        var methodType = normalizedAlias switch
        {
            "paypal" => PaymentMethodTypes.PayPal,
            "paylater" => PaymentMethodTypes.BuyNowPayLater,
            _ => (string?)null
        };

        // Build SDK URL with appropriate parameters
        var sdkUrl = BuildPayPalJsSdkUrl(currency, normalizedAlias);

        var config = new ExpressCheckoutClientConfig
        {
            ProviderAlias = Metadata.Alias,
            MethodAlias = methodAlias,
            MethodType = methodType,
            SdkUrl = sdkUrl,
            CustomAdapterUrl = PayPalExpressAdapterUrl,
            SdkConfig = new Dictionary<string, object>
            {
                ["clientId"] = _clientId,
                ["currency"] = currency.ToUpperInvariant(),
                ["intent"] = IntentQueryValue,
                ["fundingSource"] = normalizedAlias,
                ["environment"] = IsTestMode ? "sandbox" : "production"
            },
            IsAvailable = true
        };

        return Task.FromResult<ExpressCheckoutClientConfig?>(config);
    }

    /// <inheritdoc />
    public override async Task<ExpressCheckoutResult> ProcessExpressCheckoutAsync(
        ExpressCheckoutRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_client is null)
        {
            return ExpressCheckoutResult.Failed("PayPal is not configured.");
        }

        if (string.IsNullOrEmpty(request.PaymentToken))
        {
            return ExpressCheckoutResult.Failed("PayPal order ID is required.");
        }

        // Until capture/authorize is sent nothing can have been charged, so only failures after that are ambiguous
        var paymentAttempted = false;

        try
        {
            var ordersController = _client.OrdersController;

            // Inspect the order before capture to prevent currency/amount mismatch against the final invoice.
            var existingOrderResponse = await ordersController.GetOrderAsync(
                new GetOrderInput { Id = request.PaymentToken },
                cancellationToken);
            var existingOrder = existingOrderResponse.Data;
            if (existingOrder is null)
            {
                return ExpressCheckoutResult.Failed("PayPal order not found.");
            }

            var invoiceId = request.ProviderData?.TryGetValue("invoiceId", out var rawInvoiceId) == true
                ? TryParseGuid(rawInvoiceId)
                : null;
            var takenId = FindTakenPayment(existingOrder, invoiceId ?? Guid.Empty);
            var preCaptureError = ValidatePayPalOrderAgainstExpected(
                existingOrder,
                expectedInvoiceId: Guid.Empty, // Express orders may be created before the invoice exists
                expectedAmount: request.Amount,
                expectedCurrency: request.Currency);
            if (preCaptureError != null)
            {
                return takenId != null
                    ? PaymentMismatch.CreateExpress(preCaptureError, "AMOUNT_MISMATCH", takenId)
                    : ExpressCheckoutResult.Failed(preCaptureError, "AMOUNT_MISMATCH");
            }

            string? expressRequestId = null;
            if (request.ProviderData?.TryGetValue("idempotencyKey", out var idemKey) == true &&
                !string.IsNullOrWhiteSpace(idemKey))
            {
                expressRequestId = TruncateRequestId(idemKey.Trim());
            }

            var isAlreadyFinalised = IsAlreadyFinalisedForInvoice(existingOrder, invoiceId ?? Guid.Empty);
            if (takenId != null && !isAlreadyFinalised)
            {
                // Paid earlier, but linking the order to the invoice failed. PayPal would refuse a second capture.
                return PaymentMismatch.CreateExpress("PayPal does not say which order this payment is for.", "ORDER_MISMATCH", takenId);
            }

            if (invoiceId.HasValue && !isAlreadyFinalised)
            {
                await BindExpressOrderToInvoiceAsync(request.PaymentToken, existingOrder, invoiceId.Value, cancellationToken);
            }

            // Handle Authorize-only orders
            if (existingOrder.Intent == CheckoutPaymentIntent.Authorize ||
                (!isAlreadyFinalised && _captureIntent == CheckoutPaymentIntent.Authorize))
            {
                var authorizeInput = new AuthorizeOrderInput()
                {
                    Id = request.PaymentToken,
                    Prefer = "return=representation",
                    PaypalRequestId = expressRequestId
                };

                paymentAttempted = true;
                var authOrder = isAlreadyFinalised
                    ? ToAuthorizeResponse(existingOrder)
                    : (await ordersController.AuthorizeOrderAsync(authorizeInput, cancellationToken)).Data;
                if (authOrder is null)
                {
                    return ExpressCheckoutResult.TransientFailure("PayPal did not confirm the authorization.");
                }

                if (authOrder.Status == OrderStatus.Completed)
                {
                    var purchaseUnit = authOrder.PurchaseUnits?.FirstOrDefault();
                    var authorization = purchaseUnit?.Payments?.Authorizations?.FirstOrDefault();
                    if (authorization?.Status is AuthorizationStatus.Denied or AuthorizationStatus.Voided)
                    {
                        return ExpressCheckoutResult.Failed($"PayPal authorization status was {authorization.Status}.");
                    }

                    if (authorization?.Status is not (null or AuthorizationStatus.Created or AuthorizationStatus.Pending))
                    {
                        return ExpressCheckoutResult.TransientFailure($"Unexpected PayPal authorization status: {authorization.Status}.");
                    }

                    var transactionId = authorization?.Id ?? authOrder.Id ?? request.PaymentToken;
                    var authorizedAmount = decimal.TryParse(
                        authorization?.Amount?.MValue,
                        NumberStyles.Number,
                        CultureInfo.InvariantCulture,
                        out var amt)
                        ? amt
                        : request.Amount;

                    var authorizedCurrency = authorization?.Amount?.CurrencyCode ?? purchaseUnit?.Amount?.CurrencyCode;
                    var postAuthError = ValidatePayPalCapturedAmountAndCurrency(
                        authorizedAmount,
                        authorizedCurrency,
                        request.Amount,
                        request.Currency);
                    if (postAuthError != null)
                    {
                        return PaymentMismatch.CreateExpress(postAuthError, "AMOUNT_MISMATCH", transactionId);
                    }

                    if (authorization?.Status == AuthorizationStatus.Pending)
                    {
                        return ExpressCheckoutResult.Pending(transactionId, authorizedAmount);
                    }

                    var expressAuthResult = ExpressCheckoutResult.Completed(
                        transactionId: transactionId,
                        amount: authorizedAmount);
                    expressAuthResult.Status = PaymentResultStatus.Authorized;
                    return expressAuthResult;
                }

                return authOrder.Status switch
                {
                    OrderStatus.Approved => ExpressCheckoutResult.Failed(
                        "PayPal order was approved but authorization did not complete.",
                        errorCode: "ORDER_NOT_AUTHORIZED"),
                    OrderStatus.Voided => ExpressCheckoutResult.Failed(
                        "Payment was cancelled.",
                        errorCode: "VOIDED"),
                    null or OrderStatus._Unknown => ExpressCheckoutResult.TransientFailure(
                        "PayPal returned an unrecognised order status."),
                    _ => ExpressCheckoutResult.Failed(
                        $"Unexpected order status: {authOrder.Status}",
                        errorCode: authOrder.Status?.ToString())
                };
            }

            // Capture the approved order
            // The PaymentToken is the PayPal Order ID that was approved
            var captureInput = new CaptureOrderInput()
            {
                Id = request.PaymentToken,
                Prefer = "return=representation",
                PaypalRequestId = expressRequestId
            };

            paymentAttempted = true;
            var order = isAlreadyFinalised
                ? existingOrder
                : (await ordersController.CaptureOrderAsync(captureInput, cancellationToken)).Data;

            if (order is null)
            {
                return ExpressCheckoutResult.TransientFailure("PayPal did not confirm the capture.");
            }

            if (order.Status == OrderStatus.Completed)
            {
                // Extract capture details
                var purchaseUnit = order.PurchaseUnits?.FirstOrDefault();
                var capture = purchaseUnit?.Payments?.Captures?.FirstOrDefault();
                if (capture?.Status is not null &&
                    capture.Status != CaptureStatus.Completed &&
                    capture.Status != CaptureStatus.Pending)
                {
                    return capture.Status is CaptureStatus.Declined or CaptureStatus.Failed or CaptureStatus.Refunded
                        ? ExpressCheckoutResult.Failed($"PayPal capture status was {capture.Status}.")
                        : ExpressCheckoutResult.TransientFailure($"Unexpected PayPal capture status: {capture.Status}.");
                }

                var transactionId = capture?.Id ?? order.Id ?? request.PaymentToken;
                var capturedAmount = decimal.TryParse(
                    capture?.Amount?.MValue,
                    NumberStyles.Number,
                    CultureInfo.InvariantCulture,
                    out var amt)
                    ? amt
                    : request.Amount;

                var capturedCurrency = capture?.Amount?.CurrencyCode ?? purchaseUnit?.Amount?.CurrencyCode;
                var postCaptureError = ValidatePayPalCapturedAmountAndCurrency(
                    capturedAmount,
                    capturedCurrency,
                    request.Amount,
                    request.Currency);
                if (postCaptureError != null)
                {
                    return PaymentMismatch.CreateExpress(postCaptureError, "AMOUNT_MISMATCH", transactionId);
                }

                if (capture?.Status == CaptureStatus.Pending)
                {
                    return ExpressCheckoutResult.Pending(transactionId, capturedAmount);
                }

                var (settlementCurrency, settlementAmount, settlementExchangeRate) = ExtractPayPalSettlement(capture?.SellerReceivableBreakdown);
                var expressResult = ExpressCheckoutResult.Completed(
                    transactionId: transactionId,
                    amount: capturedAmount);
                expressResult.SettlementCurrency = settlementCurrency;
                expressResult.SettlementAmount = settlementAmount;
                expressResult.SettlementExchangeRate = settlementExchangeRate;
                return expressResult;
            }

            return order.Status switch
            {
                OrderStatus.Approved => ExpressCheckoutResult.Failed(
                    "PayPal order was approved but capture did not complete.",
                    errorCode: "ORDER_NOT_CAPTURED"),

                OrderStatus.Voided => ExpressCheckoutResult.Failed(
                    "Payment was cancelled.",
                    errorCode: "VOIDED"),

                null or OrderStatus._Unknown => ExpressCheckoutResult.TransientFailure(
                    "PayPal returned an unrecognised order status."),

                _ => ExpressCheckoutResult.Failed(
                    $"Unexpected order status: {order.Status}",
                    errorCode: order.Status?.ToString())
            };
        }
        catch (ApiException ex) when (paymentAttempted && IsAmbiguousStatusCode(ex.ResponseCode))
        {
            return ExpressCheckoutResult.TransientFailure(ex.Message, ex.ResponseCode.ToString());
        }
        catch (ApiException ex)
        {
            var failure = ExpressCheckoutResult.Failed(DescribeRefusal(ex), ex.ResponseCode.ToString());
            failure.IsDefinitive = IsDeclined(ex);
            return failure;
        }
        catch (Exception ex)
        {
            return paymentAttempted
                ? ExpressCheckoutResult.TransientFailure(ex.Message)
                : ExpressCheckoutResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Express orders are created before the invoice exists. PayPal copies custom_id onto the capture, and it is the only
    /// link the webhooks have back to the invoice when a capture is pending or its response was lost.
    /// </summary>
    private async Task BindExpressOrderToInvoiceAsync(
        string orderId,
        PaypalServerSdk.Standard.Models.Order order,
        Guid invoiceId,
        CancellationToken cancellationToken)
    {
        var purchaseUnit = order.PurchaseUnits?.FirstOrDefault();
        if (TryParseGuid(purchaseUnit?.CustomId) == invoiceId)
        {
            return;
        }

        try
        {
            await _client!.OrdersController.PatchOrderAsync(
                new PatchOrderInput
                {
                    Id = orderId,
                    Body =
                    [
                        new Patch
                        {
                            Op = PatchOp.Add,
                            Path = $"/purchase_units/@reference_id=='{purchaseUnit?.ReferenceId ?? "default"}'/custom_id",
                            MValue = JsonValue.FromString(invoiceId.ToString())
                        }
                    ]
                },
                cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The capture itself is usually confirmed synchronously, so don't lose the sale over the fallback link
            _logger?.LogWarning(
                ex,
                "Could not link PayPal express order {OrderId} to invoice {InvoiceId}; its webhooks will not be matched.",
                orderId,
                invoiceId);
        }
    }

    /// <summary>
    /// Whether an earlier attempt for this invoice already captured/authorized the order. PayPal rejects a second
    /// capture (ORDER_ALREADY_CAPTURED), which would otherwise be reported as a decline of a paid order.
    /// </summary>
    private static bool IsAlreadyFinalisedForInvoice(PaypalServerSdk.Standard.Models.Order order, Guid invoiceId)
    {
        var purchaseUnit = order.PurchaseUnits?.FirstOrDefault();
        return invoiceId != Guid.Empty &&
               order.Status == OrderStatus.Completed &&
               TryParseGuid(purchaseUnit?.CustomId) == invoiceId &&
               (purchaseUnit?.Payments?.Captures?.Count > 0 || purchaseUnit?.Payments?.Authorizations?.Count > 0);
    }

    /// <summary>
    /// The payment that an earlier request already made with this PayPal order, unless the order names another invoice.
    /// </summary>
    private static string? FindTakenPayment(PaypalServerSdk.Standard.Models.Order order, Guid invoiceId)
    {
        var purchaseUnit = order.PurchaseUnits?.FirstOrDefault();
        var namedInvoice = purchaseUnit?.CustomId ?? purchaseUnit?.ReferenceId;
        if (order.Status != OrderStatus.Completed ||
            (!string.IsNullOrWhiteSpace(namedInvoice) &&
             !string.Equals(namedInvoice, "default", StringComparison.OrdinalIgnoreCase) && // PayPal's own value for "not given"
             TryParseGuid(namedInvoice) != invoiceId))
        {
            return null;
        }

        var capture = purchaseUnit?.Payments?.Captures?.FirstOrDefault();
        if (capture != null)
        {
            return capture.Status is CaptureStatus.Declined or CaptureStatus.Failed or CaptureStatus.Refunded ? null : capture.Id ?? order.Id;
        }

        var authorization = purchaseUnit?.Payments?.Authorizations?.FirstOrDefault();
        return authorization == null || authorization.Status is AuthorizationStatus.Denied or AuthorizationStatus.Voided
            ? null
            : authorization.Id ?? order.Id;
    }

    private static OrderAuthorizeResponse ToAuthorizeResponse(PaypalServerSdk.Standard.Models.Order order) => new()
    {
        Id = order.Id,
        Status = order.Status,
        Payer = order.Payer,
        PaymentSource = new OrderAuthorizeResponsePaymentSource { Paypal = order.PaymentSource?.Paypal },
        PurchaseUnits = order.PurchaseUnits
    };

    /// <summary>
    /// Whether a charge request's response leaves the outcome unknown. Other 4xx responses mean nothing was charged.
    /// </summary>
    private static bool IsAmbiguousStatusCode(int statusCode) => statusCode is < 400 or 408 or >= 500;

    /// <summary>
    /// Patches an in-progress PayPal Express Checkout order server-side after a shipping address
    /// or shipping option change in the PayPal popup.
    /// </summary>
    public Task<(bool Success, string? ErrorMessage)> PatchExpressOrderAsync(
        string orderId,
        decimal total,
        string currency,
        decimal? shippingAmount,
        decimal? taxAmount,
        IReadOnlyList<ExpressQuoteShippingOptionDto>? shippingOptions,
        CancellationToken ct = default) =>
        PatchExpressOrderAsync(
            orderId,
            total,
            currency,
            shippingAmount,
            taxAmount,
            shippingOptions,
            discountAmount: null,
            ct: ct);

    /// <summary>
    /// Patches an in-progress PayPal Express Checkout order server-side after a shipping address
    /// or shipping option change in the PayPal popup, including optional discount/gift-card deductions
    /// in the PayPal amount breakdown.
    /// </summary>
    public async Task<(bool Success, string? ErrorMessage)> PatchExpressOrderAsync(
        string orderId,
        decimal total,
        string currency,
        decimal? shippingAmount,
        decimal? taxAmount,
        IReadOnlyList<ExpressQuoteShippingOptionDto>? shippingOptions,
        decimal? discountAmount,
        CancellationToken ct = default)
    {
        if (_client is null)
        {
            return (false, "PayPal is not configured.");
        }

        if (string.IsNullOrWhiteSpace(orderId))
        {
            return (false, "PayPal order ID is required.");
        }

        if (string.IsNullOrWhiteSpace(currency))
        {
            return (false, "Currency code is required.");
        }

        var normalizedCurrency = currency.Trim().ToUpperInvariant();
        var decimals = GetPayPalDecimalPlaces(normalizedCurrency);
        var roundedTotal = Math.Round(Math.Max(0m, total), decimals, MidpointRounding.AwayFromZero);

        var amountWithBreakdown = new AmountWithBreakdown
        {
            CurrencyCode = normalizedCurrency,
            MValue = FormatPayPalAmount(roundedTotal, normalizedCurrency)
        };

        var discountVal = Math.Round(Math.Max(0m, discountAmount ?? 0m), decimals, MidpointRounding.AwayFromZero);

        if (shippingAmount.HasValue || taxAmount.HasValue || discountVal > 0m)
        {
            var shipVal = Math.Round(Math.Max(0m, shippingAmount ?? 0m), decimals, MidpointRounding.AwayFromZero);
            var taxVal = Math.Round(Math.Max(0m, taxAmount ?? 0m), decimals, MidpointRounding.AwayFromZero);
            var itemTotalVal = Math.Round(roundedTotal + discountVal - shipVal - taxVal, decimals, MidpointRounding.AwayFromZero);

            if (itemTotalVal >= 0m && itemTotalVal + shipVal + taxVal - discountVal == roundedTotal)
            {
                var breakdown = new AmountBreakdown
                {
                    ItemTotal = new Money
                    {
                        CurrencyCode = normalizedCurrency,
                        MValue = FormatPayPalAmount(itemTotalVal, normalizedCurrency)
                    },
                    Shipping = new Money
                    {
                        CurrencyCode = normalizedCurrency,
                        MValue = FormatPayPalAmount(shipVal, normalizedCurrency)
                    },
                    TaxTotal = new Money
                    {
                        CurrencyCode = normalizedCurrency,
                        MValue = FormatPayPalAmount(taxVal, normalizedCurrency)
                    }
                };

                if (discountVal > 0m)
                {
                    breakdown.Discount = new Money
                    {
                        CurrencyCode = normalizedCurrency,
                        MValue = FormatPayPalAmount(discountVal, normalizedCurrency)
                    };
                }

                amountWithBreakdown.Breakdown = breakdown;
            }
        }

        var amountPatch = new Patch
        {
            Op = PatchOp.Replace,
            Path = "/purchase_units/@reference_id=='default'/amount",
            MValue = JsonValue.FromObject(amountWithBreakdown)
        };

        List<Patch> patches = [amountPatch];
        List<ShippingOption>? mappedShippingOptions = null;

        // PayPal Orders v2 only supports a single shipping selector per order; omit /shipping/options for multi-warehouse quotes.
        var isMultiWarehouse = shippingOptions is { Count: > 0 } &&
            shippingOptions.Select(o => o.GroupId).Distinct().Count() > 1;

        if (!isMultiWarehouse && shippingOptions is { Count: > 0 })
        {
            var expectedSelectedShipVal = shippingAmount.HasValue
                ? Math.Round(Math.Max(0m, shippingAmount.Value), decimals, MidpointRounding.AwayFromZero)
                : (decimal?)null;
            var hasSelected = false;
            mappedShippingOptions = new List<ShippingOption>(shippingOptions.Count);
            foreach (var opt in shippingOptions)
            {
                var isSelected = opt.IsSelected && !hasSelected;
                if (isSelected)
                {
                    hasSelected = true;
                }

                var optAmount = isSelected && expectedSelectedShipVal.HasValue
                    ? expectedSelectedShipVal.Value
                    : Math.Max(0m, opt.Amount);

                mappedShippingOptions.Add(new ShippingOption
                {
                    Id = opt.SelectionKey,
                    Label = opt.Name.Length <= 127 ? opt.Name : opt.Name[..127],
                    Type = ShippingType.Shipping,
                    Selected = isSelected,
                    Amount = new Money
                    {
                        CurrencyCode = normalizedCurrency,
                        MValue = FormatPayPalAmount(optAmount, normalizedCurrency)
                    }
                });
            }

            if (!hasSelected && mappedShippingOptions.Count > 0)
            {
                mappedShippingOptions[0].Selected = true;
                if (expectedSelectedShipVal.HasValue)
                {
                    mappedShippingOptions[0].Amount = new Money
                    {
                        CurrencyCode = normalizedCurrency,
                        MValue = FormatPayPalAmount(expectedSelectedShipVal.Value, normalizedCurrency)
                    };
                }
            }

            patches.Add(new Patch
            {
                Op = PatchOp.Add,
                Path = "/purchase_units/@reference_id=='default'/shipping/options",
                MValue = JsonValue.FromArray(mappedShippingOptions)
            });
        }

        try
        {
            await _client.OrdersController.PatchOrderAsync(
                new PatchOrderInput
                {
                    Id = orderId,
                    Body = patches
                },
                ct);
            return (true, null);
        }
        catch (ApiException ex) when (patches.Count > 1 && mappedShippingOptions is not null)
        {
            _logger?.LogWarning(
                ex,
                "PayPal PatchOrderAsync with Add /shipping/options failed for order {OrderId}; retrying with Replace /shipping/options.",
                orderId);
            try
            {
                var replaceShippingPatch = new Patch
                {
                    Op = PatchOp.Replace,
                    Path = "/purchase_units/@reference_id=='default'/shipping/options",
                    MValue = JsonValue.FromArray(mappedShippingOptions)
                };

                await _client.OrdersController.PatchOrderAsync(
                    new PatchOrderInput
                    {
                        Id = orderId,
                        Body = [amountPatch, replaceShippingPatch]
                    },
                    ct);
                return (true, null);
            }
            catch (ApiException replaceEx)
            {
                _logger?.LogWarning(
                    replaceEx,
                    "PayPal PatchOrderAsync with Replace /shipping/options failed for order {OrderId}; retrying amount-only patch.",
                    orderId);
                try
                {
                    await _client.OrdersController.PatchOrderAsync(
                        new PatchOrderInput
                        {
                            Id = orderId,
                            Body = [amountPatch]
                        },
                        ct);
                    return (true, null);
                }
                catch (ApiException retryEx)
                {
                    _logger?.LogWarning(retryEx, "PayPal amount-only PatchOrderAsync failed for order {OrderId}.", orderId);
                    return (false, "Unable to update PayPal order total for this shipping destination.");
                }
            }
        }
        catch (ApiException ex)
        {
            _logger?.LogWarning(ex, "PayPal PatchOrderAsync failed for order {OrderId}.", orderId);
            return (false, "Unable to update PayPal order total for this shipping destination.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Unexpected error patching PayPal order {OrderId}.", orderId);
            return (false, "Unable to update PayPal order total.");
        }
    }

    // =====================================================
    // Capture & Void (Auth & Capture flow)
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
        if (_client is null)
        {
            return PaymentCaptureResult.Failure("PayPal is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentCaptureResult.Failure("Authorization transaction ID is required.");
        }

        if (amount.HasValue && amount.Value <= 0m)
        {
            return PaymentCaptureResult.Failure("Capture amount must be greater than zero.");
        }

        try
        {
            var paymentsController = _client.PaymentsController;

            var captureInput = new CaptureAuthorizedPaymentInput()
            {
                AuthorizationId = transactionId,
                Prefer = "return=representation",
                PaypalRequestId = TruncateRequestId(request.IdempotencyKey is { } key ? $"cap-{key}" : $"cap-{transactionId}-{Guid.NewGuid():N}")
            };

            // Add capture request body if partial amount specified
            if (amount.HasValue)
            {
                var captureCurrency = !string.IsNullOrWhiteSpace(currencyCode)
                    ? currencyCode.Trim().ToUpperInvariant()
                    : null;

                if (string.IsNullOrWhiteSpace(captureCurrency))
                {
                    // Get the authorization to determine the exact currency (never fall back to USD)
                    var authInput = new GetAuthorizedPaymentInput() { AuthorizationId = transactionId };
                    var authResponse = await paymentsController.GetAuthorizedPaymentAsync(authInput, cancellationToken);
                    var authorization = authResponse.Data;
                    captureCurrency = authorization?.Amount?.CurrencyCode?.Trim().ToUpperInvariant();
                }

                if (string.IsNullOrWhiteSpace(captureCurrency))
                {
                    return PaymentCaptureResult.Failure(
                        "Unable to determine currency for PayPal authorization capture.");
                }

                captureInput.Body = new CaptureRequest()
                {
                    Amount = new Money()
                    {
                        CurrencyCode = captureCurrency,
                        MValue = FormatPayPalAmount(amount.Value, captureCurrency)
                    },
                    // Release remaining authorization hold immediately so buyer funds are not frozen for 29 days
                    FinalCapture = true
                };
            }

            var response = await paymentsController.CaptureAuthorizedPaymentAsync(captureInput, cancellationToken);
            var capture = response.Data;

            if (capture is null)
            {
                return CaptureFailure.Unclear("PayPal gave no details of the capture.");
            }

            if (capture.Status is CaptureStatus.Declined or CaptureStatus.Failed)
            {
                return PaymentCaptureResult.Failure(
                    $"PayPal capture status was {capture.Status}.",
                    capture.Status.ToString());
            }

            if (capture.Status is not null &&
                capture.Status != CaptureStatus.Completed &&
                capture.Status != CaptureStatus.Pending)
            {
                return CaptureFailure.Unclear($"Unexpected PayPal capture status: {capture.Status}.");
            }

            var capturedAmount = decimal.TryParse(
                capture.Amount?.MValue,
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var amt)
                ? amt
                : amount ?? 0;

            if (capture.Status == CaptureStatus.Pending)
            {
                return PaymentCaptureResult.Pending(
                    transactionId: capture.Id ?? transactionId,
                    amount: capturedAmount,
                    replacePaymentTransactionId: true);
            }

            return PaymentCaptureResult.Successful(
                transactionId: capture.Id ?? transactionId,
                amount: capturedAmount,
                replacePaymentTransactionId: true);
        }
        catch (ApiException ex)
        {
            return CaptureFailure.FromStatus(ex.ResponseCode, DescribeRefusal(ex), ex.ResponseCode.ToString());
        }
        catch (Exception ex)
        {
            return CaptureFailure.FromException(ex, ex.Message);
        }
    }

    /// <inheritdoc />
    public override async Task<PaymentVoidResult> VoidPaymentAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        if (_client is null)
        {
            return PaymentVoidResult.Failure("PayPal is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentVoidResult.Failure("Authorization transaction ID is required.");
        }

        try
        {
            var voidInput = new VoidPaymentInput
            {
                AuthorizationId = transactionId,
                PaypalRequestId = TruncateRequestId($"void-{transactionId}-{Guid.NewGuid():N}"),
                Prefer = "return=representation"
            };

            var response = await _client.PaymentsController.VoidPaymentAsync(voidInput, cancellationToken);
            var voided = response?.Data;
            if (voided?.Status is not null && voided.Status != AuthorizationStatus.Voided)
            {
                return PaymentVoidResult.Failure(
                    $"PayPal void returned unexpected status: {voided.Status}.",
                    voided.Status.ToString());
            }

            return PaymentVoidResult.Successful(voided?.Id ?? transactionId);
        }
        catch (ApiException ex)
        {
            return PaymentVoidResult.Failure(
                errorMessage: DescribeRefusal(ex),
                errorCode: ex.ResponseCode.ToString());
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
        Merchello.Core.Payments.Models.RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_client is null)
        {
            return RefundResult.Refused("PayPal is not configured.");
        }

        var isSent = false;
        try
        {
            var paymentsController = _client.PaymentsController;

            var refundInput = new RefundCapturedPaymentInput()
            {
                CaptureId = request.TransactionId,
                Prefer = "return=representation",
                PaypalRequestId = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
                    ? GetRefundRequestId(request.IdempotencyKey)
                    : TruncateRequestId($"ref-{request.TransactionId}-{Guid.NewGuid():N}")
            };

            // Add refund request body if partial amount or reason specified
            if (request.Amount.HasValue || !string.IsNullOrEmpty(request.Reason))
            {
                var refundRequestBody = new PaypalServerSdk.Standard.Models.RefundRequest();

                if (request.Amount.HasValue)
                {
                    // Prefer caller-supplied currency to avoid extra round-trip; fall back to fetching original capture
                    var refundCurrency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
                        ? request.CurrencyCode.Trim().ToUpperInvariant()
                        : null;

                    if (string.IsNullOrWhiteSpace(refundCurrency))
                    {
                        var getInput = new GetCapturedPaymentInput() { CaptureId = request.TransactionId };
                        var captureResponse = await paymentsController.GetCapturedPaymentAsync(getInput, cancellationToken);
                        refundCurrency = captureResponse.Data?.Amount?.CurrencyCode?.Trim().ToUpperInvariant();
                    }

                    if (string.IsNullOrWhiteSpace(refundCurrency))
                    {
                        return RefundResult.Refused(
                            "Unable to determine currency for PayPal refund.");
                    }

                    refundRequestBody.Amount = new Money()
                    {
                        CurrencyCode = refundCurrency,
                        MValue = FormatPayPalAmount(request.Amount.Value, refundCurrency)
                    };
                }

                if (!string.IsNullOrEmpty(request.Reason))
                {
                    refundRequestBody.NoteToPayer = request.Reason.Length <= 255
                        ? request.Reason
                        : request.Reason[..255];
                }

                refundInput.Body = refundRequestBody;
            }

            isSent = true;
            var response = await paymentsController.RefundCapturedPaymentAsync(refundInput, cancellationToken);
            var refund = response.Data;

            if (refund is null)
            {
                return RefundResult.Failure("Failed to process PayPal refund.");
            }

            if (refund.Status is RefundStatus.Failed or RefundStatus.Cancelled)
            {
                return RefundResult.Refused(
                    $"PayPal refund status was {refund.Status}.",
                    refund.Status.ToString());
            }

            if (refund.Status is not null &&
                refund.Status != RefundStatus.Completed &&
                refund.Status != RefundStatus.Pending)
            {
                return RefundResult.Failure(
                    $"Unexpected PayPal refund status: {refund.Status}.",
                    refund.Status.ToString());
            }

            var refundedAmount = decimal.TryParse(
                refund.Amount?.MValue,
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var amt)
                ? amt
                : request.Amount ?? 0;

            return RefundResult.Successful(
                refundTransactionId: refund.Id ?? $"refund_{request.TransactionId}",
                amount: refundedAmount);
        }
        catch (ApiException ex)
        {
            return isSent
                ? RefundFailure.FromStatus(ex.ResponseCode, DescribeRefusal(ex), ex.ResponseCode.ToString())
                : RefundResult.Refused(DescribeRefusal(ex), ex.ResponseCode.ToString());
        }
        catch (Exception ex)
        {
            return RefundFailure.FromException(ex, ex.Message, isSent);
        }
    }

    // =====================================================
    // Webhooks
    // =====================================================

    /// <inheritdoc />
    /// <remarks>
    /// Validates the webhook signature by calling PayPal's verify-webhook-signature API.
    /// This ensures the webhook is authentic and hasn't been tampered with.
    /// </remarks>
    public override async Task<bool> ValidateWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(_clientId) || string.IsNullOrEmpty(_webhookId))
        {
            return false;
        }

        var clientSecret = Configuration?.GetValue("clientSecret");
        if (string.IsNullOrEmpty(clientSecret))
        {
            return false;
        }

        // Get required headers (case-insensitive lookup)
        var transmissionId = GetHeaderValue(headers, "PAYPAL-TRANSMISSION-ID");
        var transmissionTime = GetHeaderValue(headers, "PAYPAL-TRANSMISSION-TIME");
        var certUrl = GetHeaderValue(headers, "PAYPAL-CERT-URL");
        var authAlgo = GetHeaderValue(headers, "PAYPAL-AUTH-ALGO");
        var transmissionSig = GetHeaderValue(headers, "PAYPAL-TRANSMISSION-SIG");

        // All required headers must be present
        if (string.IsNullOrEmpty(transmissionId) ||
            string.IsNullOrEmpty(transmissionTime) ||
            string.IsNullOrEmpty(certUrl) ||
            string.IsNullOrEmpty(authAlgo) ||
            string.IsNullOrEmpty(transmissionSig))
        {
            return false;
        }

        // Enforce replay freshness window on signed PAYPAL-TRANSMISSION-TIME header
        if (!DateTimeOffset.TryParse(
                transmissionTime.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsedTransmissionTime) ||
            DateTimeOffset.UtcNow - parsedTransmissionTime > MaxWebhookAge ||
            parsedTransmissionTime - DateTimeOffset.UtcNow > MaxWebhookClockSkew)
        {
            return false;
        }

        // Validate that we have a valid JSON payload (trim leading whitespace / UTF-8 BOM)
        var trimmedPayload = payload?.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (string.IsNullOrEmpty(trimmedPayload) || !trimmedPayload.StartsWith('{') || !IsJson(trimmedPayload))
        {
            return false;
        }

        // Call PayPal's verify-webhook-signature API
        return await VerifyWebhookSignatureAsync(
            transmissionId,
            transmissionTime,
            certUrl,
            authAlgo,
            transmissionSig,
            trimmedPayload,
            cancellationToken);
    }

    /// <summary>
    /// Gets a header value with case-insensitive key lookup.
    /// </summary>
    private static string? GetHeaderValue(IDictionary<string, string> headers, string key)
    {
        if (headers.TryGetValue(key, out var value))
        {
            return value;
        }

        if (headers.TryGetValue(key.ToLowerInvariant(), out value))
        {
            return value;
        }

        // Try mixed case variations
        foreach (var kvp in headers)
        {
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return kvp.Value;
            }
        }

        return null;
    }

    private static bool IsJson(string text)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Asks PayPal whether it sent this event. Throws when PayPal gives no verdict, because "invalid" would be wrong.
    /// </summary>
    private async Task<bool> VerifyWebhookSignatureAsync(
        string transmissionId,
        string transmissionTime,
        string certUrl,
        string authAlgo,
        string transmissionSig,
        string webhookPayload,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("auth_algo", authAlgo);
            writer.WriteString("cert_url", certUrl);
            writer.WriteString("transmission_id", transmissionId);
            writer.WriteString("transmission_sig", transmissionSig);
            writer.WriteString("transmission_time", transmissionTime);
            writer.WriteString("webhook_id", _webhookId);

            // The signature covers the text as PayPal wrote it: serializing it again changes spaces, accents and quotes
            writer.WritePropertyName("webhook_event");
            writer.WriteRawValue(webhookPayload, skipInputValidation: true);
            writer.WriteEndObject();
        }

        var (success, statusCode, body, errorMessage) = await SendPayPalRestRequestAsync(
            HttpMethod.Post,
            "/v1/notifications/verify-webhook-signature",
            jsonBody: Encoding.UTF8.GetString(buffer.ToArray()),
            cancellationToken: cancellationToken);

        if (!success)
        {
            if (statusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
            {
                _logger?.LogWarning(
                    "PayPal refused to check a webhook signature ({StatusCode}). Check that the webhook ID in the PayPal settings is right.",
                    (int)statusCode);
                return false;
            }

            throw new HttpRequestException(
                errorMessage ?? $"PayPal could not check the webhook signature (HTTP {(int)statusCode}).",
                inner: null,
                statusCode);
        }

        using var verifyDoc = JsonDocument.Parse(body);
        if (verifyDoc.RootElement.ValueKind != JsonValueKind.Object ||
            !verifyDoc.RootElement.TryGetProperty("verification_status", out var status) ||
            status.ValueKind != JsonValueKind.String)
        {
            throw new HttpRequestException("PayPal did not say whether the webhook signature is valid.");
        }

        return string.Equals(status.GetString(), "SUCCESS", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public override async Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        if (_client is null)
        {
            return WebhookProcessingResult.Failure("PayPal is not configured.");
        }

        try
        {
            // Parse the webhook payload
            var trimmedPayload = payload?.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (string.IsNullOrWhiteSpace(trimmedPayload))
            {
                return WebhookProcessingResult.Failure("Could not parse webhook payload.");
            }

            var webhookEvent = JsonSerializer.Deserialize<PayPalWebhookEvent>(trimmedPayload, WebhookJsonOptions);

            if (webhookEvent is null)
            {
                return WebhookProcessingResult.Failure("Could not parse webhook payload.");
            }

            return await ProcessPayPalEventAsync(webhookEvent, cancellationToken);
        }
        catch (JsonException ex)
        {
            return WebhookProcessingResult.Failure($"Invalid JSON payload: {ex.Message}");
        }
        catch (Exception ex)
        {
            return WebhookProcessingResult.Failure($"PayPal error: {ex.Message}");
        }
    }

    /// <summary>
    /// Process a PayPal webhook event.
    /// </summary>
    private async Task<WebhookProcessingResult> ProcessPayPalEventAsync(
        PayPalWebhookEvent webhookEvent,
        CancellationToken cancellationToken)
    {
        return webhookEvent.EventType switch
        {
            "CHECKOUT.ORDER.APPROVED" => HandleOrderApproved(webhookEvent),
            "PAYMENT.CAPTURE.COMPLETED" => HandleCaptureCompleted(webhookEvent),
            "PAYMENT.CAPTURE.DENIED" or "PAYMENT.CAPTURE.DECLINED" => HandleCaptureDenied(webhookEvent),
            "PAYMENT.CAPTURE.REFUNDED" => HandleCaptureRefunded(webhookEvent),
            "PAYMENT.REFUND.FAILED" when !string.IsNullOrWhiteSpace(webhookEvent.Resource?.Id) =>
                HandleRefundFailed(webhookEvent),
            "PAYMENT.CAPTURE.REVERSED" => HandleCaptureReversed(webhookEvent),
            "PAYMENT.AUTHORIZATION.CREATED" => HandleAuthorizationCreated(webhookEvent),
            "PAYMENT.AUTHORIZATION.VOIDED" => HandleAuthorizationVoided(webhookEvent),
            "INVOICING.INVOICE.PAID" => HandleInvoicingInvoicePaid(webhookEvent),
            "INVOICING.INVOICE.CANCELLED" => HandleInvoicingInvoiceCancelled(webhookEvent),
            "CUSTOMER.DISPUTE.CREATED" => await HandleDisputeCreatedAsync(webhookEvent, cancellationToken),
            "CUSTOMER.DISPUTE.RESOLVED" => await HandleDisputeResolvedAsync(webhookEvent, cancellationToken),
            "PAYMENT.SALE.COMPLETED" when !string.IsNullOrWhiteSpace(webhookEvent.Resource?.BillingAgreementId) =>
                HandlePayPalSubscriptionRenewal(webhookEvent),
            "PAYMENT.SALE.REFUNDED" or "PAYMENT.SALE.REVERSED" =>
                HandleSaleRefundedOrReversed(webhookEvent),
            "BILLING.SUBSCRIPTION.PAYMENT.FAILED" =>
                HandlePayPalSubscriptionLifecycle(webhookEvent, WebhookEventType.SubscriptionPaymentFailed),
            "BILLING.SUBSCRIPTION.CANCELLED" =>
                HandlePayPalSubscriptionLifecycle(webhookEvent, WebhookEventType.SubscriptionCancelled),
            "BILLING.SUBSCRIPTION.SUSPENDED" =>
                HandlePayPalSubscriptionLifecycle(webhookEvent, WebhookEventType.SubscriptionPaused),
            "BILLING.SUBSCRIPTION.ACTIVATED" or "BILLING.SUBSCRIPTION.RE-ACTIVATED" =>
                HandlePayPalSubscriptionLifecycle(webhookEvent, WebhookEventType.SubscriptionResumed),
            "BILLING.SUBSCRIPTION.EXPIRED" =>
                HandlePayPalSubscriptionLifecycle(webhookEvent, WebhookEventType.SubscriptionEnded),
            // Such as a new plan that the buyer approved. The subscription is still ACTIVE after a failed payment, so the
            // status says nothing new.
            "BILLING.SUBSCRIPTION.UPDATED" when string.Equals(webhookEvent.Resource?.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase) =>
                HandlePayPalSubscriptionLifecycle(webhookEvent, WebhookEventType.SubscriptionResumed, keepsStatus: true),
            "VAULT.PAYMENT-TOKEN.CREATED" => HandleVaultPaymentTokenCreated(webhookEvent),
            _ => WebhookProcessingResult.Successful(
                WebhookEventType.Unknown,
                transactionId: webhookEvent.Id ?? "unknown",
                eventId: webhookEvent.Id)
        };
    }

    private WebhookProcessingResult HandleVaultPaymentTokenCreated(PayPalWebhookEvent webhookEvent)
    {
        var tokenId = webhookEvent.Resource?.Id ?? webhookEvent.Id ?? "unknown";
        _logger?.LogDebug("PayPal VAULT.PAYMENT-TOKEN.CREATED webhook received for token {TokenId}.", tokenId);
        return WebhookProcessingResult.Successful(
            WebhookEventType.Unknown,
            transactionId: tokenId,
            eventId: webhookEvent.Id);
    }

    private static WebhookProcessingResult HandlePayPalSubscriptionRenewal(PayPalWebhookEvent webhookEvent)
    {
        var resource = webhookEvent.Resource;
        var subId = resource?.BillingAgreementId;
        if (string.IsNullOrWhiteSpace(subId))
        {
            return WebhookProcessingResult.Successful(WebhookEventType.Unknown, transactionId: webhookEvent.Id ?? "unknown", eventId: webhookEvent.Id);
        }

        var amount = ParseWebhookDecimal(resource?.Amount?.EffectiveValue);
        var currencyCode = resource?.Amount?.EffectiveCurrencyCode?.Trim().ToUpperInvariant();

        var saleId = resource?.Id ?? webhookEvent.Id ?? $"pp_{Guid.NewGuid():N}";
        var subData = new Merchello.Core.Subscriptions.Models.SubscriptionWebhookData
        {
            ProviderSubscriptionId = subId,
            ProviderInvoiceId = saleId,
            Amount = amount,
            CurrencyCode = currencyCode
        };

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.SubscriptionRenewed,
            transactionId: saleId,
            subscriptionData: subData,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: currencyCode);
    }

    private static WebhookProcessingResult HandleSaleRefundedOrReversed(PayPalWebhookEvent webhookEvent)
    {
        var resource = webhookEvent.Resource;
        var refundId = resource?.Id ?? webhookEvent.Id ?? "unknown";
        var amount = ParseWebhookDecimal(resource?.Amount?.EffectiveValue);
        var currencyCode = resource?.Amount?.EffectiveCurrencyCode;
        var invoiceId = TryParseGuid(resource?.CustomId);
        var originalTxId = !string.IsNullOrWhiteSpace(resource?.SaleId)
            ? resource.SaleId
            : !string.IsNullOrWhiteSpace(resource?.ParentPayment)
                ? resource.ParentPayment
                : ExtractUpLinkLastSegment(resource?.Links);

        var reason = string.Equals(webhookEvent.EventType, "PAYMENT.SALE.REVERSED", StringComparison.OrdinalIgnoreCase)
            ? "PayPal sale reversed"
            : "PayPal sale refunded";

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.RefundCompleted,
            transactionId: refundId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: currencyCode,
            originalTransactionId: originalTxId,
            reason: reason);
    }

    private static WebhookProcessingResult HandlePayPalSubscriptionLifecycle(
        PayPalWebhookEvent webhookEvent,
        WebhookEventType eventType,
        bool keepsStatus = false)
    {
        var resource = webhookEvent.Resource;
        var subId = resource?.Id ?? resource?.BillingAgreementId;
        if (string.IsNullOrWhiteSpace(subId))
        {
            return WebhookProcessingResult.Successful(WebhookEventType.Unknown, transactionId: webhookEvent.Id ?? "unknown", eventId: webhookEvent.Id);
        }

        int? qty = null;
        if (!string.IsNullOrWhiteSpace(resource?.Quantity) &&
            int.TryParse(resource.Quantity, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedQty) &&
            parsedQty > 0)
        {
            qty = parsedQty;
        }

        DateTime? nextBillingUtc = null;
        if (!string.IsNullOrWhiteSpace(resource?.BillingInfo?.NextBillingTime) &&
            DateTime.TryParse(
                resource.BillingInfo.NextBillingTime,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var parsedNext))
        {
            nextBillingUtc = parsedNext;
        }

        var noteOrReason = !string.IsNullOrWhiteSpace(resource?.StatusChangeNote)
            ? resource.StatusChangeNote
            : resource?.Reason;

        Merchello.Core.Subscriptions.Models.SubscriptionStatus? mappedStatus = eventType switch
        {
            WebhookEventType.SubscriptionPaymentFailed => Merchello.Core.Subscriptions.Models.SubscriptionStatus.PastDue,
            WebhookEventType.SubscriptionCancelled => Merchello.Core.Subscriptions.Models.SubscriptionStatus.Cancelled,
            WebhookEventType.SubscriptionPaused => Merchello.Core.Subscriptions.Models.SubscriptionStatus.Paused,
            WebhookEventType.SubscriptionResumed => Merchello.Core.Subscriptions.Models.SubscriptionStatus.Active,
            WebhookEventType.SubscriptionEnded => Merchello.Core.Subscriptions.Models.SubscriptionStatus.Ended,
            _ => null
        };

        var subData = new Merchello.Core.Subscriptions.Models.SubscriptionWebhookData
        {
            ProviderSubscriptionId = subId,
            ProviderPlanId = resource?.PlanId,
            Status = keepsStatus ? null : mappedStatus,
            KeepsStatus = keepsStatus,
            Quantity = qty,
            CurrentPeriodEndUtc = nextBillingUtc,
            NextBillingDateUtc = nextBillingUtc,
            CancellationReason = eventType == WebhookEventType.SubscriptionCancelled ? noteOrReason : null,
            FailureReason = eventType == WebhookEventType.SubscriptionPaymentFailed ? noteOrReason : null
        };

        return WebhookProcessingResult.Successful(
            eventType: eventType,
            transactionId: subId,
            subscriptionData: subData,
            eventId: webhookEvent.Id,
            reason: noteOrReason);
    }

    private WebhookProcessingResult HandleOrderApproved(PayPalWebhookEvent webhookEvent)
    {
        var orderId = webhookEvent.Resource?.Id;

        // Try to extract invoice ID from custom_id or reference_id
        var unit = webhookEvent.Resource?.PurchaseUnits?.FirstOrDefault();
        var invoiceId = TryParseGuid(unit?.CustomId) ?? TryParseGuid(unit?.ReferenceId);

        // Order approved by buyer, but NOT captured yet — do NOT mark as PaymentCompleted.
        // Payment recording occurs on PAYMENT.CAPTURE.COMPLETED.
        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.Unknown,
            transactionId: orderId ?? webhookEvent.Id ?? "unknown",
            invoiceId: invoiceId,
            eventId: webhookEvent.Id);
    }

    private WebhookProcessingResult HandleCaptureCompleted(PayPalWebhookEvent webhookEvent)
    {
        var resource = webhookEvent.Resource;
        var captureId = resource?.Id;
        var amount = ParseWebhookDecimal(resource?.Amount?.EffectiveValue);
        var invoiceId = TryParseGuid(resource?.CustomId);
        var originalAuthorizationId = ExtractUpAuthorizationId(resource?.Links);
        var (settlementCurrency, settlementAmount, settlementRate) =
            ExtractPayPalWebhookSettlement(resource?.SellerReceivableBreakdown);

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentCompleted,
            transactionId: captureId ?? webhookEvent.Id ?? "unknown",
            invoiceId: invoiceId,
            amount: amount,
            settlementCurrency: settlementCurrency,
            settlementExchangeRate: settlementRate,
            settlementAmount: settlementAmount,
            eventId: webhookEvent.Id,
            currencyCode: resource?.Amount?.EffectiveCurrencyCode,
            originalTransactionId: originalAuthorizationId);
    }

    private WebhookProcessingResult HandleCaptureDenied(PayPalWebhookEvent webhookEvent)
    {
        var resource = webhookEvent.Resource;
        var captureId = resource?.Id;
        var invoiceId = TryParseGuid(resource?.CustomId);
        var originalAuthorizationId = ExtractUpAuthorizationId(resource?.Links);
        var amount = ParseWebhookDecimal(resource?.Amount?.EffectiveValue);
        var reason = !string.IsNullOrWhiteSpace(resource?.StatusDetails?.Reason)
            ? resource.StatusDetails.Reason
            : resource?.Status;

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentFailed,
            transactionId: captureId ?? webhookEvent.Id ?? "unknown",
            invoiceId: invoiceId,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: resource?.Amount?.EffectiveCurrencyCode,
            reason: reason,
            originalTransactionId: originalAuthorizationId);
    }

    private WebhookProcessingResult HandleCaptureRefunded(PayPalWebhookEvent webhookEvent)
    {
        var resource = webhookEvent.Resource;
        var refundId = resource?.Id;
        var invoiceId = TryParseGuid(resource?.CustomId);
        var originalCaptureId = ExtractUpLinkLastSegment(resource?.Links);
        var amount = ParseWebhookDecimal(resource?.Amount?.EffectiveValue);

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.RefundCompleted,
            transactionId: refundId ?? webhookEvent.Id ?? "unknown",
            invoiceId: invoiceId,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: resource?.Amount?.EffectiveCurrencyCode,
            originalTransactionId: originalCaptureId);
    }

    private static WebhookProcessingResult HandleRefundFailed(PayPalWebhookEvent webhookEvent)
    {
        var resource = webhookEvent.Resource!;

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.RefundFailed,
            transactionId: resource.Id!,
            invoiceId: TryParseGuid(resource.CustomId),
            amount: ParseWebhookDecimal(resource.Amount?.EffectiveValue),
            eventId: webhookEvent.Id,
            currencyCode: resource.Amount?.EffectiveCurrencyCode,
            originalTransactionId: ExtractUpLinkLastSegment(resource.Links),
            reason: !string.IsNullOrWhiteSpace(resource.StatusDetails?.Reason)
                ? resource.StatusDetails.Reason
                : "PayPal could not complete the refund");
    }

    private WebhookProcessingResult HandleCaptureReversed(PayPalWebhookEvent webhookEvent)
    {
        var resource = webhookEvent.Resource;
        var captureId = resource?.Id;
        var invoiceId = TryParseGuid(resource?.CustomId);
        var originalCaptureId = !string.IsNullOrWhiteSpace(captureId)
            ? captureId
            : ExtractUpLinkLastSegment(resource?.Links);
        var amount = ParseWebhookDecimal(resource?.Amount?.EffectiveValue);
        var reason = !string.IsNullOrWhiteSpace(resource?.StatusDetails?.Reason)
            ? resource.StatusDetails.Reason
            : "Payment capture reversed";

        var reversalTransactionId = !string.IsNullOrWhiteSpace(webhookEvent.Id)
            ? webhookEvent.Id
            : (!string.IsNullOrWhiteSpace(captureId) ? $"{captureId}_reversed" : "unknown");

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.RefundCompleted,
            transactionId: reversalTransactionId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: resource?.Amount?.EffectiveCurrencyCode,
            originalTransactionId: originalCaptureId,
            reason: reason);
    }

    private WebhookProcessingResult HandleAuthorizationCreated(PayPalWebhookEvent webhookEvent)
    {
        var resource = webhookEvent.Resource;
        var authId = resource?.Id ?? webhookEvent.Id ?? "unknown";
        var invoiceId = TryParseGuid(resource?.CustomId);
        var amount = ParseWebhookDecimal(resource?.Amount?.EffectiveValue);

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentCompleted,
            transactionId: authId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: resource?.Amount?.EffectiveCurrencyCode,
            isAuthorizedOnly: true);
    }

    private WebhookProcessingResult HandleAuthorizationVoided(PayPalWebhookEvent webhookEvent)
    {
        var resource = webhookEvent.Resource;
        var authId = resource?.Id ?? webhookEvent.Id ?? "unknown";
        var invoiceId = TryParseGuid(resource?.CustomId);
        var amount = ParseWebhookDecimal(resource?.Amount?.EffectiveValue);

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentCancelled,
            transactionId: authId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: resource?.Amount?.EffectiveCurrencyCode,
            reason: "Authorization voided");
    }

    private WebhookProcessingResult HandleInvoicingInvoicePaid(PayPalWebhookEvent webhookEvent)
    {
        var resource = webhookEvent.Resource;
        var invoice = resource?.Invoice;

        var invoiceId = TryParseGuid(invoice?.Detail?.Reference)
            ?? TryParseGuid(resource?.CustomId);
        var firstTx = invoice?.Payments?.Transactions?.FirstOrDefault();
        var transactionId = !string.IsNullOrWhiteSpace(firstTx?.PaymentId)
            ? firstTx.PaymentId
            : invoice?.Id ?? resource?.Id ?? webhookEvent.Id ?? "unknown";
        var amount = ParseWebhookDecimal(invoice?.Payments?.PaidAmount?.EffectiveValue)
            ?? ParseWebhookDecimal(firstTx?.Amount?.EffectiveValue)
            ?? ParseWebhookDecimal(invoice?.Amount?.EffectiveValue)
            ?? ParseWebhookDecimal(resource?.Amount?.EffectiveValue);
        var currencyCode = invoice?.Payments?.PaidAmount?.EffectiveCurrencyCode
            ?? firstTx?.Amount?.EffectiveCurrencyCode
            ?? invoice?.Amount?.EffectiveCurrencyCode
            ?? invoice?.Detail?.CurrencyCode
            ?? resource?.Amount?.EffectiveCurrencyCode;

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentCompleted,
            transactionId: transactionId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: currencyCode);
    }

    private WebhookProcessingResult HandleInvoicingInvoiceCancelled(PayPalWebhookEvent webhookEvent)
    {
        var resource = webhookEvent.Resource;
        var invoice = resource?.Invoice;

        var invoiceId = TryParseGuid(invoice?.Detail?.Reference)
            ?? TryParseGuid(resource?.CustomId);
        var transactionId = invoice?.Id ?? resource?.Id ?? webhookEvent.Id ?? "unknown";
        var amount = ParseWebhookDecimal(invoice?.Amount?.EffectiveValue)
            ?? ParseWebhookDecimal(resource?.Amount?.EffectiveValue);
        var currencyCode = invoice?.Amount?.EffectiveCurrencyCode
            ?? invoice?.Detail?.CurrencyCode
            ?? resource?.Amount?.EffectiveCurrencyCode;

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentCancelled,
            transactionId: transactionId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: currencyCode,
            reason: "PayPal invoice cancelled");
    }

    private async Task<WebhookProcessingResult> HandleDisputeCreatedAsync(
        PayPalWebhookEvent webhookEvent,
        CancellationToken cancellationToken)
    {
        var (disputeId, sellerTxId, invoiceId, amount, currencyCode, reason, _) =
            await ExtractDisputeDetailsAsync(webhookEvent, cancellationToken);

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.DisputeOpened,
            transactionId: disputeId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: currencyCode,
            originalTransactionId: sellerTxId,
            reason: reason);
    }

    private async Task<WebhookProcessingResult> HandleDisputeResolvedAsync(
        PayPalWebhookEvent webhookEvent,
        CancellationToken cancellationToken)
    {
        var (disputeId, sellerTxId, invoiceId, amount, currencyCode, reason, outcomeCode) =
            await ExtractDisputeDetailsAsync(webhookEvent, cancellationToken);

        var disputeOutcome = MapPayPalDisputeOutcome(outcomeCode);
        if (string.Equals(disputeOutcome, "resolved_unknown", StringComparison.OrdinalIgnoreCase))
        {
            _logger?.LogWarning(
                "PayPal dispute {DisputeId} resolved with unrecognised or missing outcome_code '{OutcomeCode}'; failing closed without automatic chargeback debit.",
                disputeId,
                outcomeCode ?? "<null>");
        }

        var result = WebhookProcessingResult.Successful(
            eventType: WebhookEventType.DisputeResolved,
            transactionId: disputeId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: currencyCode,
            originalTransactionId: sellerTxId,
            reason: reason,
            disputeOutcome: disputeOutcome);
        // An appeal can give the dispute another outcome later
        result.OccurredAtUtc = webhookEvent.CreateTime?.UtcDateTime;
        return result;
    }

    private async Task<(
        string DisputeId,
        string? SellerTransactionId,
        Guid? InvoiceId,
        decimal? Amount,
        string? CurrencyCode,
        string? Reason,
        string? OutcomeCode)> ExtractDisputeDetailsAsync(
        PayPalWebhookEvent webhookEvent,
        CancellationToken cancellationToken)
    {
        var resource = webhookEvent.Resource;
        var disputeId = !string.IsNullOrWhiteSpace(resource?.DisputeId)
            ? resource.DisputeId
            : resource?.Id ?? webhookEvent.Id ?? "unknown";

        var firstTx = resource?.DisputedTransactions?.FirstOrDefault();
        var sellerTxId = firstTx?.SellerTransactionId;
        var invoiceId = TryParseGuid(firstTx?.Custom) ?? TryParseGuid(resource?.CustomId);
        var amount = ParseWebhookDecimal(resource?.DisputeAmount?.EffectiveValue)
            ?? ParseWebhookDecimal(resource?.Amount?.EffectiveValue)
            ?? ParseWebhookDecimal(firstTx?.GrossAmount?.EffectiveValue);
        var currencyCode = resource?.DisputeAmount?.EffectiveCurrencyCode
            ?? resource?.Amount?.EffectiveCurrencyCode
            ?? firstTx?.GrossAmount?.EffectiveCurrencyCode;
        var reason = resource?.Reason;
        var outcomeCode = resource?.DisputeOutcome?.OutcomeCode;

        // If PayPal omitted disputed_transactions in the webhook summary, fetch the full dispute resource
        if (string.IsNullOrWhiteSpace(sellerTxId) &&
            !string.IsNullOrWhiteSpace(disputeId) &&
            disputeId != "unknown" &&
            !string.IsNullOrEmpty(_clientId))
        {
            try
            {
                var (ok, _, body, _) = await SendPayPalRestRequestAsync(
                    HttpMethod.Get,
                    $"/v1/customer/disputes/{Uri.EscapeDataString(disputeId)}",
                    cancellationToken: cancellationToken);

                if (ok && !string.IsNullOrWhiteSpace(body))
                {
                    var fetched = JsonSerializer.Deserialize<PayPalWebhookResource>(body, WebhookJsonOptions);
                    var fetchedTx = fetched?.DisputedTransactions?.FirstOrDefault();
                    sellerTxId ??= fetchedTx?.SellerTransactionId;
                    invoiceId ??= TryParseGuid(fetchedTx?.Custom) ?? TryParseGuid(fetched?.CustomId);
                    amount ??= ParseWebhookDecimal(fetched?.DisputeAmount?.EffectiveValue)
                        ?? ParseWebhookDecimal(fetchedTx?.GrossAmount?.EffectiveValue);
                    currencyCode ??= fetched?.DisputeAmount?.EffectiveCurrencyCode
                        ?? fetchedTx?.GrossAmount?.EffectiveCurrencyCode;
                    reason ??= fetched?.Reason;
                    outcomeCode ??= fetched?.DisputeOutcome?.OutcomeCode;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to fetch PayPal dispute details for {DisputeId}.", disputeId);
            }
        }

        return (disputeId, sellerTxId, invoiceId, amount, currencyCode, reason, outcomeCode);
    }

    private static string MapPayPalDisputeOutcome(string? outcomeCode) =>
        outcomeCode?.Trim().ToUpperInvariant() switch
        {
            "RESOLVED_SELLER_FAVOUR" or "RESOLVED_WITH_PAYOUT" or "CANCELED_BY_BUYER" or "DENIED" => "won",
            "RESOLVED_BUYER_FAVOUR" or "ACCEPTED" => "lost",
            _ => "resolved_unknown"
        };

    private static (string? Currency, decimal? Amount, decimal? ExchangeRate) ExtractPayPalWebhookSettlement(
        PayPalWebhookSellerReceivableBreakdown? breakdown)
    {
        if (breakdown == null)
        {
            return (null, null, null);
        }

        var receivable = breakdown.ReceivableAmount ?? breakdown.NetAmount;
        var settlementCurrency = string.IsNullOrWhiteSpace(receivable?.EffectiveCurrencyCode)
            ? null
            : receivable.EffectiveCurrencyCode.Trim().ToUpperInvariant();
        var settlementAmount = ParseWebhookDecimal(receivable?.EffectiveValue);
        var parsedRate = ParseWebhookDecimal(breakdown.ExchangeRate?.Value);
        var settlementRate = parsedRate is > 0m ? parsedRate : null;

        return (settlementCurrency, settlementAmount, settlementRate);
    }

    private static string? ExtractUpAuthorizationId(List<PayPalWebhookLink>? links)
    {
        var upHref = links?
            .FirstOrDefault(l => string.Equals(l.Rel, "up", StringComparison.OrdinalIgnoreCase))
            ?.Href;
        if (!string.IsNullOrWhiteSpace(upHref) &&
            Uri.TryCreate(upHref, UriKind.Absolute, out var upUri) &&
            upUri.AbsolutePath.Contains("/authorizations/", StringComparison.OrdinalIgnoreCase))
        {
            var segments = upUri.AbsolutePath.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 0)
            {
                return segments[^1];
            }
        }

        return null;
    }

    private static string? ExtractUpLinkLastSegment(List<PayPalWebhookLink>? links)
    {
        var upHref = links?
            .FirstOrDefault(l => string.Equals(l.Rel, "up", StringComparison.OrdinalIgnoreCase))
            ?.Href;
        if (!string.IsNullOrWhiteSpace(upHref) && Uri.TryCreate(upHref, UriKind.Absolute, out var upUri))
        {
            var segments = upUri.AbsolutePath.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 0)
            {
                return segments[^1];
            }
        }

        return null;
    }

    private static decimal? ParseWebhookDecimal(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) &&
        decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    private static Guid? TryParseGuid(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw, out var parsed)
            ? parsed
            : null;

    // =====================================================
    // Webhook Testing (Simulation)
    // =====================================================

    /// <inheritdoc />
    /// <remarks>
    /// Returns the PayPal webhook events that can be simulated for testing.
    /// These match the events configured in the PayPal webhook endpoint.
    /// </remarks>
    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        List<WebhookEventTemplate> templates =
        [
            new()
            {
                EventType = "CHECKOUT.ORDER.APPROVED",
                DisplayName = "Order Approved",
                Description = "Fired when a customer approves the PayPal order (before capture; does not mark payment completed).",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.Unknown
            },
            new()
            {
                EventType = "PAYMENT.CAPTURE.COMPLETED",
                DisplayName = "Capture Completed",
                Description = "Fired when payment is successfully captured. This is the primary payment confirmation event.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "PAYMENT.CAPTURE.DENIED",
                DisplayName = "Capture Denied",
                Description = "Fired when a payment capture is denied by PayPal or the payment processor.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "PAYMENT.CAPTURE.REFUNDED",
                DisplayName = "Capture Refunded",
                Description = "Fired when a captured payment is refunded (full or partial).",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            },
            new()
            {
                EventType = "PAYMENT.REFUND.FAILED",
                DisplayName = "Refund Failed",
                Description = "Fired when an accepted refund later fails. Use the refund's transaction ID.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundFailed
            },
            new()
            {
                EventType = "PAYMENT.CAPTURE.REVERSED",
                DisplayName = "Capture Reversed",
                Description = "Fired when a previously captured payment is reversed.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            },
            new()
            {
                EventType = "PAYMENT.AUTHORIZATION.CREATED",
                DisplayName = "Authorization Created",
                Description = "Fired when a payment authorization hold is created awaiting manual capture.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "PAYMENT.AUTHORIZATION.VOIDED",
                DisplayName = "Authorization Voided",
                Description = "Fired when an authorized payment hold is voided before capture.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCancelled
            },
            new()
            {
                EventType = "INVOICING.INVOICE.PAID",
                DisplayName = "Payment Link Invoice Paid",
                Description = "Fired when a customer pays a PayPal payment link invoice.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "INVOICING.INVOICE.CANCELLED",
                DisplayName = "Payment Link Invoice Cancelled",
                Description = "Fired when a PayPal payment link invoice is cancelled.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCancelled
            },
            new()
            {
                EventType = "CUSTOMER.DISPUTE.CREATED",
                DisplayName = "Dispute Created",
                Description = "Fired when a buyer opens a PayPal dispute or chargeback.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeOpened
            },
            new()
            {
                EventType = "CUSTOMER.DISPUTE.RESOLVED",
                DisplayName = "Dispute Resolved",
                Description = "Fired when a PayPal dispute is resolved.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeResolved
            },
            new()
            {
                EventType = "PAYMENT.SALE.COMPLETED",
                DisplayName = "Subscription Renewal Completed",
                Description = "Fired when a recurring PayPal subscription billing payment completes.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.SubscriptionRenewed
            },
            new()
            {
                EventType = "BILLING.SUBSCRIPTION.PAYMENT.FAILED",
                DisplayName = "Subscription Payment Failed",
                Description = "Fired when a recurring PayPal subscription charge fails.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.SubscriptionPaymentFailed
            },
            new()
            {
                EventType = "BILLING.SUBSCRIPTION.CANCELLED",
                DisplayName = "Subscription Cancelled",
                Description = "Fired when a PayPal subscription is cancelled.",
                Category = WebhookEventCategory.Other,
                MerchelloEventType = WebhookEventType.SubscriptionCancelled
            },
            new()
            {
                EventType = "BILLING.SUBSCRIPTION.SUSPENDED",
                DisplayName = "Subscription Suspended",
                Description = "Fired when a PayPal subscription is paused/suspended.",
                Category = WebhookEventCategory.Other,
                MerchelloEventType = WebhookEventType.SubscriptionPaused
            },
            new()
            {
                EventType = "BILLING.SUBSCRIPTION.ACTIVATED",
                DisplayName = "Subscription Activated",
                Description = "Fired when a PayPal subscription is activated or resumed.",
                Category = WebhookEventCategory.Other,
                MerchelloEventType = WebhookEventType.SubscriptionResumed
            },
            new()
            {
                EventType = "BILLING.SUBSCRIPTION.EXPIRED",
                DisplayName = "Subscription Expired",
                Description = "Fired when a PayPal subscription expires.",
                Category = WebhookEventCategory.Other,
                MerchelloEventType = WebhookEventType.SubscriptionEnded
            },
            new()
            {
                EventType = "BILLING.SUBSCRIPTION.UPDATED",
                DisplayName = "Subscription Updated",
                Description = "Fired when a PayPal subscription is updated, such as a new amount.",
                Category = WebhookEventCategory.Other,
                MerchelloEventType = WebhookEventType.SubscriptionResumed
            }
        ];

        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(templates);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Generates a realistic PayPal webhook payload for testing.
    /// The payload format matches PayPal's actual webhook format.
    /// See: https://developer.paypal.com/docs/api-basics/notifications/webhooks/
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
                GeneratePayPalTestHeaders()));
        }

        // Generate appropriate payload based on event type
        var transactionId = parameters.TransactionId ?? $"PAYID-{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        var invoiceId = parameters.InvoiceId ?? Guid.NewGuid();
        var currency = parameters.Currency.ToUpperInvariant();
        var amount = FormatPayPalAmount(parameters.Amount, currency);
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

        var payload = parameters.EventType.ToUpperInvariant() switch
        {
            "CHECKOUT.ORDER.APPROVED" => GenerateOrderApprovedPayload(transactionId, invoiceId, amount, currency, timestamp),
            "PAYMENT.CAPTURE.COMPLETED" => GenerateCaptureCompletedPayload(transactionId, invoiceId, amount, currency, timestamp),
            "PAYMENT.CAPTURE.DENIED" => GenerateCaptureDeniedPayload(transactionId, invoiceId, amount, currency, timestamp),
            "PAYMENT.CAPTURE.REFUNDED" => GenerateCaptureRefundedPayload(transactionId, invoiceId, amount, currency, timestamp),
            "PAYMENT.REFUND.FAILED" => GenerateRefundFailedPayload(transactionId, invoiceId, amount, currency, timestamp),
            "PAYMENT.CAPTURE.REVERSED" => GenerateCaptureReversedPayload(transactionId, invoiceId, amount, currency, timestamp),
            "PAYMENT.AUTHORIZATION.CREATED" => GenerateAuthorizationPayload("PAYMENT.AUTHORIZATION.CREATED", "CREATED", transactionId, invoiceId, amount, currency, timestamp),
            "PAYMENT.AUTHORIZATION.VOIDED" => GenerateAuthorizationPayload("PAYMENT.AUTHORIZATION.VOIDED", "VOIDED", transactionId, invoiceId, amount, currency, timestamp),
            "INVOICING.INVOICE.PAID" => GenerateInvoicingInvoicePayload("INVOICING.INVOICE.PAID", "PAID", transactionId, invoiceId, amount, currency, timestamp),
            "INVOICING.INVOICE.CANCELLED" => GenerateInvoicingInvoicePayload("INVOICING.INVOICE.CANCELLED", "CANCELLED", transactionId, invoiceId, amount, currency, timestamp),
            "CUSTOMER.DISPUTE.CREATED" => GenerateDisputePayload("CUSTOMER.DISPUTE.CREATED", transactionId, invoiceId, amount, currency, timestamp, resolved: false),
            "CUSTOMER.DISPUTE.RESOLVED" => GenerateDisputePayload("CUSTOMER.DISPUTE.RESOLVED", transactionId, invoiceId, amount, currency, timestamp, resolved: true, parameters.DisputeOutcome),
            "PAYMENT.SALE.COMPLETED" => GenerateSubscriptionSaleCompletedPayload(transactionId, amount, currency, timestamp),
            "BILLING.SUBSCRIPTION.PAYMENT.FAILED" or "BILLING.SUBSCRIPTION.CANCELLED" or "BILLING.SUBSCRIPTION.SUSPENDED" or "BILLING.SUBSCRIPTION.ACTIVATED" or "BILLING.SUBSCRIPTION.EXPIRED" or "BILLING.SUBSCRIPTION.UPDATED" =>
                GenerateSubscriptionLifecyclePayload(parameters.EventType.ToUpperInvariant(), transactionId, timestamp),
            _ => GenerateCaptureCompletedPayload(transactionId, invoiceId, amount, currency, timestamp)
        };

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, GeneratePayPalTestHeaders()));
    }

    private static IDictionary<string, string> GeneratePayPalTestHeaders()
    {
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        return new Dictionary<string, string>
        {
            ["PAYPAL-TRANSMISSION-ID"] = Guid.NewGuid().ToString(),
            ["PAYPAL-TRANSMISSION-TIME"] = timestamp,
            ["PAYPAL-CERT-URL"] = "https://api.sandbox.paypal.com/v1/notifications/certs/CERT-360caa42-fca2a594-1d93a270",
            ["PAYPAL-AUTH-ALGO"] = "SHA256withRSA",
            ["PAYPAL-TRANSMISSION-SIG"] = "test_signature_for_simulation",
            ["Content-Type"] = "application/json"
        };
    }

    private static string GenerateOrderApprovedPayload(string transactionId, Guid invoiceId, string amount, string currency, string timestamp)
    {
        var webhookId = $"WH-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
        return $$"""
            {
                "id": "{{webhookId}}",
                "event_version": "1.0",
                "create_time": "{{timestamp}}",
                "resource_type": "checkout-order",
                "event_type": "CHECKOUT.ORDER.APPROVED",
                "summary": "An order has been approved by buyer",
                "resource": {
                    "id": "{{transactionId}}",
                    "status": "APPROVED",
                    "intent": "CAPTURE",
                    "purchase_units": [
                        {
                            "reference_id": "{{invoiceId}}",
                            "custom_id": "{{invoiceId}}",
                            "amount": {
                                "currency_code": "{{currency}}",
                                "value": "{{amount}}"
                            }
                        }
                    ],
                    "payer": {
                        "email_address": "test-buyer@example.com",
                        "payer_id": "TESTPAYERID123"
                    },
                    "create_time": "{{timestamp}}",
                    "update_time": "{{timestamp}}"
                }
            }
            """;
    }

    private string GenerateCaptureCompletedPayload(string transactionId, Guid invoiceId, string amount, string currency, string timestamp)
    {
        var webhookId = $"WH-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
        var parsedAmount = decimal.TryParse(amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var amt) ? amt : 0m;
        var feeDecimal = GetPayPalDecimalPlaces(currency) == 0 ? 1m : 0.50m;
        var feeStr = FormatPayPalAmount(feeDecimal, currency);
        var netAmount = FormatPayPalAmount(Math.Max(0m, parsedAmount - feeDecimal), currency);
        return $$"""
            {
                "id": "{{webhookId}}",
                "event_version": "1.0",
                "create_time": "{{timestamp}}",
                "resource_type": "capture",
                "event_type": "PAYMENT.CAPTURE.COMPLETED",
                "summary": "Payment completed for {{currency}} {{amount}}",
                "resource": {
                    "id": "{{transactionId}}",
                    "status": "COMPLETED",
                    "amount": {
                        "currency_code": "{{currency}}",
                        "value": "{{amount}}"
                    },
                    "custom_id": "{{invoiceId}}",
                    "final_capture": true,
                    "seller_protection": {
                        "status": "ELIGIBLE",
                        "dispute_categories": ["ITEM_NOT_RECEIVED", "UNAUTHORIZED_TRANSACTION"]
                    },
                    "seller_receivable_breakdown": {
                        "gross_amount": {
                            "currency_code": "{{currency}}",
                            "value": "{{amount}}"
                        },
                        "paypal_fee": {
                            "currency_code": "{{currency}}",
                            "value": "{{feeStr}}"
                        },
                        "net_amount": {
                            "currency_code": "{{currency}}",
                            "value": "{{netAmount}}"
                        }
                    },
                    "create_time": "{{timestamp}}",
                    "update_time": "{{timestamp}}"
                }
            }
            """;
    }

    private static string GenerateCaptureDeniedPayload(string transactionId, Guid invoiceId, string amount, string currency, string timestamp)
    {
        var webhookId = $"WH-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
        return $$"""
            {
                "id": "{{webhookId}}",
                "event_version": "1.0",
                "create_time": "{{timestamp}}",
                "resource_type": "capture",
                "event_type": "PAYMENT.CAPTURE.DENIED",
                "summary": "Payment capture denied",
                "resource": {
                    "id": "{{transactionId}}",
                    "status": "DECLINED",
                    "status_details": {
                        "reason": "DECLINED"
                    },
                    "amount": {
                        "currency_code": "{{currency}}",
                        "value": "{{amount}}"
                    },
                    "custom_id": "{{invoiceId}}",
                    "final_capture": true,
                    "create_time": "{{timestamp}}",
                    "update_time": "{{timestamp}}"
                }
            }
            """;
    }

    private string GenerateCaptureRefundedPayload(string transactionId, Guid invoiceId, string amount, string currency, string timestamp)
    {
        var refundId = $"REFUND-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
        var webhookId = $"WH-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
        var zeroFee = FormatPayPalAmount(0m, currency);
        return $$"""
            {
                "id": "{{webhookId}}",
                "event_version": "1.0",
                "create_time": "{{timestamp}}",
                "resource_type": "refund",
                "event_type": "PAYMENT.CAPTURE.REFUNDED",
                "summary": "Refund completed for {{currency}} {{amount}}",
                "resource": {
                    "id": "{{refundId}}",
                    "status": "COMPLETED",
                    "custom_id": "{{invoiceId}}",
                    "amount": {
                        "currency_code": "{{currency}}",
                        "value": "{{amount}}"
                    },
                    "note_to_payer": "Refund processed",
                    "links": [
                        {
                            "href": "{{PayPalApiBaseUrl}}/v2/payments/captures/{{transactionId}}",
                            "rel": "up",
                            "method": "GET"
                        }
                    ],
                    "seller_payable_breakdown": {
                        "gross_amount": {
                            "currency_code": "{{currency}}",
                            "value": "{{amount}}"
                        },
                        "paypal_fee": {
                            "currency_code": "{{currency}}",
                            "value": "{{zeroFee}}"
                        },
                        "net_amount": {
                            "currency_code": "{{currency}}",
                            "value": "{{amount}}"
                        }
                    },
                    "create_time": "{{timestamp}}",
                    "update_time": "{{timestamp}}"
                }
            }
            """;
    }

    private static string GenerateRefundFailedPayload(string refundId, Guid invoiceId, string amount, string currency, string timestamp)
    {
        var webhookId = $"WH-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
        return $$"""
            {
                "id": "{{webhookId}}",
                "event_version": "1.0",
                "create_time": "{{timestamp}}",
                "resource_type": "refund",
                "event_type": "PAYMENT.REFUND.FAILED",
                "summary": "Refund failed for {{currency}} {{amount}}",
                "resource": {
                    "id": "{{refundId}}",
                    "status": "FAILED",
                    "custom_id": "{{invoiceId}}",
                    "amount": {
                        "currency_code": "{{currency}}",
                        "value": "{{amount}}"
                    },
                    "create_time": "{{timestamp}}",
                    "update_time": "{{timestamp}}"
                }
            }
            """;
    }

    private string GenerateCaptureReversedPayload(string transactionId, Guid invoiceId, string amount, string currency, string timestamp)
    {
        var webhookId = $"WH-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
        return $$"""
            {
                "id": "{{webhookId}}",
                "event_version": "1.0",
                "create_time": "{{timestamp}}",
                "resource_type": "capture",
                "event_type": "PAYMENT.CAPTURE.REVERSED",
                "summary": "Payment capture reversed for {{currency}} {{amount}}",
                "resource": {
                    "id": "{{transactionId}}",
                    "status": "REFUNDED",
                    "custom_id": "{{invoiceId}}",
                    "status_details": {
                        "reason": "CHARGEBACK"
                    },
                    "amount": {
                        "currency_code": "{{currency}}",
                        "value": "{{amount}}"
                    },
                    "links": [
                        {
                            "href": "{{PayPalApiBaseUrl}}/v2/payments/captures/{{transactionId}}",
                            "rel": "up",
                            "method": "GET"
                        }
                    ],
                    "create_time": "{{timestamp}}",
                    "update_time": "{{timestamp}}"
                }
            }
            """;
    }

    private static string GenerateAuthorizationPayload(
        string eventType,
        string status,
        string transactionId,
        Guid invoiceId,
        string amount,
        string currency,
        string timestamp)
    {
        var webhookId = $"WH-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
        return $$"""
            {
                "id": "{{webhookId}}",
                "event_version": "1.0",
                "create_time": "{{timestamp}}",
                "resource_type": "authorization",
                "event_type": "{{eventType}}",
                "summary": "Payment authorization {{status.ToLowerInvariant()}}",
                "resource": {
                    "id": "{{transactionId}}",
                    "status": "{{status}}",
                    "custom_id": "{{invoiceId}}",
                    "amount": {
                        "currency_code": "{{currency}}",
                        "value": "{{amount}}"
                    },
                    "create_time": "{{timestamp}}",
                    "update_time": "{{timestamp}}"
                }
            }
            """;
    }

    private static string GenerateInvoicingInvoicePayload(
        string eventType,
        string status,
        string transactionId,
        Guid invoiceId,
        string amount,
        string currency,
        string timestamp)
    {
        var webhookId = $"WH-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
        var ppInvoiceId = $"INV2-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
        return $$"""
            {
                "id": "{{webhookId}}",
                "event_version": "1.0",
                "create_time": "{{timestamp}}",
                "resource_type": "invoices",
                "event_type": "{{eventType}}",
                "summary": "PayPal invoice {{status.ToLowerInvariant()}}",
                "resource": {
                    "invoice": {
                        "id": "{{ppInvoiceId}}",
                        "status": "{{status}}",
                        "detail": {
                            "invoice_number": "MER-{{invoiceId:N}}",
                            "reference": "{{invoiceId}}",
                            "currency_code": "{{currency}}"
                        },
                        "amount": {
                            "currency_code": "{{currency}}",
                            "value": "{{amount}}"
                        },
                        "payments": {
                            "paid_amount": {
                                "currency_code": "{{currency}}",
                                "value": "{{amount}}"
                            },
                            "transactions": [
                                {
                                    "payment_id": "{{transactionId}}",
                                    "amount": {
                                        "currency_code": "{{currency}}",
                                        "value": "{{amount}}"
                                    }
                                }
                            ]
                        }
                    }
                }
            }
            """;
    }

    private static string GenerateDisputePayload(
        string eventType,
        string transactionId,
        Guid invoiceId,
        string amount,
        string currency,
        string timestamp,
        bool resolved,
        string? disputeOutcome = null)
    {
        var webhookId = $"WH-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
        var disputeId = $"PP-D-{Guid.NewGuid():N}".ToUpperInvariant()[..18];
        var outcomeCode = disputeOutcome?.Trim().ToLowerInvariant() switch
        {
            "won" => "RESOLVED_SELLER_FAVOUR",
            "resolved_with_payout" or "payout" => "RESOLVED_WITH_PAYOUT",
            _ => "RESOLVED_BUYER_FAVOUR"
        };
        var outcomeSection = resolved
            ? $$"""
                ,
                    "dispute_outcome": {
                        "outcome_code": "{{outcomeCode}}"
                    }
              """
            : string.Empty;

        return $$"""
            {
                "id": "{{webhookId}}",
                "event_version": "1.0",
                "create_time": "{{timestamp}}",
                "resource_type": "dispute",
                "event_type": "{{eventType}}",
                "summary": "PayPal customer dispute",
                "resource": {
                    "dispute_id": "{{disputeId}}",
                    "reason": "MERCHANDISE_OR_SERVICE_NOT_RECEIVED",
                    "status": "{{(resolved ? "RESOLVED" : "OPEN")}}",
                    "dispute_amount": {
                        "currency_code": "{{currency}}",
                        "value": "{{amount}}"
                    },
                    "disputed_transactions": [
                        {
                            "seller_transaction_id": "{{transactionId}}",
                            "custom": "{{invoiceId}}",
                            "gross_amount": {
                                "currency_code": "{{currency}}",
                                "value": "{{amount}}"
                            }
                        }
                    ]{{outcomeSection}}
                }
            }
            """;
    }

    private static string GenerateSubscriptionSaleCompletedPayload(
        string transactionId,
        string amount,
        string currency,
        string timestamp)
    {
        var webhookId = $"WH-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
        var agreementId = $"I-{Guid.NewGuid():N}".ToUpperInvariant()[..14];
        return $$"""
            {
                "id": "{{webhookId}}",
                "event_version": "1.0",
                "create_time": "{{timestamp}}",
                "resource_type": "sale",
                "event_type": "PAYMENT.SALE.COMPLETED",
                "summary": "Subscription payment completed",
                "resource": {
                    "id": "{{transactionId}}",
                    "state": "completed",
                    "billing_agreement_id": "{{agreementId}}",
                    "amount": {
                        "total": "{{amount}}",
                        "currency": "{{currency}}"
                    }
                }
            }
            """;
    }

    private static string GenerateSubscriptionLifecyclePayload(
        string eventType,
        string subscriptionId,
        string timestamp)
    {
        var webhookId = $"WH-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
        return $$"""
            {
                "id": "{{webhookId}}",
                "event_version": "1.0",
                "create_time": "{{timestamp}}",
                "resource_type": "subscription",
                "event_type": "{{eventType}}",
                "summary": "PayPal subscription lifecycle event",
                "resource": {
                    "id": "{{subscriptionId}}",
                    "status": "ACTIVE",
                    "plan_id": "P-TESTPLAN123",
                    "quantity": "1"
                }
            }
            """;
    }

    // =====================================================
    // Payment Links (via PayPal Invoicing API)
    // =====================================================

    /// <inheritdoc />
    /// <remarks>
    /// Creates a shareable payment link using PayPal's Invoicing API.
    /// The invoice is created in DRAFT status, then sent (without email) to generate a shareable link.
    /// </remarks>
    public override async Task<PaymentLinkResult> CreatePaymentLinkAsync(
        PaymentLinkRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(_clientId))
        {
            return PaymentLinkResult.Failed("PayPal is not configured. Please add your API credentials.");
        }

        var clientSecret = Configuration?.GetValue("clientSecret");
        if (string.IsNullOrEmpty(clientSecret))
        {
            return PaymentLinkResult.Failed("PayPal client secret is not configured.");
        }

        try
        {
            // Build the invoice request
            var brandName = Configuration?.GetValue("brandName");
            var invoicePayload = BuildInvoicePayload(request, brandName);

            // Create the invoice (draft) with Prefer: return=representation so id is returned directly
            var (createOk, createStatus, createResponseContent, createErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Post,
                "/v2/invoicing/invoices",
                jsonBody: invoicePayload,
                extraHeaders: new Dictionary<string, string>
                {
                    ["Prefer"] = "return=representation",
                    ["PayPal-Request-Id"] = TruncateRequestId($"inv-{request.InvoiceId:N}-{Guid.NewGuid():N}")
                },
                cancellationToken: cancellationToken);

            if (createErr != null)
            {
                return PaymentLinkResult.Failed(createErr);
            }

            if (!createOk)
            {
                _logger?.LogWarning(
                    "PayPal invoice creation failed with status {StatusCode}: {Body}",
                    (int)createStatus,
                    createResponseContent);
                return PaymentLinkResult.Failed(
                    $"Failed to create PayPal invoice ({(int)createStatus}).",
                    createStatus.ToString());
            }

            using var createDoc = JsonDocument.Parse(createResponseContent);
            var invoiceId = ExtractPayPalInvoiceId(createDoc.RootElement);

            if (string.IsNullOrEmpty(invoiceId))
            {
                return PaymentLinkResult.Failed("PayPal returned an invoice without an ID.");
            }

            // Send the invoice to generate the payment link (without sending email to customer)
            var escapedInvoiceId = Uri.EscapeDataString(invoiceId);
            var (sendOk, sendStatus, sendBody, sendErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Post,
                $"/v2/invoicing/invoices/{escapedInvoiceId}/send",
                jsonBody: """{"send_to_recipient": false, "send_to_invoicer": false}""",
                cancellationToken: cancellationToken);

            if (sendErr != null)
            {
                return PaymentLinkResult.Failed(sendErr);
            }

            if (!sendOk)
            {
                _logger?.LogWarning(
                    "PayPal invoice send failed for {InvoiceId} with status {StatusCode}: {Body}",
                    invoiceId,
                    (int)sendStatus,
                    sendBody);
                return PaymentLinkResult.Failed(
                    $"Failed to send PayPal invoice ({(int)sendStatus}).",
                    sendStatus.ToString());
            }

            // Extract hosted payer URL directly from /send response href when present
            string? payerViewUrl = null;
            if (!string.IsNullOrWhiteSpace(sendBody))
            {
                try
                {
                    using var sendDoc = JsonDocument.Parse(sendBody);
                    if (sendDoc.RootElement.TryGetProperty("href", out var sendHref))
                    {
                        payerViewUrl = TryGetValidAbsoluteHttpUrl(sendHref.GetString());
                    }
                }
                catch (JsonException)
                {
                    // Fall through to GET invoice details
                }
            }

            if (string.IsNullOrEmpty(payerViewUrl))
            {
                // Fetch invoice details and inspect detail.metadata.recipient_view_url or top-level payer-view link
                var (getOk, getStatus, getResponseContent, getErr) = await SendPayPalRestRequestAsync(
                    HttpMethod.Get,
                    $"/v2/invoicing/invoices/{escapedInvoiceId}",
                    cancellationToken: cancellationToken);

                if (getErr != null)
                {
                    return PaymentLinkResult.Failed(getErr);
                }

                if (!getOk)
                {
                    _logger?.LogWarning(
                        "PayPal invoice retrieval failed for {InvoiceId} with status {StatusCode}: {Body}",
                        invoiceId,
                        (int)getStatus,
                        getResponseContent);
                    return PaymentLinkResult.Failed(
                        $"Failed to retrieve PayPal invoice ({(int)getStatus}).",
                        getStatus.ToString());
                }

                using var getDoc = JsonDocument.Parse(getResponseContent);
                payerViewUrl = ExtractPayPalInvoiceHostedUrl(getDoc.RootElement);
            }

            if (string.IsNullOrEmpty(payerViewUrl))
            {
                return PaymentLinkResult.Failed("PayPal invoice created but no payment link was returned.");
            }

            return PaymentLinkResult.Created(
                paymentUrl: payerViewUrl,
                providerLinkId: invoiceId);
        }
        catch (HttpRequestException ex)
        {
            return PaymentLinkResult.Failed($"Network error: {ex.Message}");
        }
        catch (JsonException ex)
        {
            return PaymentLinkResult.Failed($"Invalid response from PayPal: {ex.Message}");
        }
        catch (Exception ex)
        {
            return PaymentLinkResult.Failed($"Unexpected error: {ex.Message}");
        }
    }

    private static string? ExtractPayPalInvoiceId(JsonElement root)
    {
        if (root.TryGetProperty("id", out var idProp))
        {
            var id = idProp.GetString();
            if (!string.IsNullOrWhiteSpace(id))
            {
                return id;
            }
        }

        // Fallback when PayPal returns minimal link representation { "href": ".../v2/invoicing/invoices/INV2-...", "rel": "self" }
        if (root.TryGetProperty("href", out var hrefProp))
        {
            var href = hrefProp.GetString();
            if (!string.IsNullOrWhiteSpace(href) && Uri.TryCreate(href, UriKind.Absolute, out var uri))
            {
                var segments = uri.AbsolutePath.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length > 0)
                {
                    return segments[^1];
                }
            }
        }

        return null;
    }

    private static string? ExtractPayPalInvoiceHostedUrl(JsonElement root)
    {
        // Primary PayPal Invoicing v2 field: detail.metadata.recipient_view_url
        if (root.TryGetProperty("detail", out var detail) &&
            detail.ValueKind == JsonValueKind.Object &&
            detail.TryGetProperty("metadata", out var metadata) &&
            metadata.ValueKind == JsonValueKind.Object &&
            metadata.TryGetProperty("recipient_view_url", out var recipientViewUrl))
        {
            var url = TryGetValidAbsoluteHttpUrl(recipientViewUrl.GetString());
            if (!string.IsNullOrEmpty(url))
            {
                return url;
            }
        }

        // Secondary: top-level HATEOAS links array with rel == "payer-view"
        if (root.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in links.EnumerateArray())
            {
                if (link.TryGetProperty("rel", out var rel) &&
                    string.Equals(rel.GetString(), "payer-view", StringComparison.OrdinalIgnoreCase) &&
                    link.TryGetProperty("href", out var href))
                {
                    var url = TryGetValidAbsoluteHttpUrl(href.GetString());
                    if (!string.IsNullOrEmpty(url))
                    {
                        return url;
                    }
                }
            }
        }

        return null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Cancels a sent PayPal invoice (or deletes a DRAFT invoice) to deactivate the payment link.
    /// Already-cancelled invoices are treated as idempotent success.
    /// </remarks>
    public override async Task<bool> DeactivatePaymentLinkAsync(
        string providerLinkId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(_clientId) || string.IsNullOrWhiteSpace(providerLinkId))
        {
            return false;
        }

        var clientSecret = Configuration?.GetValue("clientSecret");
        if (string.IsNullOrEmpty(clientSecret))
        {
            return false;
        }

        try
        {
            var escapedId = Uri.EscapeDataString(providerLinkId);

            // Attempt to cancel a sent invoice first
            var (cancelOk, _, cancelBody, cancelErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Post,
                $"/v2/invoicing/invoices/{escapedId}/cancel",
                jsonBody: """{"send_to_recipient": false, "send_to_invoicer": false}""",
                cancellationToken: cancellationToken);

            if (cancelErr != null)
            {
                return false;
            }

            if (cancelOk)
            {
                return true;
            }

            if (cancelBody.Contains("ALREADY_CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Inspect current invoice status: DRAFT invoices must be deleted via DELETE, CANCELLED is already inactive
            var (getOk, getStatus, getBody, _) = await SendPayPalRestRequestAsync(
                HttpMethod.Get,
                $"/v2/invoicing/invoices/{escapedId}",
                cancellationToken: cancellationToken);

            if (getStatus == HttpStatusCode.NotFound)
            {
                return true;
            }

            if (getOk && !string.IsNullOrWhiteSpace(getBody))
            {
                using var doc = JsonDocument.Parse(getBody);
                var status = doc.RootElement.TryGetProperty("status", out var statusProp)
                    ? statusProp.GetString()
                    : null;

                // The customer can only pay an invoice once
                if (status?.ToUpperInvariant() is "CANCELLED" or "PAID" or "MARKED_AS_PAID" or "REFUNDED" or "PARTIALLY_REFUNDED" or "MARKED_AS_REFUNDED")
                {
                    return true;
                }

                if (string.Equals(status, "DRAFT", StringComparison.OrdinalIgnoreCase))
                {
                    var (deleteOk, deleteStatus, _, _) = await SendPayPalRestRequestAsync(
                        HttpMethod.Delete,
                        $"/v2/invoicing/invoices/{escapedId}",
                        cancellationToken: cancellationToken);

                    return deleteOk || deleteStatus == HttpStatusCode.NotFound;
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to deactivate PayPal payment link {InvoiceId}.", providerLinkId);
            return false;
        }
    }

    private async Task ClearCachedAccessTokenAsync(CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            _cachedAccessToken = null;
            _accessTokenExpiresUtc = DateTimeOffset.MinValue;
            _cachedTokenKey = null;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>
    /// Gets an instance-scoped cached OAuth access token from PayPal with 60-second safety margin.
    /// Never cached statically so multi-store credentials remain strictly isolated.
    /// </summary>
    private async Task<string?> GetAccessTokenAsync(
        HttpClient httpClient,
        string baseUrl,
        string clientId,
        string clientSecret,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"{baseUrl}|{clientId}";

        if (!forceRefresh &&
            !string.IsNullOrEmpty(_cachedAccessToken) &&
            string.Equals(_cachedTokenKey, cacheKey, StringComparison.Ordinal) &&
            DateTimeOffset.UtcNow < _accessTokenExpiresUtc)
        {
            return _cachedAccessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh &&
                !string.IsNullOrEmpty(_cachedAccessToken) &&
                string.Equals(_cachedTokenKey, cacheKey, StringComparison.Ordinal) &&
                DateTimeOffset.UtcNow < _accessTokenExpiresUtc)
            {
                return _cachedAccessToken;
            }

            using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/oauth2/token");
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
            tokenRequest.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            tokenRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            tokenRequest.Content = new StringContent(
                "grant_type=client_credentials",
                Encoding.UTF8,
                "application/x-www-form-urlencoded");

            using var tokenResponse = await httpClient.SendAsync(tokenRequest, cancellationToken);
            if (!tokenResponse.IsSuccessStatusCode)
            {
                _cachedAccessToken = null;
                _accessTokenExpiresUtc = DateTimeOffset.MinValue;
                _cachedTokenKey = null;
                return null;
            }

            var tokenJson = await tokenResponse.Content.ReadAsStringAsync(cancellationToken);
            using var tokenDoc = JsonDocument.Parse(tokenJson);
            var accessToken = tokenDoc.RootElement.TryGetProperty("access_token", out var accessTokenProp)
                ? accessTokenProp.GetString()
                : null;

            if (string.IsNullOrEmpty(accessToken))
            {
                return null;
            }

            var expiresInSeconds = 300;
            if (tokenDoc.RootElement.TryGetProperty("expires_in", out var expiresProp) &&
                expiresProp.ValueKind == JsonValueKind.Number &&
                expiresProp.TryGetInt32(out var parsedExpires) &&
                parsedExpires > 0)
            {
                expiresInSeconds = parsedExpires;
            }

            var effectiveTtlSeconds = Math.Max(0, expiresInSeconds - 60);
            if (effectiveTtlSeconds > 0)
            {
                _cachedAccessToken = accessToken;
                _cachedTokenKey = cacheKey;
                _accessTokenExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(effectiveTtlSeconds);
            }
            else
            {
                _cachedAccessToken = null;
                _cachedTokenKey = null;
                _accessTokenExpiresUtc = DateTimeOffset.MinValue;
            }

            return accessToken;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                                   (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // Report as an authentication failure so callers know the PayPal request itself was never sent
            _logger?.LogWarning(ex, "PayPal access token request failed.");
            return null;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>
    /// Executes an authorized PayPal REST request using a properly disposed named HttpClient,
    /// instance-scoped OAuth token caching, and a single automatic retry on HTTP 401.
    /// </summary>
    private async Task<(bool IsSuccess, HttpStatusCode StatusCode, string Body, string? AuthError)> SendPayPalRestRequestAsync(
        HttpMethod method,
        string relativePath,
        string? jsonBody = null,
        Dictionary<string, string>? extraHeaders = null,
        CancellationToken cancellationToken = default)
    {
        var clientId = _clientId ?? Configuration?.GetValue("clientId");
        var clientSecret = Configuration?.GetValue("clientSecret");
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            return (false, HttpStatusCode.Unauthorized, string.Empty, "PayPal credentials are not configured.");
        }

        var baseUrl = PayPalApiBaseUrl;
        using var httpClient = _httpClientFactory.CreateClient("PayPal");

        var accessToken = await GetAccessTokenAsync(
            httpClient,
            baseUrl,
            clientId,
            clientSecret,
            forceRefresh: false,
            cancellationToken);
        if (string.IsNullOrEmpty(accessToken))
        {
            return (false, HttpStatusCode.Unauthorized, string.Empty, "Failed to authenticate with PayPal.");
        }

        var url = $"{baseUrl}{relativePath}";
        using var request = BuildAuthorizedRestRequest(method, url, accessToken, jsonBody, extraHeaders);
        using var response = await httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            var refreshedToken = await GetAccessTokenAsync(
                httpClient,
                baseUrl,
                clientId,
                clientSecret,
                forceRefresh: true,
                cancellationToken);
            if (string.IsNullOrEmpty(refreshedToken))
            {
                return (false, HttpStatusCode.Unauthorized, string.Empty, "Failed to refresh PayPal authentication token.");
            }

            using var retryRequest = BuildAuthorizedRestRequest(method, url, refreshedToken, jsonBody, extraHeaders);
            using var retryResponse = await httpClient.SendAsync(retryRequest, cancellationToken);
            var retryBody = await retryResponse.Content.ReadAsStringAsync(cancellationToken);
            return (retryResponse.IsSuccessStatusCode, retryResponse.StatusCode, retryBody, null);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return (response.IsSuccessStatusCode, response.StatusCode, body, null);
    }

    private static HttpRequestMessage BuildAuthorizedRestRequest(
        HttpMethod method,
        string url,
        string accessToken,
        string? jsonBody,
        Dictionary<string, string>? extraHeaders)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (extraHeaders != null)
        {
            foreach (var kvp in extraHeaders)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    request.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
                }
            }
        }

        if (jsonBody != null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return request;
    }

    /// <summary>
    /// Builds the PayPal invoice payload from the payment link request.
    /// Reconciles line items against request.Amount and falls back to a single total line item on mismatch.
    /// </summary>
    private string BuildInvoicePayload(PaymentLinkRequest request, string? brandName)
    {
        var normalizedCurrency = request.Currency.Trim().ToUpperInvariant();
        var decimals = GetPayPalDecimalPlaces(normalizedCurrency);
        var expectedTotal = Math.Round(request.Amount, decimals, MidpointRounding.AwayFromZero);

        List<object> items = [];

        var useLineItems = false;
        if (request.LineItems is { Count: > 0 })
        {
            decimal lineItemsSum = 0m;
            var allPositiveQuantities = true;
            foreach (var lineItem in request.LineItems)
            {
                if (lineItem.Quantity <= 0 || lineItem.Amount < 0m)
                {
                    allPositiveQuantities = false;
                    break;
                }

                lineItemsSum += Math.Round(lineItem.Amount, decimals, MidpointRounding.AwayFromZero) * lineItem.Quantity;
            }

            useLineItems = allPositiveQuantities && lineItemsSum == expectedTotal;
        }

        if (useLineItems)
        {
            foreach (var lineItem in request.LineItems!)
            {
                items.Add(new
                {
                    name = TruncateString(lineItem.Name, 200),
                    description = lineItem.Description != null ? TruncateString(lineItem.Description, 1000) : null,
                    quantity = lineItem.Quantity.ToString(CultureInfo.InvariantCulture),
                    unit_amount = new
                    {
                        currency_code = normalizedCurrency,
                        value = FormatPayPalAmount(lineItem.Amount, normalizedCurrency)
                    }
                });
            }
        }
        else
        {
            // Single item for the exact total amount (avoids PayPal total drift with discounts, shipping, tax, or gift cards)
            items.Add(new
            {
                name = TruncateString(request.Description ?? "Invoice Payment", 200),
                quantity = "1",
                unit_amount = new
                {
                    currency_code = normalizedCurrency,
                    value = FormatPayPalAmount(request.Amount, normalizedCurrency)
                }
            });
        }

        // Include a short unique suffix so regenerating a payment link after deactivation does not hit DUPLICATE_INVOICE_NUMBER
        var invoiceNumber = $"MER-{request.InvoiceId:N}"[..16] + "-" + Guid.NewGuid().ToString("N")[..6];
        var invoiceMemo = "Merchello Invoice " + request.InvoiceId;

        var invoice = new
        {
            detail = new
            {
                invoice_number = invoiceNumber,
                reference = request.InvoiceId.ToString(),
                currency_code = normalizedCurrency,
                note = request.Description,
                memo = invoiceMemo
            },
            invoicer = !string.IsNullOrEmpty(brandName)
                ? new { business_name = TruncateString(brandName, 300) }
                : null,
            primary_recipients = !string.IsNullOrEmpty(request.CustomerEmail)
                ? new[]
                {
                    new
                    {
                        billing_info = new
                        {
                            email_address = request.CustomerEmail,
                            name = !string.IsNullOrEmpty(request.CustomerName)
                                ? new { full_name = request.CustomerName }
                                : null
                        }
                    }
                }
                : null,
            items
        };

        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        return JsonSerializer.Serialize(invoice, jsonOptions);
    }

    private static string TruncateString(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    // =====================================================
    // Vaulted Payments
    // =====================================================

    /// <inheritdoc />
    /// <remarks>
    /// Creates a PayPal vault setup using the Vault API.
    /// The customer will approve saving their PayPal account for future use.
    /// See: https://developer.paypal.com/docs/checkout/save-payment-methods/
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

        if (string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            return VaultSetupResult.Failed("ReturnUrl is required for PayPal vault setup.");
        }

        if (string.IsNullOrWhiteSpace(request.CancelUrl))
        {
            return VaultSetupResult.Failed("CancelUrl is required for PayPal vault setup.");
        }

        if (string.IsNullOrEmpty(_clientId))
        {
            return VaultSetupResult.Failed("PayPal is not configured. Please add your API credentials.");
        }

        var clientSecret = Configuration?.GetValue("clientSecret");
        if (string.IsNullOrEmpty(clientSecret))
        {
            return VaultSetupResult.Failed("PayPal client secret is not configured.");
        }

        try
        {
            // Create a setup token bound to the initiating Merchello customer (22-char base64url merchant_customer_id)
            var merchantCustomerId = BuildMerchantCustomerId(request.CustomerId);
            var setupPayload = JsonSerializer.Serialize(new
            {
                customer = new
                {
                    merchant_customer_id = merchantCustomerId
                },
                payment_source = new
                {
                    paypal = new
                    {
                        usage_type = "MERCHANT",
                        experience_context = new
                        {
                            return_url = request.ReturnUrl ?? string.Empty,
                            cancel_url = request.CancelUrl ?? string.Empty
                        }
                    }
                }
            });

            var (createOk, createStatus, createResponseContent, authErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Post,
                "/v3/vault/setup-tokens",
                jsonBody: setupPayload,
                extraHeaders: new Dictionary<string, string>
                {
                    ["PayPal-Request-Id"] = TruncateRequestId($"vsetup-{request.CustomerId:N}-{Guid.NewGuid():N}")
                },
                cancellationToken: cancellationToken);

            if (authErr != null)
            {
                return VaultSetupResult.Failed(authErr);
            }

            if (!createOk)
            {
                _logger?.LogWarning(
                    "PayPal vault setup token creation failed ({StatusCode}): {Body}",
                    (int)createStatus,
                    createResponseContent);
                return VaultSetupResult.Failed(createResponseContent.Contains(SavingNotAllowed, StringComparison.Ordinal)
                    ? SavingNotAllowedMessage
                    : $"Failed to create PayPal vault setup token ({(int)createStatus}).");
            }

            using var createDoc = JsonDocument.Parse(createResponseContent);
            var setupTokenId = createDoc.RootElement.GetProperty("id").GetString();

            // Extract the approval URL
            string? approvalUrl = null;
            if (createDoc.RootElement.TryGetProperty("links", out var links))
            {
                foreach (var link in links.EnumerateArray())
                {
                    if (link.TryGetProperty("rel", out var rel) &&
                        rel.GetString() == "approve" &&
                        link.TryGetProperty("href", out var href))
                    {
                        approvalUrl = href.GetString();
                        break;
                    }
                }
            }

            return new VaultSetupResult
            {
                Success = true,
                SetupSessionId = setupTokenId,
                RedirectUrl = approvalUrl,
                SdkConfig = new Dictionary<string, object>
                {
                    ["clientId"] = _clientId,
                    ["setupTokenId"] = setupTokenId ?? string.Empty
                }
            };
        }
        catch (Exception ex)
        {
            return VaultSetupResult.Failed($"PayPal vault setup error: {ex.Message}");
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Confirms a PayPal vault setup and creates a payment token.
    /// Called after customer approves saving their PayPal account.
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

        var trimmedSetupSessionId = request.SetupSessionId.Trim();
        if (trimmedSetupSessionId.IndexOfAny(['/', '\\', '?', '#', ' ', '\r', '\n']) >= 0)
        {
            return VaultConfirmResult.Failed("SetupSessionId format is invalid.");
        }

        if (string.IsNullOrEmpty(_clientId))
        {
            return VaultConfirmResult.Failed("PayPal is not configured.");
        }

        var clientSecret = Configuration?.GetValue("clientSecret");
        if (string.IsNullOrEmpty(clientSecret))
        {
            return VaultConfirmResult.Failed("PayPal client secret is not configured.");
        }

        try
        {
            // Verify setup token ownership before exchanging for a permanent vault payment token
            var expectedMerchantCustomerId = BuildMerchantCustomerId(request.CustomerId);
            var (verifyOk, verifyStatus, verifyContent, verifyAuthErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Get,
                $"/v3/vault/setup-tokens/{Uri.EscapeDataString(trimmedSetupSessionId)}",
                jsonBody: null,
                cancellationToken: cancellationToken);

            if (verifyAuthErr != null)
            {
                return VaultConfirmResult.Failed(verifyAuthErr);
            }

            if (!verifyOk)
            {
                _logger?.LogWarning(
                    "PayPal vault setup token verification failed ({StatusCode}): {Body}",
                    (int)verifyStatus,
                    verifyContent);
                return VaultConfirmResult.Failed($"Failed to verify PayPal vault setup token ({(int)verifyStatus}).");
            }

            string? returnedMerchantCustomerId = null;
            using (var verifyDoc = JsonDocument.Parse(verifyContent))
            {
                if (verifyDoc.RootElement.TryGetProperty("customer", out var verifyCustomer) &&
                    verifyCustomer.TryGetProperty("merchant_customer_id", out var merchantCustomerProp))
                {
                    returnedMerchantCustomerId = merchantCustomerProp.GetString()?.Trim();
                }
            }

            if (string.IsNullOrWhiteSpace(returnedMerchantCustomerId) ||
                !string.Equals(returnedMerchantCustomerId, expectedMerchantCustomerId, StringComparison.Ordinal))
            {
                _logger?.LogWarning(
                    "PayPal vault setup token ownership mismatch for customer {CustomerId} (SetupSessionId={SetupSessionId}).",
                    request.CustomerId,
                    trimmedSetupSessionId);
                return VaultConfirmResult.Failed("Vault setup session does not belong to this customer.");
            }

            // Create a payment token from the setup token
            var tokenPayload = JsonSerializer.Serialize(new
            {
                payment_source = new
                {
                    token = new
                    {
                        id = trimmedSetupSessionId,
                        type = "SETUP_TOKEN"
                    }
                }
            });

            var (createOk, createStatus, createResponseContent, authErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Post,
                "/v3/vault/payment-tokens",
                jsonBody: tokenPayload,
                extraHeaders: new Dictionary<string, string>
                {
                    ["PayPal-Request-Id"] = TruncateRequestId($"vtok-{trimmedSetupSessionId}-{Guid.NewGuid():N}")
                },
                cancellationToken: cancellationToken);

            if (authErr != null)
            {
                return VaultConfirmResult.Failed(authErr);
            }

            if (!createOk)
            {
                _logger?.LogWarning(
                    "PayPal payment token creation failed ({StatusCode}): {Body}",
                    (int)createStatus,
                    createResponseContent);
                return VaultConfirmResult.Failed($"Failed to create PayPal payment token ({(int)createStatus}).");
            }

            using var createDoc = JsonDocument.Parse(createResponseContent);
            var paymentTokenId = createDoc.RootElement.GetProperty("id").GetString();
            var customerId = createDoc.RootElement.TryGetProperty("customer", out var customer)
                && customer.TryGetProperty("id", out var cid)
                    ? cid.GetString()
                    : null;

            // Extract PayPal account email if available
            string? email = null;
            if (createDoc.RootElement.TryGetProperty("payment_source", out var paymentSource) &&
                paymentSource.TryGetProperty("paypal", out var paypal) &&
                paypal.TryGetProperty("email_address", out var emailProp))
            {
                email = emailProp.GetString();
            }

            return new VaultConfirmResult
            {
                Success = true,
                ProviderMethodId = paymentTokenId,
                ProviderCustomerId = customerId,
                MethodType = SavedPaymentMethodType.PayPal,
                DisplayLabel = $"PayPal - {email ?? "account"}",
                ExtendedData = new Dictionary<string, object>
                {
                    ["email"] = email ?? string.Empty
                }
            };
        }
        catch (Exception ex)
        {
            return VaultConfirmResult.Failed($"PayPal vault confirmation error: {ex.Message}");
        }
    }

    internal static string BuildMerchantCustomerId(Guid customerId) =>
        Convert.ToBase64String(customerId.ToByteArray())
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    /// <inheritdoc />
    /// <remarks>
    /// Charges a vaulted PayPal account using payment_source.paypal.vault_id + stored_credential.
    /// Creates an order with vault payment source and auto-captures (or authorizes when captureMode=AUTHORIZE).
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

        if (string.IsNullOrEmpty(_clientId))
        {
            return PaymentResult.Failed("PayPal is not configured.");
        }

        var clientSecret = Configuration?.GetValue("clientSecret");
        if (string.IsNullOrEmpty(clientSecret))
        {
            return PaymentResult.Failed("PayPal client secret is not configured.");
        }

        var paymentAttempted = false;

        try
        {
            var isAuthorizeMode = _captureIntent == CheckoutPaymentIntent.Authorize;
            var normalizedCurrency = request.CurrencyCode.Trim().ToUpperInvariant();

            // Create order using PayPal's valid vault_id + stored_credential contract
            var orderPayload = JsonSerializer.Serialize(new
            {
                intent = isAuthorizeMode ? "AUTHORIZE" : "CAPTURE",
                purchase_units = new[]
                {
                    new
                    {
                        reference_id = request.InvoiceId.ToString(),
                        custom_id = request.InvoiceId.ToString(),
                        description = request.Description,
                        amount = new
                        {
                            currency_code = normalizedCurrency,
                            value = FormatPayPalAmount(request.Amount, normalizedCurrency)
                        }
                    }
                },
                payment_source = new
                {
                    paypal = new
                    {
                        vault_id = request.ProviderMethodId,
                        stored_credential = new
                        {
                            payment_initiator = "MERCHANT",
                            usage_pattern = "UNSCHEDULED_POSTPAID",
                            usage = "SUBSEQUENT"
                        }
                    }
                }
            });

            // PayPal-Request-Id is mandatory whenever payment_source is provided
            var orderRequestId = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
                ? TruncateRequestId(request.IdempotencyKey.Trim())
                : TruncateRequestId($"vault-{request.InvoiceId:N}-{Guid.NewGuid():N}");

            paymentAttempted = true;
            var (orderOk, orderStatusCode, orderResponseContent, authErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Post,
                "/v2/checkout/orders",
                jsonBody: orderPayload,
                extraHeaders: new Dictionary<string, string>
                {
                    ["PayPal-Request-Id"] = orderRequestId,
                    ["Prefer"] = "return=representation"
                },
                cancellationToken: cancellationToken);

            if (authErr != null)
            {
                return PaymentResult.Failed(authErr);
            }

            if (!orderOk)
            {
                _logger?.LogWarning(
                    "PayPal vaulted order creation failed ({StatusCode}): {Body}",
                    (int)orderStatusCode,
                    orderResponseContent);
                var orderError = $"PayPal order creation failed ({(int)orderStatusCode}).";
                return IsAmbiguousStatusCode((int)orderStatusCode)
                    ? PaymentResult.TransientFailure(orderError)
                    : PaymentResult.Failed(orderError);
            }

            using var orderDoc = JsonDocument.Parse(orderResponseContent);
            var orderId = orderDoc.RootElement.GetProperty("id").GetString();
            var orderStatus = orderDoc.RootElement.GetProperty("status").GetString();

            // If order is already completed (auto-captured / auto-authorized), verify payment status, currency, and amount
            if (orderStatus == "COMPLETED")
            {
                return BuildVaultedPaymentResult(orderDoc.RootElement, orderId!, request.Amount, normalizedCurrency, isAuthorizeMode);
            }

            // If order is approved, capture or authorize it
            if (orderStatus == "APPROVED")
            {
                var action = isAuthorizeMode ? "authorize" : "capture";
                var (actionOk, actionStatusCode, actionResponseContent, actionAuthErr) = await SendPayPalRestRequestAsync(
                    HttpMethod.Post,
                    $"/v2/checkout/orders/{Uri.EscapeDataString(orderId!)}/{action}",
                    jsonBody: "{}",
                    extraHeaders: new Dictionary<string, string>
                    {
                        ["PayPal-Request-Id"] = TruncateRequestId($"{orderRequestId}-{action}"),
                        ["Prefer"] = "return=representation"
                    },
                    cancellationToken: cancellationToken);

                if (actionAuthErr != null)
                {
                    return PaymentResult.Failed(actionAuthErr);
                }

                if (!actionOk)
                {
                    _logger?.LogWarning(
                        "PayPal vaulted order {Action} failed ({StatusCode}): {Body}",
                        action,
                        (int)actionStatusCode,
                        actionResponseContent);
                    var actionError = $"PayPal {action} failed ({(int)actionStatusCode}).";
                    return IsAmbiguousStatusCode((int)actionStatusCode)
                        ? PaymentResult.TransientFailure(actionError)
                        : PaymentResult.Failed(actionError);
                }

                using var actionDoc = JsonDocument.Parse(actionResponseContent);
                return BuildVaultedPaymentResult(actionDoc.RootElement, orderId!, request.Amount, normalizedCurrency, isAuthorizeMode);
            }

            var unexpectedStatus = $"Unexpected order status: {orderStatus}";
            return orderStatus is "CREATED" or "SAVED" or "PAYER_ACTION_REQUIRED" or "VOIDED"
                ? PaymentResult.Failed(unexpectedStatus)
                : PaymentResult.TransientFailure(unexpectedStatus);
        }
        catch (Exception ex)
        {
            return paymentAttempted
                ? PaymentResult.TransientFailure($"PayPal error: {ex.Message}")
                : PaymentResult.Failed($"PayPal error: {ex.Message}");
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Deletes a vaulted PayPal payment token. HTTP 404 is treated as idempotent success.
    /// See: https://developer.paypal.com/docs/api/payment-tokens/v3/#payment-tokens_delete
    /// </remarks>
    public override async Task<bool> DeleteVaultedMethodAsync(
        string providerMethodId,
        string? providerCustomerId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(_clientId) || string.IsNullOrWhiteSpace(providerMethodId))
        {
            return false;
        }

        var clientSecret = Configuration?.GetValue("clientSecret");
        if (string.IsNullOrEmpty(clientSecret))
        {
            return false;
        }

        try
        {
            var (ok, statusCode, _, authErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Delete,
                $"/v3/vault/payment-tokens/{Uri.EscapeDataString(providerMethodId)}",
                cancellationToken: cancellationToken);

            if (authErr != null)
            {
                return false;
            }

            return ok || statusCode == HttpStatusCode.NotFound;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to delete PayPal vaulted payment method {Token}.", providerMethodId);
            return false;
        }
    }

    internal string FormatPayPalAmount(decimal amount, string? currencyCode)
    {
        var decimals = GetPayPalDecimalPlaces(currencyCode);
        var rounded = Math.Round(amount, decimals, MidpointRounding.AwayFromZero);
        return decimals == 0
            ? rounded.ToString("F0", CultureInfo.InvariantCulture)
            : rounded.ToString("F2", CultureInfo.InvariantCulture);
    }

    private int GetPayPalDecimalPlaces(string? currencyCode)
    {
        if (string.IsNullOrWhiteSpace(currencyCode))
        {
            return 2;
        }

        // PayPal-specific zero-decimal currencies (includes HUF & TWD which ISO 4217 treats as 2-decimal)
        if (PayPalZeroDecimalCurrencies.Contains(currencyCode.Trim()))
        {
            return 0;
        }

        if (_currencyService != null)
        {
            return _currencyService.GetDecimalPlaces(currencyCode) == 0 ? 0 : 2;
        }

        return 2;
    }

    private PaymentResult BuildVaultedPaymentResult(
        JsonElement orderElement,
        string fallbackOrderId,
        decimal expectedAmount,
        string expectedCurrency,
        bool isAuthorizeMode)
    {
        JsonElement? paymentEl = null;
        string? unitCurrency = null;
        var arrayName = isAuthorizeMode ? "authorizations" : "captures";

        if (orderElement.TryGetProperty("purchase_units", out var purchaseUnits) &&
            purchaseUnits.ValueKind == JsonValueKind.Array &&
            purchaseUnits.GetArrayLength() > 0)
        {
            var firstUnit = purchaseUnits[0];
            if (firstUnit.TryGetProperty("amount", out var unitAmt) &&
                unitAmt.TryGetProperty("currency_code", out var unitCurr))
            {
                unitCurrency = unitCurr.GetString();
            }

            if (firstUnit.TryGetProperty("payments", out var payments) &&
                payments.TryGetProperty(arrayName, out var entries) &&
                entries.ValueKind == JsonValueKind.Array &&
                entries.GetArrayLength() > 0)
            {
                paymentEl = entries[0];
            }
        }

        var paymentId = paymentEl.HasValue && paymentEl.Value.TryGetProperty("id", out var idProp)
            ? idProp.GetString()
            : null;
        var transactionId = paymentId ?? fallbackOrderId;

        if (paymentEl.HasValue && paymentEl.Value.TryGetProperty("status", out var statusProp))
        {
            var status = statusProp.GetString();
            if (string.Equals(status, "PENDING", StringComparison.OrdinalIgnoreCase))
            {
                return PaymentResult.Pending(transactionId, expectedAmount);
            }

            var expectedSuccessStatus = isAuthorizeMode ? "CREATED" : "COMPLETED";
            if (!string.IsNullOrWhiteSpace(status) &&
                !string.Equals(status, expectedSuccessStatus, StringComparison.OrdinalIgnoreCase) &&
                !(isAuthorizeMode && string.Equals(status, "COMPLETED", StringComparison.OrdinalIgnoreCase)))
            {
                return status.ToUpperInvariant() is "DECLINED" or "DENIED" or "FAILED" or "VOIDED" or "REFUNDED"
                    ? PaymentResult.Declined($"PayPal vaulted payment status was {status}.", status)
                    : PaymentResult.TransientFailure($"Unexpected PayPal vaulted payment status: {status}.", status);
            }
        }

        var actualAmount = expectedAmount;
        string? actualCurrency = unitCurrency;
        if (paymentEl.HasValue && paymentEl.Value.TryGetProperty("amount", out var amountObj))
        {
            if (amountObj.TryGetProperty("currency_code", out var currProp))
            {
                actualCurrency = currProp.GetString();
            }

            if (amountObj.TryGetProperty("value", out var valProp) &&
                decimal.TryParse(valProp.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedVal))
            {
                actualAmount = parsedVal;
            }
        }

        var validationError = ValidatePayPalCapturedAmountAndCurrency(actualAmount, actualCurrency, expectedAmount, expectedCurrency);
        if (validationError != null)
        {
            return PaymentMismatch.Create(isMoneyTaken: true, validationError, "AMOUNT_MISMATCH", transactionId);
        }

        string? settlementCurrency = null;
        decimal? settlementAmount = null;
        decimal? settlementRate = null;
        if (!isAuthorizeMode &&
            paymentEl.HasValue &&
            paymentEl.Value.TryGetProperty("seller_receivable_breakdown", out var breakdown))
        {
            if (breakdown.TryGetProperty("receivable_amount", out var receivable) ||
                breakdown.TryGetProperty("net_amount", out receivable))
            {
                if (receivable.TryGetProperty("currency_code", out var sc))
                {
                    settlementCurrency = sc.GetString()?.Trim().ToUpperInvariant();
                }

                if (receivable.TryGetProperty("value", out var sv) &&
                    decimal.TryParse(sv.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedSettlement))
                {
                    settlementAmount = parsedSettlement;
                }
            }

            if (breakdown.TryGetProperty("exchange_rate", out var fxObj) &&
                fxObj.TryGetProperty("value", out var fxVal) &&
                decimal.TryParse(fxVal.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedFx) &&
                parsedFx > 0m)
            {
                settlementRate = parsedFx;
            }
        }

        return new PaymentResult
        {
            Success = true,
            Status = isAuthorizeMode ? PaymentResultStatus.Authorized : PaymentResultStatus.Completed,
            TransactionId = transactionId,
            Amount = actualAmount,
            SettlementCurrency = settlementCurrency,
            SettlementAmount = settlementAmount,
            SettlementExchangeRate = settlementRate
        };
    }

    private static (string? Currency, decimal? Amount, decimal? ExchangeRate) ExtractPayPalSettlement(
        SellerReceivableBreakdown? breakdown)
    {
        if (breakdown == null)
        {
            return (null, null, null);
        }

        var receivable = breakdown.ReceivableAmount ?? breakdown.NetAmount;
        var settlementCurrency = string.IsNullOrWhiteSpace(receivable?.CurrencyCode)
            ? null
            : receivable.CurrencyCode.Trim().ToUpperInvariant();
        decimal? settlementAmount = decimal.TryParse(
            receivable?.MValue,
            NumberStyles.Number,
            CultureInfo.InvariantCulture,
            out var parsedAmt)
            ? parsedAmt
            : null;
        decimal? settlementRate = decimal.TryParse(
            breakdown.ExchangeRate?.MValue,
            NumberStyles.Number,
            CultureInfo.InvariantCulture,
            out var parsedRate) && parsedRate > 0m
            ? parsedRate
            : null;

        return (settlementCurrency, settlementAmount, settlementRate);
    }

    private string? ValidatePayPalOrderAgainstExpected(
        PaypalServerSdk.Standard.Models.Order order,
        Guid expectedInvoiceId,
        decimal? expectedAmount,
        string? expectedCurrency)
    {
        var purchaseUnit = order.PurchaseUnits?.FirstOrDefault();
        if (purchaseUnit == null)
        {
            return "PayPal order contains no purchase unit.";
        }

        if (expectedInvoiceId != Guid.Empty)
        {
            var orderInvoiceRef = purchaseUnit.CustomId ?? purchaseUnit.ReferenceId;
            if (string.IsNullOrWhiteSpace(orderInvoiceRef) ||
                !Guid.TryParse(orderInvoiceRef, out var parsedInvoiceId) ||
                parsedInvoiceId != expectedInvoiceId)
            {
                return "PayPal order does not match this invoice.";
            }
        }

        if (expectedAmount.HasValue || !string.IsNullOrWhiteSpace(expectedCurrency))
        {
            if (!decimal.TryParse(
                    purchaseUnit.Amount?.MValue,
                    NumberStyles.Number,
                    CultureInfo.InvariantCulture,
                    out var orderAmount))
            {
                return "PayPal order amount is missing or invalid.";
            }

            if (!string.IsNullOrWhiteSpace(expectedCurrency) &&
                string.IsNullOrWhiteSpace(purchaseUnit.Amount?.CurrencyCode))
            {
                return "PayPal order currency is missing.";
            }

            var amountError = ValidatePayPalCapturedAmountAndCurrency(
                orderAmount,
                purchaseUnit.Amount?.CurrencyCode,
                expectedAmount,
                expectedCurrency);
            if (amountError != null)
            {
                return amountError;
            }
        }

        return null;
    }

    internal string? ValidatePayPalCapturedAmountAndCurrency(
        decimal actualAmount,
        string? actualCurrency,
        decimal? expectedAmount,
        string? expectedCurrency)
    {
        if (!string.IsNullOrWhiteSpace(expectedCurrency))
        {
            if (string.IsNullOrWhiteSpace(actualCurrency))
            {
                return $"PayPal currency is missing; expected {expectedCurrency.Trim().ToUpperInvariant()}.";
            }

            if (!string.Equals(actualCurrency, expectedCurrency, StringComparison.OrdinalIgnoreCase))
            {
                return $"PayPal currency mismatch: expected {expectedCurrency.Trim().ToUpperInvariant()}, got {actualCurrency.Trim().ToUpperInvariant()}.";
            }
        }

        if (expectedAmount.HasValue)
        {
            var effectiveCurrency = expectedCurrency ?? actualCurrency;
            var decimals = GetPayPalDecimalPlaces(effectiveCurrency);
            var tolerance = decimals == 0 ? 1m : 0.01m;
            if (Math.Abs(actualAmount - expectedAmount.Value) > tolerance)
            {
                return $"PayPal amount mismatch: expected {FormatPayPalAmount(expectedAmount.Value, effectiveCurrency)}, got {FormatPayPalAmount(actualAmount, effectiveCurrency)}.";
            }
        }

        return null;
    }

    /// <summary>
    /// PayPal's refund reference allows 10,000 characters, but its idempotency guide speaks of 38. The numbered refunds of
    /// a return differ only after that, so each gets a UUID made from its key. All other keys are sent as released versions
    /// sent them: PayPal could pay a refund twice when it is repeated with another ID.
    /// </summary>
    private static string GetRefundRequestId(string key) =>
        ReturnRefundPlans.IsNumberedKey(key)
            ? new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16)).ToString()
            : TruncateRequestId(key);

    private static string TruncateRequestId(string key) =>
        key.Length <= 108 ? key : key[..108];

    // =========================================================================
    // ISubscriptionPaymentProvider (PayPal Subscriptions REST v1 — Milestone P5.1)
    // =========================================================================

    public SubscriptionProviderCapabilities SubscriptionCapabilities { get; } = new()
    {
        SupportsSubscriptions = true,
        SupportsPause = true,
        SupportsQuantityChange = true,
        SupportsCustomerPortal = false,
        SupportsTrialPeriods = true,
        SupportsCancelAtPeriodEnd = false,
        SupportsSkipNextBilling = false,
        SupportsPaymentMethodChange = false,
        SupportsRenewalShipping = true,
        // The buyer still has to approve it at PayPal. One that was made without our knowledge is never approved, so it charges nothing.
        SupportsSafeCreateRetry = true
    };

    public async Task<ProviderSubscriptionResult> CreateSubscriptionAsync(
        CreateProviderSubscriptionRequest request,
        CancellationToken ct = default)
    {
        try
        {
            var effectivePlanId = request.ProviderPlanId;
            var billsShipping = string.IsNullOrWhiteSpace(effectivePlanId) && request.ShippingAmount is > 0m;
            if (string.IsNullOrWhiteSpace(effectivePlanId))
            {
                var (planId, planErr) = await EnsureDynamicPayPalPlanAsync(
                    request.ProductId,
                    request.PlanName,
                    request.CurrencyCode,
                    billsShipping ? request.RenewalTotal : request.UnitAmount,
                    request.BillingInterval,
                    request.BillingIntervalCount,
                    ct);
                if (planErr != null || string.IsNullOrWhiteSpace(planId))
                {
                    return ProviderSubscriptionResult.Failed(
                        planErr ?? "Unable to provision a PayPal Billing Plan for this subscription product.");
                }

                effectivePlanId = planId;
            }

            var payloadObj = new Dictionary<string, object?>
            {
                ["plan_id"] = effectivePlanId,
                ["quantity"] = billsShipping ? "1" : Math.Max(1, request.Quantity).ToString(CultureInfo.InvariantCulture),
                ["subscriber"] = new { email_address = request.CustomerEmail },
                ["custom_id"] = request.CustomerId.ToString()
            };

            var validReturnUrl = TryGetValidAbsoluteHttpUrl(request.ReturnUrl);
            var validCancelUrl = TryGetValidAbsoluteHttpUrl(request.CancelUrl);
            if (!string.IsNullOrEmpty(validReturnUrl) || !string.IsNullOrEmpty(validCancelUrl))
            {
                var appContext = new Dictionary<string, string>();
                if (!string.IsNullOrEmpty(validReturnUrl)) appContext["return_url"] = validReturnUrl;
                if (!string.IsNullOrEmpty(validCancelUrl)) appContext["cancel_url"] = validCancelUrl;
                payloadObj["application_context"] = appContext;
            }

            DateTime? effectiveStartUtc = null;
            if (request.FirstBillingDateUtc.HasValue &&
                request.FirstBillingDateUtc.Value > DateTime.UtcNow.AddMinutes(5))
            {
                effectiveStartUtc = request.FirstBillingDateUtc.Value.ToUniversalTime();
            }
            else if (request.TrialDays is > 0)
            {
                effectiveStartUtc = DateTime.UtcNow.AddDays(request.TrialDays.Value);
            }

            if (effectiveStartUtc.HasValue)
            {
                payloadObj["start_time"] = effectiveStartUtc.Value.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            }

            var payload = JsonSerializer.Serialize(payloadObj);

            var subRequestId = request.Metadata.TryGetValue("idempotencyKey", out var explicitKey) && !string.IsNullOrWhiteSpace(explicitKey)
                ? TruncateRequestId(explicitKey)
                : request.Metadata.TryGetValue("invoiceId", out var invoiceKey) && !string.IsNullOrWhiteSpace(invoiceKey)
                    ? TruncateRequestId($"sub-{invoiceKey}-{request.ProductId:N}")
                    : TruncateRequestId($"sub-{request.CustomerId:N}-{Guid.NewGuid():N}");

            var (ok, statusCode, body, authErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Post,
                "/v1/billing/subscriptions",
                jsonBody: payload,
                extraHeaders: new Dictionary<string, string>
                {
                    ["PayPal-Request-Id"] = subRequestId
                },
                cancellationToken: ct);

            if (authErr != null)
            {
                return ProviderSubscriptionResult.Failed(authErr);
            }

            if (!ok)
            {
                _logger?.LogWarning(
                    "PayPal subscription creation failed ({StatusCode}): {Body}",
                    (int)statusCode,
                    body);
                return ProviderSubscriptionResult.Failed($"PayPal subscription creation failed ({(int)statusCode}).");
            }

            using var doc = JsonDocument.Parse(body);
            var id = doc.RootElement.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(id))
            {
                _logger?.LogWarning("PayPal subscription creation returned success without a subscription ID: {Body}", body);
                return ProviderSubscriptionResult.Failed("PayPal did not return a valid subscription identifier.");
            }

            var ppStatus = doc.RootElement.TryGetProperty("status", out var stProp) ? stProp.GetString() : null;
            var approveUrl = ExtractApproveLink(doc.RootElement);

            // Do not report Active while awaiting buyer approval on PayPal hosted page
            var isAwaitingApproval =
                string.Equals(ppStatus, "APPROVAL_PENDING", StringComparison.OrdinalIgnoreCase) ||
                (!string.Equals(ppStatus, "ACTIVE", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(approveUrl));

            var hasTrial = request.TrialDays is > 0 && !request.FirstBillingDateUtc.HasValue;
            var mappedStatus = isAwaitingApproval
                ? Merchello.Core.Subscriptions.Models.SubscriptionStatus.Unpaid
                : hasTrial
                    ? Merchello.Core.Subscriptions.Models.SubscriptionStatus.Trialing
                    : Merchello.Core.Subscriptions.Models.SubscriptionStatus.Active;

            return ProviderSubscriptionResult.Succeeded(
                providerSubscriptionId: id,
                status: mappedStatus,
                providerPlanId: effectivePlanId,
                nextBillingDateUtc: effectiveStartUtc,
                trialEndsAtUtc: hasTrial ? effectiveStartUtc : null,
                approvalRedirectUrl: approveUrl);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "PayPal subscription creation failed with exception.");
            return ProviderSubscriptionResult.Failed("Unable to create PayPal subscription.");
        }
    }

    /// <summary>
    /// Dynamically ensures a PayPal Catalog Product and Billing Plan exist when the merchant has not configured
    /// an explicit <c>PayPal:PlanId</c> on the product root (mirroring Stripe's dynamic PriceData provisioning).
    /// </summary>
    private async Task<(string? PlanId, string? Error)> EnsureDynamicPayPalPlanAsync(
        Guid productId,
        string? planName,
        string? currencyCode,
        decimal price,
        Merchello.Core.Subscriptions.Models.BillingInterval billingInterval,
        int billingIntervalCount,
        CancellationToken ct)
    {
        var currency = string.IsNullOrWhiteSpace(currencyCode)
            ? "USD"
            : currencyCode.Trim().ToUpperInvariant();
        if (price <= 0m)
        {
            return (null, "PayPal billing plan creation requires a positive recurring unit amount.");
        }

        var deterministicProductId = $"merchello_prod_{productId:N}";
        var name = string.IsNullOrWhiteSpace(planName) ? "Subscription Plan" : planName.Trim();
        var truncatedName = name.Length <= 127 ? name : name[..127];

        // Step 1: Ensure Catalog Product exists (idempotent via deterministic ID; 422 DUPLICATE_RESOURCE_IDENTIFIER means it already exists)
        var productPayload = JsonSerializer.Serialize(new
        {
            id = deterministicProductId,
            name = truncatedName,
            type = "SERVICE"
        });
        var (prodOk, prodStatus, prodBody, prodAuthErr) = await SendPayPalRestRequestAsync(
            HttpMethod.Post,
            "/v1/catalogs/products",
            jsonBody: productPayload,
            extraHeaders: new Dictionary<string, string>
            {
                ["PayPal-Request-Id"] = TruncateRequestId($"prod-{deterministicProductId}")
            },
            cancellationToken: ct);
        if (prodAuthErr != null)
        {
            return (null, prodAuthErr);
        }

        var productAlreadyExists = !prodOk &&
            ((int)prodStatus == 422 || (int)prodStatus == 409) &&
            !string.IsNullOrWhiteSpace(prodBody) &&
            prodBody.Contains("DUPLICATE", StringComparison.OrdinalIgnoreCase);

        if (!prodOk && !productAlreadyExists)
        {
            _logger?.LogWarning(
                "PayPal catalog product creation failed ({StatusCode}): {Body}",
                (int)prodStatus,
                prodBody);
            return (null, $"PayPal catalog product creation failed ({(int)prodStatus}).");
        }

        // Step 2: Create Billing Plan for this product, price, currency, and cadence
        var intervalUnit = billingInterval switch
        {
            Merchello.Core.Subscriptions.Models.BillingInterval.Daily => "DAY",
            Merchello.Core.Subscriptions.Models.BillingInterval.Weekly => "WEEK",
            Merchello.Core.Subscriptions.Models.BillingInterval.Yearly => "YEAR",
            _ => "MONTH"
        };
        var intervalCount = Math.Max(1, billingIntervalCount);
        var formattedAmount = FormatPayPalAmount(price, currency);

        var planPayload = JsonSerializer.Serialize(new
        {
            product_id = deterministicProductId,
            name = truncatedName,
            status = "ACTIVE",
            quantity_supported = true,
            billing_cycles = new[]
            {
                new
                {
                    frequency = new
                    {
                        interval_unit = intervalUnit,
                        interval_count = intervalCount
                    },
                    tenure_type = "REGULAR",
                    sequence = 1,
                    total_cycles = 0,
                    pricing_scheme = new
                    {
                        fixed_price = new
                        {
                            value = formattedAmount,
                            currency_code = currency
                        }
                    }
                }
            },
            payment_preferences = new
            {
                auto_bill_outstanding = true,
                payment_failure_threshold = 3
            }
        });

        var planRequestId = TruncateRequestId(
            $"plan-{productId:N}-{currency}-{formattedAmount.Replace('.', '_')}-{intervalUnit}-{intervalCount}");
        var (planOk, planStatus, planBody, planAuthErr) = await SendPayPalRestRequestAsync(
            HttpMethod.Post,
            "/v1/billing/plans",
            jsonBody: planPayload,
            extraHeaders: new Dictionary<string, string>
            {
                ["PayPal-Request-Id"] = planRequestId
            },
            cancellationToken: ct);
        if (planAuthErr != null)
        {
            return (null, planAuthErr);
        }

        if (!planOk || string.IsNullOrWhiteSpace(planBody))
        {
            _logger?.LogWarning(
                "PayPal billing plan creation failed ({StatusCode}): {Body}",
                (int)planStatus,
                planBody);
            return (null, $"PayPal billing plan creation failed ({(int)planStatus}).");
        }

        using var planDoc = JsonDocument.Parse(planBody);
        var createdPlanId = planDoc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(createdPlanId))
        {
            return (null, "PayPal did not return a valid billing plan identifier.");
        }

        return (createdPlanId, null);
    }

    public async Task<ProviderSubscriptionResult> CancelSubscriptionAsync(
        string providerSubscriptionId,
        bool cancelAtPeriodEnd = true,
        string? reason = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerSubscriptionId))
        {
            return ProviderSubscriptionResult.Failed("Provider subscription ID is required.");
        }

        try
        {
            var (ok, statusCode, body, authErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Post,
                $"/v1/billing/subscriptions/{Uri.EscapeDataString(providerSubscriptionId)}/cancel",
                jsonBody: JsonSerializer.Serialize(new { reason = reason ?? "Cancelled by merchant or customer" }),
                extraHeaders: new Dictionary<string, string>
                {
                    ["PayPal-Request-Id"] = TruncateRequestId($"sub-cancel-{providerSubscriptionId}-{Guid.NewGuid():N}")
                },
                cancellationToken: ct);

            if (authErr != null)
            {
                return ProviderSubscriptionResult.Failed(authErr);
            }

            if (!ok)
            {
                _logger?.LogWarning(
                    "PayPal subscription cancel failed for {SubscriptionId} ({StatusCode}): {Body}",
                    providerSubscriptionId,
                    (int)statusCode,
                    body);
                return ProviderSubscriptionResult.Failed($"PayPal cancel failed ({(int)statusCode}).");
            }

            return ProviderSubscriptionResult.Succeeded(
                providerSubscriptionId,
                Merchello.Core.Subscriptions.Models.SubscriptionStatus.Cancelled);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "PayPal subscription cancel failed for {SubscriptionId}.", providerSubscriptionId);
            return ProviderSubscriptionResult.Failed("Unable to cancel PayPal subscription.");
        }
    }

    public async Task<ProviderSubscriptionResult> PauseSubscriptionAsync(
        string providerSubscriptionId,
        DateTime? resumeAtUtc = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerSubscriptionId))
        {
            return ProviderSubscriptionResult.Failed("Provider subscription ID is required.");
        }

        try
        {
            var (ok, statusCode, body, authErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Post,
                $"/v1/billing/subscriptions/{Uri.EscapeDataString(providerSubscriptionId)}/suspend",
                jsonBody: JsonSerializer.Serialize(new { reason = "Paused" }),
                extraHeaders: new Dictionary<string, string>
                {
                    ["PayPal-Request-Id"] = TruncateRequestId($"sub-pause-{providerSubscriptionId}-{Guid.NewGuid():N}")
                },
                cancellationToken: ct);

            if (authErr != null)
            {
                return ProviderSubscriptionResult.Failed(authErr);
            }

            if (!ok)
            {
                _logger?.LogWarning(
                    "PayPal subscription suspend failed for {SubscriptionId} ({StatusCode}): {Body}",
                    providerSubscriptionId,
                    (int)statusCode,
                    body);
                return ProviderSubscriptionResult.Failed($"PayPal suspend failed ({(int)statusCode}).");
            }

            return ProviderSubscriptionResult.Succeeded(
                providerSubscriptionId,
                Merchello.Core.Subscriptions.Models.SubscriptionStatus.Paused);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "PayPal subscription suspend failed for {SubscriptionId}.", providerSubscriptionId);
            return ProviderSubscriptionResult.Failed("Unable to pause PayPal subscription.");
        }
    }

    public async Task<ProviderSubscriptionResult> ResumeSubscriptionAsync(
        string providerSubscriptionId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerSubscriptionId))
        {
            return ProviderSubscriptionResult.Failed("Provider subscription ID is required.");
        }

        try
        {
            var (ok, statusCode, body, authErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Post,
                $"/v1/billing/subscriptions/{Uri.EscapeDataString(providerSubscriptionId)}/activate",
                jsonBody: JsonSerializer.Serialize(new { reason = "Resumed" }),
                extraHeaders: new Dictionary<string, string>
                {
                    ["PayPal-Request-Id"] = TruncateRequestId($"sub-resume-{providerSubscriptionId}-{Guid.NewGuid():N}")
                },
                cancellationToken: ct);

            if (authErr != null)
            {
                return ProviderSubscriptionResult.Failed(authErr);
            }

            if (!ok)
            {
                _logger?.LogWarning(
                    "PayPal subscription activate failed for {SubscriptionId} ({StatusCode}): {Body}",
                    providerSubscriptionId,
                    (int)statusCode,
                    body);
                return ProviderSubscriptionResult.Failed($"PayPal activate failed ({(int)statusCode}).");
            }

            return ProviderSubscriptionResult.Succeeded(
                providerSubscriptionId,
                Merchello.Core.Subscriptions.Models.SubscriptionStatus.Active);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "PayPal subscription activate failed for {SubscriptionId}.", providerSubscriptionId);
            return ProviderSubscriptionResult.Failed("Unable to resume PayPal subscription.");
        }
    }

    public Task<ProviderSubscriptionResult> UpdateSubscriptionQuantityAsync(
        string providerSubscriptionId,
        int quantity,
        CancellationToken ct = default) =>
        ReviseSubscriptionAsync(
            providerSubscriptionId,
            new Dictionary<string, string> { ["quantity"] = Math.Max(1, quantity).ToString(CultureInfo.InvariantCulture) },
            planId: null,
            ct);

    /// <summary>
    /// A new plan at the new amount. PayPal keeps billing the old one until the buyer approves the change.
    /// See https://developer.paypal.com/api/subscriptions/v1/subscriptions-revise
    /// </summary>
    public async Task<ProviderSubscriptionResult> UpdateSubscriptionRenewalAmountAsync(
        UpdateProviderSubscriptionAmountRequest request,
        CancellationToken ct = default)
    {
        try
        {
            var (planId, planError) = await EnsureDynamicPayPalPlanAsync(
                request.ProductId,
                request.PlanName,
                request.CurrencyCode,
                request.RenewalTotal,
                request.BillingInterval,
                request.BillingIntervalCount,
                ct);
            return string.IsNullOrWhiteSpace(planId)
                ? ProviderSubscriptionResult.Failed(planError ?? "Unable to provision a PayPal Billing Plan for the new amount.")
                : await ReviseSubscriptionAsync(
                    request.ProviderSubscriptionId,
                    new Dictionary<string, string> { ["plan_id"] = planId, ["quantity"] = "1" },
                    planId,
                    ct);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "PayPal renewal amount update failed for {SubscriptionId}.", request.ProviderSubscriptionId);
            return ProviderSubscriptionResult.Failed("Unable to update the PayPal renewal amount.");
        }
    }

    private async Task<ProviderSubscriptionResult> ReviseSubscriptionAsync(
        string providerSubscriptionId,
        Dictionary<string, string> changes,
        string? planId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerSubscriptionId))
        {
            return ProviderSubscriptionResult.Failed("Provider subscription ID is required.");
        }

        try
        {
            var (ok, statusCode, body, authErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Post,
                $"/v1/billing/subscriptions/{Uri.EscapeDataString(providerSubscriptionId)}/revise",
                jsonBody: JsonSerializer.Serialize(changes),
                extraHeaders: new Dictionary<string, string>
                {
                    ["PayPal-Request-Id"] = TruncateRequestId($"sub-revise-{providerSubscriptionId}-{Guid.NewGuid():N}")
                },
                cancellationToken: ct);

            if (authErr != null)
            {
                return ProviderSubscriptionResult.Failed(authErr);
            }

            if (!ok)
            {
                _logger?.LogWarning(
                    "PayPal subscription revise failed for {SubscriptionId} ({StatusCode}): {Body}",
                    providerSubscriptionId,
                    (int)statusCode,
                    body);
                return ProviderSubscriptionResult.Failed($"PayPal revise failed ({(int)statusCode}).");
            }

            string? approveUrl = null;
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                approveUrl = ExtractApproveLink(doc.RootElement);
            }

            return ProviderSubscriptionResult.Succeeded(
                providerSubscriptionId,
                Merchello.Core.Subscriptions.Models.SubscriptionStatus.Active,
                providerPlanId: planId,
                approvalRedirectUrl: approveUrl);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "PayPal subscription revise failed for {SubscriptionId}.", providerSubscriptionId);
            return ProviderSubscriptionResult.Failed("Unable to update the PayPal subscription.");
        }
    }

    public async Task<ProviderSubscriptionResult> GetProviderSubscriptionAsync(
        string providerSubscriptionId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerSubscriptionId))
        {
            return ProviderSubscriptionResult.Failed("Provider subscription ID is required.");
        }

        try
        {
            var (ok, statusCode, body, authErr) = await SendPayPalRestRequestAsync(
                HttpMethod.Get,
                $"/v1/billing/subscriptions/{Uri.EscapeDataString(providerSubscriptionId)}",
                cancellationToken: ct);

            if (authErr != null)
            {
                return ProviderSubscriptionResult.Failed(authErr);
            }

            if (!ok || string.IsNullOrWhiteSpace(body))
            {
                _logger?.LogWarning(
                    "PayPal GetProviderSubscription failed for {SubscriptionId} ({StatusCode}): {Body}",
                    providerSubscriptionId,
                    (int)statusCode,
                    body);
                return ProviderSubscriptionResult.Failed($"PayPal subscription lookup failed ({(int)statusCode}).");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() : providerSubscriptionId;
            var planId = root.TryGetProperty("plan_id", out var planProp) ? planProp.GetString() : null;
            var ppStatus = root.TryGetProperty("status", out var statusProp) ? statusProp.GetString() : null;
            var approveUrl = ExtractApproveLink(root);

            DateTime? nextBillingDateUtc = null;
            DateTime? currentPeriodStartUtc = null;
            var isInActiveTrial = false;

            if (root.TryGetProperty("billing_info", out var billingInfo) &&
                billingInfo.ValueKind == JsonValueKind.Object)
            {
                if (billingInfo.TryGetProperty("next_billing_time", out var nextTimeProp) &&
                    DateTime.TryParse(nextTimeProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsedNext))
                {
                    nextBillingDateUtc = parsedNext;
                }

                if (billingInfo.TryGetProperty("last_payment", out var lastPay) &&
                    lastPay.ValueKind == JsonValueKind.Object &&
                    lastPay.TryGetProperty("time", out var lastTimeProp) &&
                    DateTime.TryParse(lastTimeProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsedLast))
                {
                    currentPeriodStartUtc = parsedLast;
                }

                if (billingInfo.TryGetProperty("cycle_executions", out var cycles) &&
                    cycles.ValueKind == JsonValueKind.Array)
                {
                    foreach (var cycle in cycles.EnumerateArray())
                    {
                        if (cycle.TryGetProperty("tenure_type", out var tenure) &&
                            string.Equals(tenure.GetString(), "TRIAL", StringComparison.OrdinalIgnoreCase) &&
                            cycle.TryGetProperty("cycles_remaining", out var remaining) &&
                            remaining.TryGetInt32(out var remainingCount) &&
                            remainingCount > 0)
                        {
                            isInActiveTrial = true;
                            break;
                        }
                    }
                }
            }

            var mappedStatus = MapPayPalSubscriptionStatus(ppStatus, isInActiveTrial);

            return ProviderSubscriptionResult.Succeeded(
                providerSubscriptionId: id ?? providerSubscriptionId,
                status: mappedStatus,
                providerPlanId: planId,
                currentPeriodStartUtc: currentPeriodStartUtc,
                currentPeriodEndUtc: nextBillingDateUtc,
                nextBillingDateUtc: nextBillingDateUtc,
                trialEndsAtUtc: isInActiveTrial ? nextBillingDateUtc : null,
                approvalRedirectUrl: approveUrl);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "PayPal GetProviderSubscription failed for {SubscriptionId}.", providerSubscriptionId);
            return ProviderSubscriptionResult.Failed("Unable to retrieve PayPal subscription.");
        }
    }

    private static string AppendQueryParamsIfMissing(string url, params (string Key, string Value)[] pairs)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        var hashIndex = url.IndexOf('#', StringComparison.Ordinal);
        var fragment = hashIndex >= 0 ? url[hashIndex..] : string.Empty;
        var baseAndQuery = hashIndex >= 0 ? url[..hashIndex] : url;
        var qIndex = baseAndQuery.IndexOf('?', StringComparison.Ordinal);
        var existingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (qIndex >= 0 && qIndex + 1 < baseAndQuery.Length)
        {
            foreach (var segment in baseAndQuery[(qIndex + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eqIndex = segment.IndexOf('=', StringComparison.Ordinal);
                var rawKey = eqIndex >= 0 ? segment[..eqIndex] : segment;
                if (!string.IsNullOrWhiteSpace(rawKey))
                {
                    existingKeys.Add(Uri.UnescapeDataString(rawKey));
                }
            }
        }

        var additions = new List<string>();
        foreach (var (key, value) in pairs)
        {
            if (existingKeys.Add(key))
            {
                additions.Add($"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}");
            }
        }

        if (additions.Count == 0)
        {
            return url;
        }

        var separator = qIndex < 0
            ? "?"
            : (baseAndQuery.EndsWith('?') || baseAndQuery.EndsWith('&') ? string.Empty : "&");
        return $"{baseAndQuery}{separator}{string.Join("&", additions)}{fragment}";
    }

    private static string? ExtractApproveLink(JsonElement root)
    {
        if (root.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in links.EnumerateArray())
            {
                if (link.TryGetProperty("rel", out var rel) &&
                    string.Equals(rel.GetString(), "approve", StringComparison.OrdinalIgnoreCase) &&
                    link.TryGetProperty("href", out var href))
                {
                    return href.GetString();
                }
            }
        }

        return null;
    }

    private static Merchello.Core.Subscriptions.Models.SubscriptionStatus MapPayPalSubscriptionStatus(
        string? ppStatus,
        bool isInActiveTrial) =>
        ppStatus?.Trim().ToUpperInvariant() switch
        {
            "APPROVAL_PENDING" or "APPROVED" => Merchello.Core.Subscriptions.Models.SubscriptionStatus.Unpaid,
            "SUSPENDED" => Merchello.Core.Subscriptions.Models.SubscriptionStatus.Paused,
            "CANCELLED" => Merchello.Core.Subscriptions.Models.SubscriptionStatus.Cancelled,
            "EXPIRED" => Merchello.Core.Subscriptions.Models.SubscriptionStatus.Ended,
            "ACTIVE" => isInActiveTrial
                ? Merchello.Core.Subscriptions.Models.SubscriptionStatus.Trialing
                : Merchello.Core.Subscriptions.Models.SubscriptionStatus.Active,
            _ => Merchello.Core.Subscriptions.Models.SubscriptionStatus.Active
        };

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _tokenLock.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}
