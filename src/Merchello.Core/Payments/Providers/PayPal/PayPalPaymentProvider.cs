using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.PayPal.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using PaypalServerSdk.Standard;
using PaypalServerSdk.Standard.Authentication;
using PaypalServerSdk.Standard.Exceptions;
using PaypalServerSdk.Standard.Models;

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
/// PAYMENT.CAPTURE.DENIED, PAYMENT.CAPTURE.REFUNDED
/// </remarks>
public class PayPalPaymentProvider(
    IHttpClientFactory httpClientFactory,
    ICurrencyService? currencyService = null) : PaymentProviderBase, ISubscriptionPaymentProvider
{
    private static readonly HashSet<string> PayPalZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "HUF", "JPY", "TWD", "KRW"
    };

    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly ICurrencyService? _currencyService = currencyService;
    private PaypalServerSdkClient? _client;
    private string? _clientId;
    private string? _webhookId;

    /// <summary>
    /// PayPal JavaScript SDK URL for frontend integration.
    /// Client ID is appended dynamically in the SDK configuration.
    /// </summary>
    private const string PayPalJsSdkBaseUrl = "https://www.paypal.com/sdk/js";

    /// <summary>
    /// URL to the PayPal unified adapter script (handles both standard and express checkout).
    /// </summary>
    private const string PayPalPaymentAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/paypal-unified-adapter.js";

    /// <summary>
    /// SVG icon for Pay Later (clock with currency symbol).
    /// </summary>
    private const string PayLaterIconSvg = """<svg viewBox="0 0 24 24" xmlns="http://www.w3.org/2000/svg"><circle cx="12" cy="12" r="10" fill="#FFD140"/><path d="M12 6v6l4 2" stroke="#003087" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/><path d="M16.5 16.5l2.5 2.5" stroke="#003087" stroke-width="2" stroke-linecap="round"/></svg>""";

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
               - `PAYMENT.CAPTURE.DENIED`
               - `PAYMENT.CAPTURE.REFUNDED`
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
            IconHtml = PayLaterIconSvg,
            Description = "Buy now and pay over time with PayPal Pay Later.",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = false,
            DefaultSortOrder = 15,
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

        _clientId = configuration?.GetValue("clientId");
        var clientSecret = configuration?.GetValue("clientSecret");
        _webhookId = configuration?.GetValue("webhookId");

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

        try
        {
            // Create PayPal order
            var ordersController = _client.OrdersController;

            var brandName = Configuration?.GetValue("brandName");

            // Create the order request with purchase units
            var orderRequest = new OrderRequest()
            {
                Intent = CheckoutPaymentIntent.Capture,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest()
                    {
                        Amount = new AmountWithBreakdown()
                        {
                            CurrencyCode = request.Currency.ToUpperInvariant(),
                            MValue = FormatPayPalAmount(request.Amount, request.Currency)
                        },
                        ReferenceId = request.InvoiceId == Guid.Empty ? "default" : request.InvoiceId.ToString(),
                        CustomId = request.InvoiceId == Guid.Empty ? null : request.InvoiceId.ToString(),
                        Description = request.Description ?? $"Order #{request.InvoiceId}"
                    }
                ],
                PaymentSource = new PaymentSource()
                {
                    Paypal = new PaypalWallet()
                    {
                        ExperienceContext = new PaypalWalletExperienceContext()
                        {
                            BrandName = !string.IsNullOrEmpty(brandName) ? brandName : null,
                            ShippingPreference = PaypalWalletContextShippingPreference.GetFromFile,
                            UserAction = PaypalExperienceUserAction.PayNow,
                            ReturnUrl = request.ReturnUrl,
                            CancelUrl = request.CancelUrl,
                            LandingPage = PaypalExperienceLandingPage.Login
                        }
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

            var createOrderInput = new CreateOrderInput()
            {
                Body = orderRequest,
                Prefer = "return=representation"
            };

            var response = await ordersController.CreateOrderAsync(createOrderInput);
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
                    ["intent"] = "capture",

                    // Payment details
                    ["amount"] = request.Amount,
                    ["invoiceId"] = request.InvoiceId.ToString(),

                    // Funding source (paypal or paylater)
                    ["fundingSource"] = fundingSource,

                    // Enable/disable options based on method
                    ["enableFunding"] = fundingSource == "paylater" ? "paylater" : string.Empty,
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
                errorMessage: ex.Message,
                errorCode: ex.ResponseCode.ToString());
        }
        catch (Exception ex)
        {
            return PaymentSessionResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Builds the PayPal JavaScript SDK URL with appropriate parameters.
    /// </summary>
    private string BuildPayPalJsSdkUrl(string currency, string fundingSource)
    {
        List<string> parameters =
        [
            $"client-id={Uri.EscapeDataString(_clientId!)}",
            $"currency={Uri.EscapeDataString(currency.ToUpperInvariant())}",
            "intent=capture",
            "components=buttons,funding-eligibility"
        ];

        // Add Pay Later specific parameters
        if (fundingSource == "paylater")
        {
            parameters.Add("enable-funding=paylater");
        }

        return $"{PayPalJsSdkBaseUrl}?{string.Join("&", parameters)}";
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

        // The SessionId contains the PayPal Order ID
        var orderId = request.SessionId;
        if (string.IsNullOrEmpty(orderId))
        {
            return PaymentResult.Failed("PayPal order ID is required.");
        }

        try
        {
            var ordersController = _client.OrdersController;

            // Validate order binding (invoice, currency, amount) before capturing funds.
            var existingOrderResponse = await ordersController.GetOrderAsync(new GetOrderInput { Id = orderId });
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
                return PaymentResult.Failed(preCaptureValidationError, "ORDER_MISMATCH");
            }

            // Capture the approved order
            var captureInput = new CaptureOrderInput()
            {
                Id = orderId,
                Prefer = "return=representation"
            };

            var response = await ordersController.CaptureOrderAsync(captureInput);
            var order = response.Data;

            if (order is null)
            {
                return PaymentResult.Failed("Failed to capture PayPal order.");
            }

            // Check if capture was successful
            if (order.Status == OrderStatus.Completed)
            {
                // Extract capture details
                var purchaseUnit = order.PurchaseUnits?.FirstOrDefault();
                var capture = purchaseUnit?.Payments?.Captures?.FirstOrDefault();
                if (capture?.Status is not null && capture.Status != CaptureStatus.Completed)
                {
                    return capture.Status == CaptureStatus.Pending
                        ? PaymentResult.Pending(capture.Id ?? order.Id ?? orderId, request.Amount ?? 0m)
                        : PaymentResult.Failed($"PayPal capture status was {capture.Status}.");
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
                    return PaymentResult.Failed(postCaptureValidationError, "AMOUNT_MISMATCH");
                }

                VaultConfirmResult? vaultDetails = null;
                if (request.SavePaymentMethod)
                {
                    var paypalWallet = order.PaymentSource?.Paypal;
                    var vault = paypalWallet?.Attributes?.Vault;
                    if (!string.IsNullOrEmpty(vault?.Id))
                    {
                        var email = paypalWallet?.EmailAddress
                            ?? vault.Customer?.EmailAddress;

                        vaultDetails = new VaultConfirmResult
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
                }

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

                OrderStatus.Voided => PaymentResult.Failed(
                    "Payment was cancelled."),

                _ => PaymentResult.Failed(
                    $"Unexpected order status: {order.Status}")
            };
        }
        catch (ApiException ex)
        {
            return PaymentResult.Failed(
                errorMessage: ex.Message,
                errorCode: ex.ResponseCode.ToString());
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
                ["intent"] = "capture",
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

        try
        {
            var ordersController = _client.OrdersController;

            // Inspect the order before capture to prevent currency/amount mismatch against the final invoice.
            var existingOrderResponse = await ordersController.GetOrderAsync(new GetOrderInput { Id = request.PaymentToken });
            var existingOrder = existingOrderResponse.Data;
            if (existingOrder is null)
            {
                return ExpressCheckoutResult.Failed("PayPal order not found.");
            }

            var preCaptureError = ValidatePayPalOrderAgainstExpected(
                existingOrder,
                expectedInvoiceId: Guid.Empty, // Express orders may be created before the invoice exists
                expectedAmount: request.Amount,
                expectedCurrency: request.Currency);
            if (preCaptureError != null)
            {
                return ExpressCheckoutResult.Failed(preCaptureError, "AMOUNT_MISMATCH");
            }

            // Capture the approved order
            // The PaymentToken is the PayPal Order ID that was approved
            var captureInput = new CaptureOrderInput()
            {
                Id = request.PaymentToken,
                Prefer = "return=representation"
            };

            var response = await ordersController.CaptureOrderAsync(captureInput);
            var order = response.Data;

            if (order is null)
            {
                return ExpressCheckoutResult.Failed("Failed to capture PayPal order.");
            }

            if (order.Status == OrderStatus.Completed)
            {
                // Extract capture details
                var purchaseUnit = order.PurchaseUnits?.FirstOrDefault();
                var capture = purchaseUnit?.Payments?.Captures?.FirstOrDefault();
                if (capture?.Status is not null && capture.Status != CaptureStatus.Completed)
                {
                    return ExpressCheckoutResult.Failed($"PayPal capture status was {capture.Status}.");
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
                    return ExpressCheckoutResult.Failed(postCaptureError, "AMOUNT_MISMATCH");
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

                _ => ExpressCheckoutResult.Failed(
                    $"Unexpected order status: {order.Status}",
                    errorCode: order.Status?.ToString())
            };
        }
        catch (ApiException ex)
        {
            return ExpressCheckoutResult.Failed(
                error: ex.Message,
                errorCode: ex.ResponseCode.ToString());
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
    public override async Task<PaymentCaptureResult> CapturePaymentAsync(
        string transactionId,
        decimal? amount = null,
        CancellationToken cancellationToken = default)
    {
        if (_client is null)
        {
            return PaymentCaptureResult.Failure("PayPal is not configured.");
        }

        try
        {
            var paymentsController = _client.PaymentsController;

            var captureInput = new CaptureAuthorizedPaymentInput()
            {
                AuthorizationId = transactionId,
                Prefer = "return=representation"
            };

            // Add capture request body if partial amount specified
            if (amount.HasValue)
            {
                // Get the authorization to determine the correct currency
                var authInput = new GetAuthorizedPaymentInput() { AuthorizationId = transactionId };
                var authResponse = await paymentsController.GetAuthorizedPaymentAsync(authInput);
                var authorization = authResponse.Data;

                var captureCurrency = authorization?.Amount?.CurrencyCode ?? "USD";
                captureInput.Body = new CaptureRequest()
                {
                    Amount = new Money()
                    {
                        CurrencyCode = captureCurrency,
                        MValue = FormatPayPalAmount(amount.Value, captureCurrency)
                    },
                    FinalCapture = false
                };
            }

            var response = await paymentsController.CaptureAuthorizedPaymentAsync(captureInput);
            var capture = response.Data;

            if (capture is null)
            {
                return PaymentCaptureResult.Failure("Failed to capture PayPal authorization.");
            }

            var capturedAmount = decimal.TryParse(
                capture.Amount?.MValue,
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var amt)
                ? amt
                : amount ?? 0;

            return PaymentCaptureResult.Successful(
                transactionId: capture.Id ?? transactionId,
                amount: capturedAmount);
        }
        catch (ApiException ex)
        {
            return PaymentCaptureResult.Failure(
                errorMessage: ex.Message,
                errorCode: ex.ResponseCode.ToString());
        }
        catch (Exception ex)
        {
            return PaymentCaptureResult.Failure(ex.Message);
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
            return RefundResult.Failure("PayPal is not configured.");
        }

        try
        {
            var paymentsController = _client.PaymentsController;

            var refundInput = new RefundCapturedPaymentInput()
            {
                CaptureId = request.TransactionId,
                Prefer = "return=representation",
                PaypalRequestId = !string.IsNullOrEmpty(request.IdempotencyKey)
                    ? TruncateRequestId(request.IdempotencyKey)
                    : null
            };

            // Add refund request body if partial amount or reason specified
            if (request.Amount.HasValue || !string.IsNullOrEmpty(request.Reason))
            {
                var refundRequestBody = new PaypalServerSdk.Standard.Models.RefundRequest();

                if (request.Amount.HasValue)
                {
                    // Get the original capture to determine currency
                    var getInput = new GetCapturedPaymentInput() { CaptureId = request.TransactionId };
                    var captureResponse = await paymentsController.GetCapturedPaymentAsync(getInput);
                    var originalCapture = captureResponse.Data;
                    var refundCurrency = originalCapture?.Amount?.CurrencyCode ?? request.CurrencyCode ?? "USD";

                    refundRequestBody.Amount = new Money()
                    {
                        CurrencyCode = refundCurrency,
                        MValue = FormatPayPalAmount(request.Amount.Value, refundCurrency)
                    };
                }

                if (!string.IsNullOrEmpty(request.Reason))
                {
                    refundRequestBody.NoteToPayer = request.Reason;
                }

                refundInput.Body = refundRequestBody;
            }

            var response = await paymentsController.RefundCapturedPaymentAsync(refundInput);
            var refund = response.Data;

            if (refund is null)
            {
                return RefundResult.Failure("Failed to process PayPal refund.");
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
            return RefundResult.Failure(
                errorMessage: ex.Message,
                errorCode: ex.ResponseCode.ToString());
        }
        catch (Exception ex)
        {
            return RefundResult.Failure(ex.Message);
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

        try
        {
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

            // Validate that we have a valid JSON payload
            if (string.IsNullOrEmpty(payload) || !payload.StartsWith("{"))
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
                payload,
                _clientId,
                clientSecret,
                cancellationToken);
        }
        catch
        {
            return false;
        }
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

    /// <summary>
    /// Calls PayPal's verify-webhook-signature API to validate the webhook.
    /// </summary>
    private async Task<bool> VerifyWebhookSignatureAsync(
        string transmissionId,
        string transmissionTime,
        string certUrl,
        string authAlgo,
        string transmissionSig,
        string webhookPayload,
        string clientId,
        string clientSecret,
        CancellationToken cancellationToken)
    {
        using var httpClient = _httpClientFactory.CreateClient("PayPal");

        // Determine base URL based on test mode
        var baseUrl = IsTestMode
            ? "https://api-m.sandbox.paypal.com"
            : "https://api-m.paypal.com";

        // Get OAuth token
        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/oauth2/token");
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
        tokenRequest.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        tokenRequest.Content = new StringContent(
            "grant_type=client_credentials",
            Encoding.UTF8,
            "application/x-www-form-urlencoded");

        using var tokenResponse = await httpClient.SendAsync(tokenRequest, cancellationToken);
        if (!tokenResponse.IsSuccessStatusCode)
        {
            return false;
        }

        var tokenJson = await tokenResponse.Content.ReadAsStringAsync(cancellationToken);
        using var tokenDoc = JsonDocument.Parse(tokenJson);
        var accessToken = tokenDoc.RootElement.GetProperty("access_token").GetString();

        if (string.IsNullOrEmpty(accessToken))
        {
            return false;
        }

        // Build verification request
        using var verifyRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"{baseUrl}/v1/notifications/verify-webhook-signature");

        verifyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        verifyRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        // Parse the webhook payload as a JSON element for the request
        using var webhookEventDoc = JsonDocument.Parse(webhookPayload);
        var webhookEvent = webhookEventDoc.RootElement;

        var verifyPayload = new
        {
            auth_algo = authAlgo,
            cert_url = certUrl,
            transmission_id = transmissionId,
            transmission_sig = transmissionSig,
            transmission_time = transmissionTime,
            webhook_id = _webhookId,
            webhook_event = webhookEvent
        };

        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        verifyRequest.Content = new StringContent(
            JsonSerializer.Serialize(verifyPayload, jsonOptions),
            Encoding.UTF8,
            "application/json");

        using var verifyResponse = await httpClient.SendAsync(verifyRequest, cancellationToken);
        if (!verifyResponse.IsSuccessStatusCode)
        {
            return false;
        }

        var verifyJson = await verifyResponse.Content.ReadAsStringAsync(cancellationToken);
        using var verifyDoc = JsonDocument.Parse(verifyJson);

        // Check verification_status is "SUCCESS"
        if (verifyDoc.RootElement.TryGetProperty("verification_status", out var status))
        {
            return string.Equals(status.GetString(), "SUCCESS", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <inheritdoc />
    public override Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        if (_client is null)
        {
            return Task.FromResult(WebhookProcessingResult.Failure("PayPal is not configured."));
        }

        try
        {
            // Parse the webhook payload
            var webhookEvent = System.Text.Json.JsonSerializer.Deserialize<PayPalWebhookEvent>(
                payload,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            if (webhookEvent is null)
            {
                return Task.FromResult(WebhookProcessingResult.Failure("Could not parse webhook payload."));
            }

            return Task.FromResult(ProcessPayPalEvent(webhookEvent));
        }
        catch (System.Text.Json.JsonException ex)
        {
            return Task.FromResult(WebhookProcessingResult.Failure($"Invalid JSON payload: {ex.Message}"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(WebhookProcessingResult.Failure($"PayPal error: {ex.Message}"));
        }
    }

    /// <summary>
    /// Process a PayPal webhook event.
    /// </summary>
    private WebhookProcessingResult ProcessPayPalEvent(PayPalWebhookEvent webhookEvent)
    {
        return webhookEvent.EventType switch
        {
            "CHECKOUT.ORDER.APPROVED" => HandleOrderApproved(webhookEvent),
            "PAYMENT.CAPTURE.COMPLETED" => HandleCaptureCompleted(webhookEvent),
            "PAYMENT.CAPTURE.DENIED" => HandleCaptureDenied(webhookEvent),
            "PAYMENT.CAPTURE.REFUNDED" => HandleCaptureRefunded(webhookEvent),
            "PAYMENT.SALE.COMPLETED" when !string.IsNullOrWhiteSpace(webhookEvent.Resource?.BillingAgreementId) =>
                HandlePayPalSubscriptionRenewal(webhookEvent),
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
            _ => WebhookProcessingResult.Successful(
                WebhookEventType.Unknown,
                transactionId: webhookEvent.Id ?? "unknown",
                eventId: webhookEvent.Id)
        };
    }

    private static WebhookProcessingResult HandlePayPalSubscriptionRenewal(PayPalWebhookEvent webhookEvent)
    {
        var resource = webhookEvent.Resource;
        var subId = resource?.BillingAgreementId;
        if (string.IsNullOrWhiteSpace(subId))
        {
            return WebhookProcessingResult.Successful(WebhookEventType.Unknown, transactionId: webhookEvent.Id ?? "unknown", eventId: webhookEvent.Id);
        }

        decimal? amount = null;
        if (!string.IsNullOrWhiteSpace(resource?.Amount?.Value) &&
            decimal.TryParse(resource.Amount.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedAmt))
        {
            amount = parsedAmt;
        }

        var saleId = resource?.Id ?? webhookEvent.Id ?? $"pp_{Guid.NewGuid():N}";
        var subData = new Merchello.Core.Subscriptions.Models.SubscriptionWebhookData
        {
            ProviderSubscriptionId = subId,
            ProviderInvoiceId = saleId,
            Amount = amount,
            CurrencyCode = resource?.Amount?.CurrencyCode?.ToUpperInvariant()
        };

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.SubscriptionRenewed,
            transactionId: saleId,
            subscriptionData: subData,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: resource?.Amount?.CurrencyCode);
    }

    private static WebhookProcessingResult HandlePayPalSubscriptionLifecycle(PayPalWebhookEvent webhookEvent, WebhookEventType eventType)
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

        var subData = new Merchello.Core.Subscriptions.Models.SubscriptionWebhookData
        {
            ProviderSubscriptionId = subId,
            ProviderPlanId = resource?.PlanId,
            Quantity = qty
        };

        return WebhookProcessingResult.Successful(
            eventType: eventType,
            transactionId: subId,
            subscriptionData: subData,
            eventId: webhookEvent.Id);
    }

    private WebhookProcessingResult HandleOrderApproved(PayPalWebhookEvent webhookEvent)
    {
        var orderId = webhookEvent.Resource?.Id;

        // Try to extract invoice ID from custom_id or reference_id
        Guid? invoiceId = null;
        var unit = webhookEvent.Resource?.PurchaseUnits?.FirstOrDefault();
        var invoiceIdCandidate = unit?.CustomId ?? unit?.ReferenceId;
        if (!string.IsNullOrEmpty(invoiceIdCandidate) && Guid.TryParse(invoiceIdCandidate, out var parsedId))
        {
            invoiceId = parsedId;
        }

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
        var captureId = webhookEvent.Resource?.Id;
        var amountValue = webhookEvent.Resource?.Amount?.Value;

        decimal? amount = null;
        if (!string.IsNullOrEmpty(amountValue) &&
            decimal.TryParse(amountValue, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedAmount))
        {
            amount = parsedAmount;
        }

        // Try to extract invoice ID from custom_id
        Guid? invoiceId = null;
        var customId = webhookEvent.Resource?.CustomId;
        if (!string.IsNullOrEmpty(customId) && Guid.TryParse(customId, out var parsedId))
        {
            invoiceId = parsedId;
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentCompleted,
            transactionId: captureId ?? webhookEvent.Id ?? "unknown",
            invoiceId: invoiceId,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: webhookEvent.Resource?.Amount?.CurrencyCode);
    }

    private WebhookProcessingResult HandleCaptureDenied(PayPalWebhookEvent webhookEvent)
    {
        var captureId = webhookEvent.Resource?.Id;

        Guid? invoiceId = null;
        var customId = webhookEvent.Resource?.CustomId;
        if (!string.IsNullOrEmpty(customId) && Guid.TryParse(customId, out var parsedId))
        {
            invoiceId = parsedId;
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentFailed,
            transactionId: captureId ?? webhookEvent.Id ?? "unknown",
            invoiceId: invoiceId,
            eventId: webhookEvent.Id);
    }

    private WebhookProcessingResult HandleCaptureRefunded(PayPalWebhookEvent webhookEvent)
    {
        var refundId = webhookEvent.Resource?.Id;
        var amountValue = webhookEvent.Resource?.Amount?.Value;

        Guid? invoiceId = null;
        var customId = webhookEvent.Resource?.CustomId;
        if (!string.IsNullOrEmpty(customId) && Guid.TryParse(customId, out var parsedId))
        {
            invoiceId = parsedId;
        }

        // PayPal refund resources include a HATEOAS link with rel="up" pointing to /v2/payments/captures/{captureId}
        string? originalCaptureId = null;
        var upHref = webhookEvent.Resource?.Links?
            .FirstOrDefault(l => string.Equals(l.Rel, "up", StringComparison.OrdinalIgnoreCase))
            ?.Href;
        if (!string.IsNullOrWhiteSpace(upHref) && Uri.TryCreate(upHref, UriKind.Absolute, out var upUri))
        {
            var segments = upUri.AbsolutePath.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 0)
            {
                originalCaptureId = segments[^1];
            }
        }

        decimal? amount = null;
        if (!string.IsNullOrEmpty(amountValue) &&
            decimal.TryParse(amountValue, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedAmount))
        {
            amount = parsedAmount;
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.RefundCompleted,
            transactionId: refundId ?? webhookEvent.Id ?? "unknown",
            invoiceId: invoiceId,
            amount: amount,
            eventId: webhookEvent.Id,
            currencyCode: webhookEvent.Resource?.Amount?.CurrencyCode,
            originalTransactionId: originalCaptureId);
    }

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
            "PAYMENT.CAPTURE.REFUNDED" => GenerateCaptureRefundedPayload(transactionId, amount, currency, timestamp),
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
        var orderId = $"ORDER-{Guid.NewGuid():N}".ToUpperInvariant()[..20];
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
                    "id": "{{orderId}}",
                    "status": "APPROVED",
                    "intent": "CAPTURE",
                    "purchase_units": [
                        {
                            "reference_id": "{{invoiceId}}",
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

    private string GenerateCaptureRefundedPayload(string transactionId, string amount, string currency, string timestamp)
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
                    "amount": {
                        "currency_code": "{{currency}}",
                        "value": "{{amount}}"
                    },
                    "note_to_payer": "Refund processed",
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
            using var httpClient = _httpClientFactory.CreateClient("PayPal");
            var baseUrl = IsTestMode
                ? "https://api-m.sandbox.paypal.com"
                : "https://api-m.paypal.com";

            // Get OAuth access token
            var accessToken = await GetAccessTokenAsync(httpClient, baseUrl, _clientId, clientSecret, cancellationToken);
            if (string.IsNullOrEmpty(accessToken))
            {
                return PaymentLinkResult.Failed("Failed to authenticate with PayPal.");
            }

            // Build the invoice request
            var brandName = Configuration?.GetValue("brandName");
            var invoicePayload = BuildInvoicePayload(request, brandName);

            // Create the invoice (draft)
            using var createRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v2/invoicing/invoices");
            createRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            createRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            createRequest.Content = new StringContent(invoicePayload, Encoding.UTF8, "application/json");

            using var createResponse = await httpClient.SendAsync(createRequest, cancellationToken);
            var createResponseContent = await createResponse.Content.ReadAsStringAsync(cancellationToken);

            if (!createResponse.IsSuccessStatusCode)
            {
                return PaymentLinkResult.Failed(
                    $"Failed to create PayPal invoice: {createResponseContent}",
                    createResponse.StatusCode.ToString());
            }

            using var createDoc = JsonDocument.Parse(createResponseContent);
            var invoiceId = createDoc.RootElement.GetProperty("id").GetString();

            if (string.IsNullOrEmpty(invoiceId))
            {
                return PaymentLinkResult.Failed("PayPal returned an invoice without an ID.");
            }

            // Send the invoice to generate the payment link (without sending email to customer)
            var escapedInvoiceId = Uri.EscapeDataString(invoiceId);
            using var sendRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"{baseUrl}/v2/invoicing/invoices/{escapedInvoiceId}/send");
            sendRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            sendRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            sendRequest.Content = new StringContent(
                """{"send_to_recipient": false, "send_to_invoicer": false}""",
                Encoding.UTF8,
                "application/json");

            using var sendResponse = await httpClient.SendAsync(sendRequest, cancellationToken);

            if (!sendResponse.IsSuccessStatusCode)
            {
                var sendError = await sendResponse.Content.ReadAsStringAsync(cancellationToken);
                return PaymentLinkResult.Failed(
                    $"Failed to send PayPal invoice: {sendError}",
                    sendResponse.StatusCode.ToString());
            }

            // Get the invoice details to extract the payer-view link
            using var getRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v2/invoicing/invoices/{escapedInvoiceId}");
            getRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            getRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var getResponse = await httpClient.SendAsync(getRequest, cancellationToken);
            var getResponseContent = await getResponse.Content.ReadAsStringAsync(cancellationToken);

            if (!getResponse.IsSuccessStatusCode)
            {
                return PaymentLinkResult.Failed(
                    $"Failed to retrieve PayPal invoice: {getResponseContent}",
                    getResponse.StatusCode.ToString());
            }

            using var getDoc = JsonDocument.Parse(getResponseContent);

            // Extract the payer-view link from HATEOAS links
            string? payerViewUrl = null;
            if (getDoc.RootElement.TryGetProperty("links", out var links))
            {
                foreach (var link in links.EnumerateArray())
                {
                    if (link.TryGetProperty("rel", out var rel) &&
                        rel.GetString() == "payer-view" &&
                        link.TryGetProperty("href", out var href))
                    {
                        payerViewUrl = href.GetString();
                        break;
                    }
                }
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

    /// <inheritdoc />
    /// <remarks>
    /// Cancels a PayPal invoice to deactivate the payment link.
    /// </remarks>
    public override async Task<bool> DeactivatePaymentLinkAsync(
        string providerLinkId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(_clientId))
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
            using var httpClient = _httpClientFactory.CreateClient("PayPal");
            var baseUrl = IsTestMode
                ? "https://api-m.sandbox.paypal.com"
                : "https://api-m.paypal.com";

            // Get OAuth access token
            var accessToken = await GetAccessTokenAsync(httpClient, baseUrl, _clientId, clientSecret, cancellationToken);
            if (string.IsNullOrEmpty(accessToken))
            {
                return false;
            }

            // Cancel the invoice
            using var cancelRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"{baseUrl}/v2/invoicing/invoices/{Uri.EscapeDataString(providerLinkId)}/cancel");
            cancelRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            cancelRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            cancelRequest.Content = new StringContent(
                """{"send_to_recipient": false, "send_to_invoicer": false}""",
                Encoding.UTF8,
                "application/json");

            using var cancelResponse = await httpClient.SendAsync(cancelRequest, cancellationToken);

            return cancelResponse.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Gets an OAuth access token from PayPal.
    /// </summary>
    private async Task<string?> GetAccessTokenAsync(
        HttpClient httpClient,
        string baseUrl,
        string clientId,
        string clientSecret,
        CancellationToken cancellationToken)
    {
        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/oauth2/token");
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
        tokenRequest.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        tokenRequest.Content = new StringContent(
            "grant_type=client_credentials",
            Encoding.UTF8,
            "application/x-www-form-urlencoded");

        using var tokenResponse = await httpClient.SendAsync(tokenRequest, cancellationToken);
        if (!tokenResponse.IsSuccessStatusCode)
        {
            return null;
        }

        var tokenJson = await tokenResponse.Content.ReadAsStringAsync(cancellationToken);
        using var tokenDoc = JsonDocument.Parse(tokenJson);
        return tokenDoc.RootElement.TryGetProperty("access_token", out var accessToken)
            ? accessToken.GetString()
            : null;
    }

    /// <summary>
    /// Builds the PayPal invoice payload from the payment link request.
    /// </summary>
    private string BuildInvoicePayload(PaymentLinkRequest request, string? brandName)
    {
        List<object> items = [];

        // Use line items if provided, otherwise create a single item
        if (request.LineItems is { Count: > 0 })
        {
            foreach (var lineItem in request.LineItems)
            {
                items.Add(new
                {
                    name = lineItem.Name,
                    description = lineItem.Description,
                    quantity = lineItem.Quantity.ToString(CultureInfo.InvariantCulture),
                    unit_amount = new
                    {
                        currency_code = request.Currency.ToUpperInvariant(),
                        value = FormatPayPalAmount(lineItem.Amount, request.Currency)
                    }
                });
            }
        }
        else
        {
            // Single item for the total amount
            items.Add(new
            {
                name = request.Description ?? "Invoice Payment",
                quantity = "1",
                unit_amount = new
                {
                    currency_code = request.Currency.ToUpperInvariant(),
                    value = FormatPayPalAmount(request.Amount, request.Currency)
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
                currency_code = request.Currency.ToUpperInvariant(),
                note = request.Description,
                memo = invoiceMemo
            },
            invoicer = !string.IsNullOrEmpty(brandName)
                ? new { business_name = brandName }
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
            using var httpClient = _httpClientFactory.CreateClient("PayPal");
            var baseUrl = IsTestMode
                ? "https://api-m.sandbox.paypal.com"
                : "https://api-m.paypal.com";

            // Get OAuth access token
            var accessToken = await GetAccessTokenAsync(httpClient, baseUrl, _clientId, clientSecret, cancellationToken);
            if (string.IsNullOrEmpty(accessToken))
            {
                return VaultSetupResult.Failed("Failed to authenticate with PayPal.");
            }

            // Create a setup token for vaulting
            var setupPayload = JsonSerializer.Serialize(new
            {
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

            using var createRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v3/vault/setup-tokens");
            createRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            createRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            createRequest.Content = new StringContent(setupPayload, Encoding.UTF8, "application/json");

            using var createResponse = await httpClient.SendAsync(createRequest, cancellationToken);
            var createResponseContent = await createResponse.Content.ReadAsStringAsync(cancellationToken);

            if (!createResponse.IsSuccessStatusCode)
            {
                return VaultSetupResult.Failed($"Failed to create PayPal vault setup token: {createResponseContent}");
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
        if (string.IsNullOrWhiteSpace(request.SetupSessionId))
        {
            return VaultConfirmResult.Failed("SetupSessionId is required.");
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
            using var httpClient = _httpClientFactory.CreateClient("PayPal");
            var baseUrl = IsTestMode
                ? "https://api-m.sandbox.paypal.com"
                : "https://api-m.paypal.com";

            // Get OAuth access token
            var accessToken = await GetAccessTokenAsync(httpClient, baseUrl, _clientId, clientSecret, cancellationToken);
            if (string.IsNullOrEmpty(accessToken))
            {
                return VaultConfirmResult.Failed("Failed to authenticate with PayPal.");
            }

            // Create a payment token from the setup token
            var tokenPayload = JsonSerializer.Serialize(new
            {
                payment_source = new
                {
                    token = new
                    {
                        id = request.SetupSessionId,
                        type = "SETUP_TOKEN"
                    }
                }
            });

            using var createRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v3/vault/payment-tokens");
            createRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            createRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            createRequest.Content = new StringContent(tokenPayload, Encoding.UTF8, "application/json");

            using var createResponse = await httpClient.SendAsync(createRequest, cancellationToken);
            var createResponseContent = await createResponse.Content.ReadAsStringAsync(cancellationToken);

            if (!createResponse.IsSuccessStatusCode)
            {
                return VaultConfirmResult.Failed($"Failed to create PayPal payment token: {createResponseContent}");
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

    /// <inheritdoc />
    /// <remarks>
    /// Charges a vaulted PayPal account using the payment token.
    /// Creates an order with vault payment source and auto-captures.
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

        try
        {
            using var httpClient = _httpClientFactory.CreateClient("PayPal");
            var baseUrl = IsTestMode
                ? "https://api-m.sandbox.paypal.com"
                : "https://api-m.paypal.com";

            // Get OAuth access token
            var accessToken = await GetAccessTokenAsync(httpClient, baseUrl, _clientId, clientSecret, cancellationToken);
            if (string.IsNullOrEmpty(accessToken))
            {
                return PaymentResult.Failed("Failed to authenticate with PayPal.");
            }

            // Create order with vault token
            var orderPayload = JsonSerializer.Serialize(new
            {
                intent = "CAPTURE",
                purchase_units = new[]
                {
                    new
                    {
                        reference_id = request.InvoiceId.ToString(),
                        custom_id = request.InvoiceId.ToString(),
                        description = request.Description,
                        amount = new
                        {
                            currency_code = request.CurrencyCode.ToUpperInvariant(),
                            value = FormatPayPalAmount(request.Amount, request.CurrencyCode)
                        }
                    }
                },
                payment_source = new
                {
                    token = new
                    {
                        id = request.ProviderMethodId,
                        type = "PAYMENT_METHOD_TOKEN"
                    }
                }
            });

            using var orderRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v2/checkout/orders");
            orderRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            orderRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrEmpty(request.IdempotencyKey))
            {
                orderRequest.Headers.TryAddWithoutValidation("PayPal-Request-Id", TruncateRequestId(request.IdempotencyKey));
            }
            orderRequest.Content = new StringContent(orderPayload, Encoding.UTF8, "application/json");

            using var orderResponse = await httpClient.SendAsync(orderRequest, cancellationToken);
            var orderResponseContent = await orderResponse.Content.ReadAsStringAsync(cancellationToken);

            if (!orderResponse.IsSuccessStatusCode)
            {
                return PaymentResult.Failed($"PayPal order creation failed: {orderResponseContent}");
            }

            using var orderDoc = JsonDocument.Parse(orderResponseContent);
            var orderId = orderDoc.RootElement.GetProperty("id").GetString();
            var orderStatus = orderDoc.RootElement.GetProperty("status").GetString();

            // If order is already completed (auto-captured), verify capture status, currency, and amount
            if (orderStatus == "COMPLETED")
            {
                return BuildVaultedCapturePaymentResult(orderDoc.RootElement, orderId!, request.Amount, request.CurrencyCode);
            }

            // If order is approved, capture it
            if (orderStatus == "APPROVED")
            {
                using var captureRequest = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"{baseUrl}/v2/checkout/orders/{Uri.EscapeDataString(orderId!)}/capture");
                captureRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                captureRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (!string.IsNullOrEmpty(request.IdempotencyKey))
                {
                    captureRequest.Headers.TryAddWithoutValidation(
                        "PayPal-Request-Id",
                        TruncateRequestId($"{request.IdempotencyKey}-capture"));
                }
                captureRequest.Content = new StringContent("{}", Encoding.UTF8, "application/json");

                using var captureResponse = await httpClient.SendAsync(captureRequest, cancellationToken);
                var captureResponseContent = await captureResponse.Content.ReadAsStringAsync(cancellationToken);

                if (!captureResponse.IsSuccessStatusCode)
                {
                    return PaymentResult.Failed($"PayPal capture failed: {captureResponseContent}");
                }

                using var captureDoc = JsonDocument.Parse(captureResponseContent);
                return BuildVaultedCapturePaymentResult(captureDoc.RootElement, orderId!, request.Amount, request.CurrencyCode);
            }

            return PaymentResult.Failed($"Unexpected order status: {orderStatus}");
        }
        catch (Exception ex)
        {
            return PaymentResult.Failed($"PayPal error: {ex.Message}");
        }
    }

    /// <summary>
    /// Extracts the capture ID from a PayPal order response.
    /// </summary>
    private static string? ExtractCaptureId(JsonElement orderElement)
    {
        if (orderElement.TryGetProperty("purchase_units", out var purchaseUnits))
        {
            foreach (var unit in purchaseUnits.EnumerateArray())
            {
                if (unit.TryGetProperty("payments", out var payments) &&
                    payments.TryGetProperty("captures", out var captures))
                {
                    foreach (var capture in captures.EnumerateArray())
                    {
                        if (capture.TryGetProperty("id", out var captureId))
                        {
                            return captureId.GetString();
                        }
                    }
                }
            }
        }
        return null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Deletes a vaulted PayPal payment token.
    /// See: https://developer.paypal.com/docs/api/payment-tokens/v3/#payment-tokens_delete
    /// </remarks>
    public override async Task<bool> DeleteVaultedMethodAsync(
        string providerMethodId,
        string? providerCustomerId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(_clientId))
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
            using var httpClient = _httpClientFactory.CreateClient("PayPal");
            var baseUrl = IsTestMode
                ? "https://api-m.sandbox.paypal.com"
                : "https://api-m.paypal.com";

            // Get OAuth access token
            var accessToken = await GetAccessTokenAsync(httpClient, baseUrl, _clientId, clientSecret, cancellationToken);
            if (string.IsNullOrEmpty(accessToken))
            {
                return false;
            }

            // Delete the payment token
            using var deleteRequest = new HttpRequestMessage(
                HttpMethod.Delete,
                $"{baseUrl}/v3/vault/payment-tokens/{Uri.EscapeDataString(providerMethodId)}");
            deleteRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var deleteResponse = await httpClient.SendAsync(deleteRequest, cancellationToken);

            return deleteResponse.IsSuccessStatusCode;
        }
        catch
        {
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

    private PaymentResult BuildVaultedCapturePaymentResult(
        JsonElement orderElement,
        string fallbackOrderId,
        decimal expectedAmount,
        string expectedCurrency)
    {
        JsonElement? captureEl = null;
        if (orderElement.TryGetProperty("purchase_units", out var purchaseUnits) &&
            purchaseUnits.ValueKind == JsonValueKind.Array &&
            purchaseUnits.GetArrayLength() > 0)
        {
            var firstUnit = purchaseUnits[0];
            if (firstUnit.TryGetProperty("payments", out var payments) &&
                payments.TryGetProperty("captures", out var captures) &&
                captures.ValueKind == JsonValueKind.Array &&
                captures.GetArrayLength() > 0)
            {
                captureEl = captures[0];
            }
        }

        var captureId = captureEl.HasValue && captureEl.Value.TryGetProperty("id", out var idProp)
            ? idProp.GetString()
            : null;
        var transactionId = captureId ?? fallbackOrderId;

        if (captureEl.HasValue && captureEl.Value.TryGetProperty("status", out var statusProp))
        {
            var captureStatus = statusProp.GetString();
            if (string.Equals(captureStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
            {
                return PaymentResult.Pending(transactionId, expectedAmount);
            }

            if (!string.IsNullOrWhiteSpace(captureStatus) &&
                !string.Equals(captureStatus, "COMPLETED", StringComparison.OrdinalIgnoreCase))
            {
                return PaymentResult.Failed($"PayPal vaulted capture status was {captureStatus}.", captureStatus);
            }
        }

        var actualAmount = expectedAmount;
        string? actualCurrency = null;
        if (captureEl.HasValue && captureEl.Value.TryGetProperty("amount", out var amountObj))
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
            return PaymentResult.Failed(validationError, "AMOUNT_MISMATCH");
        }

        string? settlementCurrency = null;
        decimal? settlementAmount = null;
        decimal? settlementRate = null;
        if (captureEl.HasValue && captureEl.Value.TryGetProperty("seller_receivable_breakdown", out var breakdown))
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
            Status = PaymentResultStatus.Completed,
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

    private string? ValidatePayPalCapturedAmountAndCurrency(
        decimal actualAmount,
        string? actualCurrency,
        decimal? expectedAmount,
        string? expectedCurrency)
    {
        if (!string.IsNullOrWhiteSpace(expectedCurrency) &&
            !string.IsNullOrWhiteSpace(actualCurrency) &&
            !string.Equals(actualCurrency, expectedCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return $"PayPal currency mismatch: expected {expectedCurrency.ToUpperInvariant()}, got {actualCurrency.ToUpperInvariant()}.";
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
        SupportsCancelAtPeriodEnd = false
    };

    public async Task<ProviderSubscriptionResult> CreateSubscriptionAsync(
        CreateProviderSubscriptionRequest request,
        CancellationToken ct = default)
    {
        var (httpClient, baseUrl, token, err) = await CreateAuthorizedPayPalSubscriptionClientAsync(ct);
        if (err != null || httpClient == null || token == null)
        {
            return ProviderSubscriptionResult.Failed(err ?? "PayPal is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.ProviderPlanId))
        {
            return ProviderSubscriptionResult.Failed("PayPal PlanId (ProductRoot.ExtendedData['PayPal:PlanId']) is required to create a PayPal subscription.");
        }

        try
        {
            var payloadObj = new Dictionary<string, object?>
            {
                ["plan_id"] = request.ProviderPlanId,
                ["quantity"] = Math.Max(1, request.Quantity).ToString(CultureInfo.InvariantCulture),
                ["subscriber"] = new { email_address = request.CustomerEmail },
                ["custom_id"] = request.CustomerId.ToString(),
                ["application_context"] = new
                {
                    return_url = request.ReturnUrl ?? "https://localhost/checkout/return",
                    cancel_url = request.CancelUrl ?? "https://localhost/checkout/cancel"
                }
            };
            if (request.FirstBillingDateUtc.HasValue &&
                request.FirstBillingDateUtc.Value > DateTime.UtcNow.AddMinutes(5))
            {
                payloadObj["start_time"] = request.FirstBillingDateUtc.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            }

            var payload = JsonSerializer.Serialize(payloadObj);

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/billing/subscriptions");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await httpClient.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return ProviderSubscriptionResult.Failed($"PayPal subscription creation failed ({(int)resp.StatusCode}): {body}");
            }

            using var doc = JsonDocument.Parse(body);
            var id = doc.RootElement.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var ppStatus = doc.RootElement.TryGetProperty("status", out var stProp) ? stProp.GetString() : null;
            string? approveUrl = null;
            if (doc.RootElement.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
            {
                foreach (var l in links.EnumerateArray())
                {
                    if (l.TryGetProperty("rel", out var rel) && string.Equals(rel.GetString(), "approve", StringComparison.OrdinalIgnoreCase) &&
                        l.TryGetProperty("href", out var href))
                    {
                        approveUrl = href.GetString();
                        break;
                    }
                }
            }

            // Do not report Active while awaiting buyer approval on PayPal hosted page
            var mappedStatus = string.Equals(ppStatus, "APPROVAL_PENDING", StringComparison.OrdinalIgnoreCase) ||
                               (!string.Equals(ppStatus, "ACTIVE", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(approveUrl))
                ? Merchello.Core.Subscriptions.Models.SubscriptionStatus.Unpaid
                : Merchello.Core.Subscriptions.Models.SubscriptionStatus.Active;

            return ProviderSubscriptionResult.Succeeded(
                providerSubscriptionId: id ?? $"I-{Guid.NewGuid():N}",
                status: mappedStatus,
                providerPlanId: request.ProviderPlanId,
                approvalRedirectUrl: approveUrl);
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    public async Task<ProviderSubscriptionResult> CancelSubscriptionAsync(
        string providerSubscriptionId,
        bool cancelAtPeriodEnd = true,
        string? reason = null,
        CancellationToken ct = default)
    {
        var (httpClient, baseUrl, token, err) = await CreateAuthorizedPayPalSubscriptionClientAsync(ct);
        if (err != null || httpClient == null || token == null) return ProviderSubscriptionResult.Failed(err ?? "PayPal is not configured.");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/billing/subscriptions/{Uri.EscapeDataString(providerSubscriptionId)}/cancel");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(JsonSerializer.Serialize(new { reason = reason ?? "Cancelled by merchant or customer" }), Encoding.UTF8, "application/json");
            using var resp = await httpClient.SendAsync(req, ct);
            return resp.IsSuccessStatusCode
                ? ProviderSubscriptionResult.Succeeded(providerSubscriptionId, Merchello.Core.Subscriptions.Models.SubscriptionStatus.Cancelled)
                : ProviderSubscriptionResult.Failed($"PayPal cancel failed ({(int)resp.StatusCode}).");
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
        var (httpClient, baseUrl, token, err) = await CreateAuthorizedPayPalSubscriptionClientAsync(ct);
        if (err != null || httpClient == null || token == null) return ProviderSubscriptionResult.Failed(err ?? "PayPal is not configured.");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/billing/subscriptions/{Uri.EscapeDataString(providerSubscriptionId)}/suspend");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(JsonSerializer.Serialize(new { reason = "Paused" }), Encoding.UTF8, "application/json");
            using var resp = await httpClient.SendAsync(req, ct);
            return resp.IsSuccessStatusCode
                ? ProviderSubscriptionResult.Succeeded(providerSubscriptionId, Merchello.Core.Subscriptions.Models.SubscriptionStatus.Paused)
                : ProviderSubscriptionResult.Failed($"PayPal suspend failed ({(int)resp.StatusCode}).");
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
        var (httpClient, baseUrl, token, err) = await CreateAuthorizedPayPalSubscriptionClientAsync(ct);
        if (err != null || httpClient == null || token == null) return ProviderSubscriptionResult.Failed(err ?? "PayPal is not configured.");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/billing/subscriptions/{Uri.EscapeDataString(providerSubscriptionId)}/activate");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(JsonSerializer.Serialize(new { reason = "Resumed" }), Encoding.UTF8, "application/json");
            using var resp = await httpClient.SendAsync(req, ct);
            return resp.IsSuccessStatusCode
                ? ProviderSubscriptionResult.Succeeded(providerSubscriptionId, Merchello.Core.Subscriptions.Models.SubscriptionStatus.Active)
                : ProviderSubscriptionResult.Failed($"PayPal activate failed ({(int)resp.StatusCode}).");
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
        var (httpClient, baseUrl, token, err) = await CreateAuthorizedPayPalSubscriptionClientAsync(ct);
        if (err != null || httpClient == null || token == null) return ProviderSubscriptionResult.Failed(err ?? "PayPal is not configured.");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/billing/subscriptions/{Uri.EscapeDataString(providerSubscriptionId)}/revise");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(JsonSerializer.Serialize(new { quantity = Math.Max(1, quantity).ToString(CultureInfo.InvariantCulture) }), Encoding.UTF8, "application/json");
            using var resp = await httpClient.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return ProviderSubscriptionResult.Failed($"PayPal revise failed ({(int)resp.StatusCode}).");
            }

            string? approveUrl = null;
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
                {
                    foreach (var l in links.EnumerateArray())
                    {
                        if (l.TryGetProperty("rel", out var rel) && string.Equals(rel.GetString(), "approve", StringComparison.OrdinalIgnoreCase) &&
                            l.TryGetProperty("href", out var href))
                        {
                            approveUrl = href.GetString();
                            break;
                        }
                    }
                }
            }

            return ProviderSubscriptionResult.Succeeded(
                providerSubscriptionId,
                Merchello.Core.Subscriptions.Models.SubscriptionStatus.Active,
                approvalRedirectUrl: approveUrl);
        }
        catch (Exception ex)
        {
            return ProviderSubscriptionResult.Failed(ex.Message);
        }
    }

    private async Task<(HttpClient? Client, string BaseUrl, string? Token, string? Error)> CreateAuthorizedPayPalSubscriptionClientAsync(CancellationToken ct)
    {
        var clientId = _clientId ?? Configuration?.GetValue("clientId");
        var clientSecret = Configuration?.GetValue("clientSecret");
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            return (null, string.Empty, null, "PayPal credentials are not configured.");
        }

        var baseUrl = Configuration?.IsTestMode == true
            ? "https://api-m.sandbox.paypal.com"
            : "https://api-m.paypal.com";
        var httpClient = _httpClientFactory.CreateClient("PayPal");
        var token = await GetAccessTokenAsync(httpClient, baseUrl, clientId, clientSecret, ct);
        return string.IsNullOrWhiteSpace(token)
            ? (null, baseUrl, null, "Failed to authenticate with PayPal OAuth.")
            : (httpClient, baseUrl, token, null);
    }
}
