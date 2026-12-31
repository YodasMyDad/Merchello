using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.ShopPay.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Providers.ShopPay;

/// <summary>
/// Shop Pay payment provider using Shopify Commerce Components — Shop Pay Wallet / Payment Request API (2026-10).
/// Supports widget-based checkout, refunds via Shopify Admin GraphQL API, and HMAC-verified webhooks.
/// </summary>
public partial class ShopPayPaymentProvider(
    ILogger<ShopPayPaymentProvider> logger,
    ICurrencyService? currencyService = null,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase
{
    private const string ProviderAlias = "shoppay";
    private const string MethodAlias = "shoppay";
    private const string MethodTypeShopPay = "shop-pay";
    private const string DefaultApiVersion = "2026-10";
    private const string InvalidResponseCode = "INVALID_RESPONSE";
    private const string ShopPayJsSdkUrl = "https://cdn.shopify.com/shopifycloud/shop-js/shop-pay-payment-request.js";
    private const string ShopPayAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/shoppay-payment-adapter.js";

    [GeneratedRegex(@"^\d{4}-(01|04|07|10)$", RegexOptions.CultureInvariant)]
    private static partial Regex ShopifyApiVersionRegex();

    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$", RegexOptions.CultureInvariant)]
    private static partial Regex LocaleRegex();

    private const string SessionCreateMutation = """
        mutation ShopPayPaymentRequestSessionCreate($sourceIdentifier: String!) {
          shopPayPaymentRequestSessionCreate(sourceIdentifier: $sourceIdentifier) {
            shopPayPaymentRequestSession {
              token
              sourceIdentifier
              checkoutUrl
            }
            userErrors {
              field
              message
              code
            }
          }
        }
        """;

    private const string SessionSubmitMutation = """
        mutation ShopPayPaymentRequestSessionSubmit($token: String!, $paymentRequest: ShopPayPaymentRequestInput!, $idempotencyKey: String!) {
          shopPayPaymentRequestSessionSubmit(token: $token, paymentRequest: $paymentRequest, idempotencyKey: $idempotencyKey) {
            paymentRequestReceipt {
              token
              processingStatusType
            }
            userErrors {
              field
              message
              code
            }
          }
        }
        """;

    private const string ReceiptLookupQuery = """
        query GetShopPayPaymentRequestReceipt($token: String!) {
          shopPayPaymentRequestReceipt(token: $token) {
            token
            order {
              id
              currencyCode
              transactions(first: 10) {
                id
                kind
                status
                gateway
                amountSet {
                  presentmentMoney {
                    amount
                    currencyCode
                  }
                  shopMoney {
                    amount
                    currencyCode
                  }
                }
              }
            }
          }
        }
        """;

    private const string OrderRefundLookupQuery = """
        query GetShopPayOrderForRefund($id: ID!) {
          order(id: $id) {
            id
            currencyCode
            transactions(first: 10) {
              id
              kind
              status
              gateway
              amountSet {
                presentmentMoney {
                  amount
                  currencyCode
                }
                shopMoney {
                  amount
                  currencyCode
                }
              }
            }
          }
        }
        """;

    private const string OrderSearchForRefundQuery = """
        query FindShopPayOrderForRefund($query: String!) {
          orders(first: 1, query: $query) {
            nodes {
              id
              currencyCode
              transactions(first: 10) {
                id
                kind
                status
                gateway
                amountSet {
                  presentmentMoney {
                    amount
                    currencyCode
                  }
                  shopMoney {
                    amount
                    currencyCode
                  }
                }
              }
            }
          }
        }
        """;

    private const string NoAnswerMessage = "Shopify did not say which order this is about.";

    private const string AccessRefusedMessage =
        "Shopify refuses the Admin API access token, so refunds and disputes made in Shopify are not recorded. Enter a token with the read_orders and write_orders permissions in the Shop Pay settings.";

    private const string OrderReconciliationQuery = """
        query GetShopPayOrderForReconciliation($id: ID!) {
          order(id: $id) {
            id
            sourceIdentifier
            customAttributes {
              key
              value
            }
            transactions(first: 10) {
              id
              kind
              status
              paymentId
            }
          }
        }
        """;

    private const string RefundCreateMutation = """
        mutation ShopPayRefundCreate($input: RefundInput!, $idempotencyKey: String!) {
          refundCreate(input: $input) @idempotent(key: $idempotencyKey) {
            refund {
              id
              transactions(first: 10) {
                nodes {
                  status
                }
              }
              totalRefundedSet {
                presentmentMoney {
                  amount
                  currencyCode
                }
                shopMoney {
                  amount
                  currencyCode
                }
              }
            }
            userErrors {
              field
              message
            }
          }
        }
        """;

    private static readonly TimeSpan OrderLookupTimeout = TimeSpan.FromSeconds(5);

    private static readonly Lazy<HttpClient> FallbackHttpClient = new(() => new HttpClient(UrlSecurityValidator.CreateSafeSocketsHttpHandler())
    {
        Timeout = TimeSpan.FromSeconds(30)
    });

    private sealed record ShopPayConfig(
        string? ShopDomain,
        long? ShopId,
        string? ClientId,
        string? StorefrontAccessToken,
        string? AdminAccessToken,
        string? WebhookSecret,
        string ApiVersion,
        bool IsTestMode)
    {
        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(ShopDomain) &&
            ShopId.HasValue &&
            !string.IsNullOrWhiteSpace(ClientId) &&
            !string.IsNullOrWhiteSpace(StorefrontAccessToken);
    }

    private volatile ShopPayConfig? _config;

    /// <summary>
    /// Whether the provider is configured in test/debug mode.
    /// </summary>
    public bool IsTestMode => _config?.IsTestMode ?? true;

    /// <inheritdoc />
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Shop Pay",
        Icon = "icon-credit-card",
        IconHtml = ProviderBrandLogoCatalog.ShopPay,
        Description = "Accept fast wallet checkout with Shop Pay via Shopify Commerce Components.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsRefundIdempotency = true,
        SupportsAuthAndCapture = false,
        RequiresWebhook = true,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false,
        SetupInstructions = """
            ## Shop Pay (Shopify Commerce Components) Setup Instructions

            ### 1. Enable Shop Pay Component

            1. Set up **Shop Pay** in your Shopify Partner / Commerce Components configuration
            2. Obtain your **Shop Domain** (e.g., `your-store.myshopify.com`), numeric **Shop ID**, and **Client ID**
            3. Create a **Storefront API Access Token** with Shop Pay payment request permissions

            ### 2. Optional Refunds & Reconciliation Configuration

            To issue full or partial refunds from the Merchello backoffice and enrich external Shopify refund/dispute webhooks:
            - Create a Shopify **Admin API Access Token** with `read_orders` and `write_orders` scopes
            - Enter it in the **Admin API Access Token** field

            ### 3. Configure Webhooks

            Register Shopify webhooks pointing to:
            ```
            https://your-site.com/umbraco/merchello/webhooks/payments/shoppay
            ```
            Subscribe to:
            - `orders/paid`
            - `orders/cancelled`
            - `refunds/create`
            - `disputes/create`
            - `disputes/update`

            Copy your Shopify App Client Secret / Webhook signing secret into **Webhook Secret** for `X-Shopify-Hmac-Sha256` and `X-Shopify-Shop-Domain` verification.
            """
    };

    /// <inheritdoc />
    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = MethodAlias,
            DisplayName = "Shop Pay",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.ShopPay,
            CheckoutIconHtml = ProviderBrandLogoCatalog.ShopPay,
            Description = "Pay fast and securely with Shop Pay.",
            IntegrationType = PaymentIntegrationType.Widget,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = true,
            DefaultSortOrder = 15,
            MethodType = MethodTypeShopPay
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
                Key = "shopDomain",
                Label = "Shop Domain",
                Description = "Your Shopify store domain (e.g., your-store.myshopify.com)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "your-store.myshopify.com"
            },
            new()
            {
                Key = "shopId",
                Label = "Shop ID",
                Description = "Numeric Shopify Shop ID required by window.ShopPay.PaymentRequest.configure",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "12345678"
            },
            new()
            {
                Key = "clientId",
                Label = "Client ID",
                Description = "Your Shop Pay Commerce Components Client ID",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "Shop Pay Client ID"
            },
            new()
            {
                Key = "storefrontAccessToken",
                Label = "Storefront Access Token",
                Description = "Shopify Storefront API access token for creating and submitting payment request sessions",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Storefront API access token"
            },
            new()
            {
                Key = "adminAccessToken",
                Label = "Admin API Access Token",
                Description = "Optional Shopify Admin API access token for receipt lookup, refund creation, and webhook reconciliation",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = false,
                Placeholder = "shpat_..."
            },
            new()
            {
                Key = "webhookSecret",
                Label = "Webhook Secret",
                Description = "Shopify App Client Secret / Webhook Secret used to verify X-Shopify-Hmac-Sha256",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = false,
                Placeholder = "Shopify webhook secret"
            },
            new()
            {
                Key = "apiVersion",
                Label = "API Version",
                Description = "Shopify GraphQL API version (e.g., 2026-10)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = DefaultApiVersion,
                Placeholder = DefaultApiVersion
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

        var rawShopId = configuration.GetValue("shopId")?.Trim();
        long? shopId = long.TryParse(rawShopId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedShopId) && parsedShopId > 0
            ? parsedShopId
            : null;

        var configuredVersion = configuration.GetValue("apiVersion")?.Trim();
        var effectiveVersion = DefaultApiVersion;
        if (!string.IsNullOrWhiteSpace(configuredVersion))
        {
            if (ShopifyApiVersionRegex().IsMatch(configuredVersion))
            {
                effectiveVersion = configuredVersion;
            }
            else
            {
                logger.LogWarning(
                    "Invalid Shop Pay apiVersion '{ConfiguredVersion}'; falling back to '{DefaultVersion}'.",
                    configuredVersion,
                    DefaultApiVersion);
            }
        }

        _config = new ShopPayConfig(
            ShopDomain: NormalizeShopDomain(configuration.GetValue("shopDomain")),
            ShopId: shopId,
            ClientId: configuration.GetValue("clientId")?.Trim(),
            StorefrontAccessToken: configuration.GetValue("storefrontAccessToken")?.Trim(),
            AdminAccessToken: configuration.GetValue("adminAccessToken")?.Trim(),
            WebhookSecret: configuration.GetValue("webhookSecret")?.Trim(),
            ApiVersion: effectiveVersion,
            IsTestMode: configuration.IsTestMode);
    }

    // =====================================================
    // Payment Flow
    // =====================================================

    /// <inheritdoc />
    public override async Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            return PaymentSessionResult.Failed(
                "Shop Pay is not configured. Please add your Shop Domain, numeric Shop ID, Client ID, and Storefront Access Token.");
        }

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return PaymentSessionResult.Failed("Currency code is required for Shop Pay payment.");
        }

        try
        {
            var currency = request.Currency.Trim().ToUpperInvariant();
            var locale = NormalizeLocale(request.Locale);
            var sourceIdentifier = BuildSourceIdentifier(request.InvoiceId);

            // 2026-10 schema: shopPayPaymentRequestSessionCreate accepts sourceIdentifier only
            var graphQlRequest = new ShopPayGraphQlRequest
            {
                Query = SessionCreateMutation,
                Variables = new Dictionary<string, object?>
                {
                    ["sourceIdentifier"] = sourceIdentifier
                }
            };

            var (success, root, errorMessage, errorCode) = await SendGraphQlAsync(
                endpointUrl: BuildStorefrontGraphQlUrl(config),
                accessTokenHeaderName: "X-Shopify-Storefront-Access-Token",
                accessToken: config.StorefrontAccessToken!,
                graphQlRequest: graphQlRequest,
                idempotencyKey: null,
                cancellationToken: cancellationToken);

            if (!success || root is null)
            {
                return PaymentSessionResult.Failed(errorMessage ?? "Failed to create Shop Pay payment session.", errorCode);
            }

            using (root)
            {
                if (!TryGetObjectProperty(root.RootElement, "data", out var dataElement) ||
                    !TryGetObjectProperty(dataElement, "shopPayPaymentRequestSessionCreate", out var payloadElement))
                {
                    return PaymentSessionResult.Failed("Shop Pay did not return a payment request session payload.");
                }

                if (TryExtractUserError(payloadElement, out var userErrorMsg, out var userErrorCode))
                {
                    return PaymentSessionResult.Failed(userErrorMsg, userErrorCode);
                }

                if (!TryGetObjectProperty(payloadElement, "shopPayPaymentRequestSession", out var sessionElement))
                {
                    return PaymentSessionResult.Failed("Shop Pay did not return a payment request session.");
                }

                var token = GetStringProperty(sessionElement, "token");
                var checkoutUrl = GetStringProperty(sessionElement, "checkoutUrl");
                var returnedSourceIdentifier = GetStringProperty(sessionElement, "sourceIdentifier") ?? sourceIdentifier;

                if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(checkoutUrl))
                {
                    return PaymentSessionResult.Failed("Shop Pay session response is missing token or checkoutUrl.");
                }

                return PaymentSessionResult.Widget(
                    providerAlias: Metadata.Alias,
                    methodAlias: string.IsNullOrWhiteSpace(request.MethodAlias) ? MethodAlias : request.MethodAlias,
                    adapterUrl: ShopPayAdapterUrl,
                    jsSdkUrl: ShopPayJsSdkUrl,
                    sdkConfig: new Dictionary<string, object>
                    {
                        ["shopId"] = config.ShopId!.Value,
                        ["clientId"] = config.ClientId!,
                        ["token"] = token,
                        ["checkoutUrl"] = checkoutUrl,
                        ["sourceIdentifier"] = returnedSourceIdentifier,
                        ["orderId"] = token,
                        ["amount"] = request.Amount,
                        ["currency"] = currency,
                        ["locale"] = locale,
                        ["debug"] = config.IsTestMode
                    },
                    clientToken: token,
                    sessionId: token);
            }
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error creating Shop Pay payment session for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed($"Network error communicating with Shopify: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Shop Pay payment session for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is not { IsConfigured: true })
        {
            return PaymentResult.Failed("Shop Pay is not configured.");
        }

        var token = !string.IsNullOrWhiteSpace(request.SessionId)
            ? request.SessionId.Trim()
            : request.AuthorizationToken?.Trim();

        if (string.IsNullOrWhiteSpace(token))
        {
            return PaymentResult.Failed("Shop Pay session token is required.");
        }

        if (!request.Amount.HasValue || request.Amount.Value <= 0m)
        {
            return PaymentResult.Failed("Payment amount must be greater than zero for Shop Pay submission.");
        }

        if (string.IsNullOrWhiteSpace(request.CurrencyCode))
        {
            return PaymentResult.Failed("Currency code is required for Shop Pay submission.");
        }

        try
        {
            var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
                ? request.IdempotencyKey.Trim()
                : BuildDeterministicIdempotencyKey(request.InvoiceId, token);

            var currency = request.CurrencyCode.Trim().ToUpperInvariant();
            var formattedAmount = FormatDecimalAmount(request.Amount.Value, currency);
            var locale = NormalizeLocale(
                request.Metadata?.GetValueOrDefault("locale")
                ?? request.FormData?.GetValueOrDefault("locale"));

            var paymentRequestInput = BuildPaymentRequestInput(
                formattedAmount,
                currency,
                string.IsNullOrWhiteSpace(request.Description) ? $"Order #{request.InvoiceId}" : request.Description,
                locale,
                request.PaymentMethodToken);

            var variables = new Dictionary<string, object?>
            {
                ["token"] = token,
                ["paymentRequest"] = paymentRequestInput,
                ["idempotencyKey"] = idempotencyKey
            };

            var graphQlRequest = new ShopPayGraphQlRequest
            {
                Query = SessionSubmitMutation,
                Variables = variables
            };

            var (success, root, errorMessage, errorCode) = await SendGraphQlAsync(
                endpointUrl: BuildStorefrontGraphQlUrl(config),
                accessTokenHeaderName: "X-Shopify-Storefront-Access-Token",
                accessToken: config.StorefrontAccessToken!,
                graphQlRequest: graphQlRequest,
                idempotencyKey: idempotencyKey,
                cancellationToken: cancellationToken);

            if (!success || root is null)
            {
                var message = errorMessage ?? "Failed to submit Shop Pay payment session.";
                return IsUnknownOutcome(errorCode)
                    ? PaymentResult.TransientFailure(message, errorCode)
                    : PaymentResult.Failed(message, errorCode);
            }

            using (root)
            {
                if (!TryGetObjectProperty(root.RootElement, "data", out var dataElement) ||
                    !TryGetObjectProperty(dataElement, "shopPayPaymentRequestSessionSubmit", out var payloadElement))
                {
                    return PaymentResult.TransientFailure("Shop Pay did not return a payment submission payload.");
                }

                if (TryExtractUserError(payloadElement, out var userErrorMsg, out var userErrorCode))
                {
                    // Both codes mean an earlier submission of this session may have been charged
                    return userErrorCode is "IDEMPOTENCY_KEY_ALREADY_USED" or "PAYMENT_REQUEST_SESSION_ALREADY_SUBMITTED"
                        ? PaymentResult.TransientFailure(userErrorMsg, userErrorCode)
                        : PaymentResult.Failed(userErrorMsg, userErrorCode);
                }

                if (!TryGetObjectProperty(payloadElement, "paymentRequestReceipt", out var receiptElement))
                {
                    return PaymentResult.TransientFailure("Shop Pay did not return a paymentRequestReceipt.");
                }

                var receiptToken = GetStringProperty(receiptElement, "token") ?? token;
                var processingStatusState = GetStringProperty(receiptElement, "processingStatusType");
                var normalizedStatus = processingStatusState?.Trim().ToUpperInvariant();
                var amount = request.Amount.Value;
                var rawSourceIdentifier =
                    request.FormData?.GetValueOrDefault("sourceIdentifier")
                    ?? request.Metadata?.GetValueOrDefault("sourceIdentifier");
                var sessionSourceRef = IsSessionSourceIdentifier(rawSourceIdentifier, request.InvoiceId)
                    ? rawSourceIdentifier!.Trim()
                    : null;

                if (normalizedStatus == "COMPLETED")
                {
                    var shopifyOrderId = await FindOrderIdAsync(config, receiptToken, cancellationToken);
                    var primaryGatewayReference = shopifyOrderId ?? sessionSourceRef;
                    var additionalGatewayReferences = shopifyOrderId != null && sessionSourceRef != null
                        ? new[] { sessionSourceRef }
                        : null;

                    return new PaymentResult
                    {
                        Success = true,
                        TransactionId = receiptToken,
                        GatewayReference = primaryGatewayReference,
                        AdditionalGatewayReferences = additionalGatewayReferences,
                        Amount = amount,
                        Status = PaymentResultStatus.Completed
                    };
                }

                return normalizedStatus switch
                {
                    // "ready" is only queued: Shopify has not authorised the payment yet. "action required" means
                    // the Shop Pay window runs 3D Secure itself once the submission has been accepted.
                    "READY" or "PENDING" or "PROCESSING" or "ACTION_REQUIRED" =>
                        PaymentResult.Pending(receiptToken, amount),
                    "FAILED" => PaymentResult.Declined("Shop Pay payment failed.", "PAYMENT_FAILED"),
                    _ => PaymentResult.TransientFailure(
                        $"Unexpected Shop Pay receipt status: {processingStatusState ?? "unknown"}")
                };
            }
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error submitting Shop Pay session {Token}", token);
            return PaymentResult.TransientFailure($"Network error communicating with Shopify: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing Shop Pay payment for session {Token}", token);
            return PaymentResult.TransientFailure(ex.Message);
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
            return RefundResult.Refused("Shop Pay is not configured.");
        }

        if (string.IsNullOrWhiteSpace(config.AdminAccessToken))
        {
            return RefundResult.Refused(
                "Shop Pay Admin API access token is required to process refunds.");
        }

        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Refused("Transaction ID is required.");
        }

        var isSent = false;
        try
        {
            var adminUrl = BuildAdminGraphQlUrl(config);
            var trimmedTxId = request.TransactionId.Trim();

            string? orderId = null;
            string? orderCurrency = null;
            string? parentTransactionId = null;
            string? parentGateway = null;
            decimal? parentAmount = null;

            var isDirectOrderId = trimmedTxId.StartsWith("gid://shopify/Order/", StringComparison.OrdinalIgnoreCase) ||
                                  trimmedTxId.All(char.IsAsciiDigit);

            if (isDirectOrderId)
            {
                var orderQuery = new ShopPayGraphQlRequest
                {
                    Query = OrderRefundLookupQuery,
                    Variables = new Dictionary<string, object?>
                    {
                        ["id"] = NormalizeShopifyGid(trimmedTxId, "Order")
                    }
                };

                var (orderOk, orderDoc, orderError, orderErrorCode) = await SendGraphQlAsync(
                    endpointUrl: adminUrl,
                    accessTokenHeaderName: "X-Shopify-Access-Token",
                    accessToken: config.AdminAccessToken,
                    graphQlRequest: orderQuery,
                    idempotencyKey: null,
                    cancellationToken: cancellationToken);

                if (!orderOk || orderDoc is null)
                {
                    return RefundResult.Refused(orderError ?? "Failed to look up Shop Pay order.", orderErrorCode);
                }

                using (orderDoc)
                {
                    if (!TryGetObjectProperty(orderDoc.RootElement, "data", out var dataElement) ||
                        !TryGetObjectProperty(dataElement, "order", out var orderElement))
                    {
                        return RefundResult.Refused(
                            $"No Shopify order found for Shop Pay order ID '{request.TransactionId}'.");
                    }

                    orderId = GetStringProperty(orderElement, "id");
                    orderCurrency = GetStringProperty(orderElement, "currencyCode");
                    (parentTransactionId, parentGateway, parentAmount, var parentCurrency) = ExtractParentTransaction(orderElement);
                    orderCurrency ??= parentCurrency;
                }
            }
            else
            {
                // 1. Look up receipt and Shopify order via Admin GraphQL
                var receiptQuery = new ShopPayGraphQlRequest
                {
                    Query = ReceiptLookupQuery,
                    Variables = new Dictionary<string, object?>
                    {
                        ["token"] = trimmedTxId
                    }
                };

                var (receiptOk, receiptDoc, receiptError, receiptErrorCode) = await SendGraphQlAsync(
                    endpointUrl: adminUrl,
                    accessTokenHeaderName: "X-Shopify-Access-Token",
                    accessToken: config.AdminAccessToken,
                    graphQlRequest: receiptQuery,
                    idempotencyKey: null,
                    cancellationToken: cancellationToken);

                if (!receiptOk || receiptDoc is null)
                {
                    return RefundResult.Refused(receiptError ?? "Failed to look up Shop Pay receipt.", receiptErrorCode);
                }

                using (receiptDoc)
                {
                    if (TryGetObjectProperty(receiptDoc.RootElement, "data", out var dataElement) &&
                        TryGetObjectProperty(dataElement, "shopPayPaymentRequestReceipt", out var receiptElement) &&
                        TryGetObjectProperty(receiptElement, "order", out var orderElement))
                    {
                        orderId = GetStringProperty(orderElement, "id");
                        orderCurrency = GetStringProperty(orderElement, "currencyCode");
                        (parentTransactionId, parentGateway, parentAmount, var parentCurrency) = ExtractParentTransaction(orderElement);
                        orderCurrency ??= parentCurrency;
                    }
                }

                // 2. Fallback for async-settled (PROCESSING -> orders/paid webhook) payments whose
                // TransactionId is a checkout_token or source_identifier rather than a receipt token.
                if (string.IsNullOrWhiteSpace(orderId))
                {
                    var safeTerm = EscapeShopifySearchValue(trimmedTxId);
                    var searchQuery = new ShopPayGraphQlRequest
                    {
                        Query = OrderSearchForRefundQuery,
                        Variables = new Dictionary<string, object?>
                        {
                            ["query"] = $"checkout_token:{safeTerm} OR source_identifier:{safeTerm}"
                        }
                    };

                    var (searchOk, searchDoc, _, _) = await SendGraphQlAsync(
                        endpointUrl: adminUrl,
                        accessTokenHeaderName: "X-Shopify-Access-Token",
                        accessToken: config.AdminAccessToken,
                        graphQlRequest: searchQuery,
                        idempotencyKey: null,
                        cancellationToken: cancellationToken);

                    if (searchOk && searchDoc is not null)
                    {
                        using (searchDoc)
                        {
                            if (TryGetObjectProperty(searchDoc.RootElement, "data", out var searchData) &&
                                TryGetObjectProperty(searchData, "orders", out var ordersElement) &&
                                ordersElement.TryGetProperty("nodes", out var nodesElement) &&
                                nodesElement.ValueKind == JsonValueKind.Array &&
                                nodesElement.GetArrayLength() > 0 &&
                                nodesElement[0].ValueKind == JsonValueKind.Object)
                            {
                                var matchedOrder = nodesElement[0];
                                orderId = GetStringProperty(matchedOrder, "id");
                                orderCurrency = GetStringProperty(matchedOrder, "currencyCode");
                                (parentTransactionId, parentGateway, parentAmount, var parentCurrency) = ExtractParentTransaction(matchedOrder);
                                orderCurrency ??= parentCurrency;
                            }
                        }
                    }

                    if (string.IsNullOrWhiteSpace(orderId))
                    {
                        return RefundResult.Refused(
                            $"No Shopify order found for Shop Pay receipt '{request.TransactionId}'.");
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(orderId))
            {
                return RefundResult.Refused(
                    $"Shop Pay receipt '{request.TransactionId}' does not have an associated Shopify order ID.");
            }

            if (string.IsNullOrWhiteSpace(parentTransactionId))
            {
                return RefundResult.Refused(
                    $"No successful CAPTURE or SALE parent transaction found for Shopify order '{orderId}'.");
            }

            var refundCurrency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
                ? request.CurrencyCode.Trim().ToUpperInvariant()
                : !string.IsNullOrWhiteSpace(orderCurrency)
                    ? orderCurrency.Trim().ToUpperInvariant()
                    : null;

            if (string.IsNullOrWhiteSpace(refundCurrency))
            {
                return RefundResult.Refused("Currency code could not be resolved for Shop Pay refund.");
            }

            var refundAmount = request.Amount ?? request.OriginalAmount ?? parentAmount;
            if (!refundAmount.HasValue || refundAmount.Value <= 0)
            {
                return RefundResult.Refused("Refund amount must be greater than zero.");
            }

            // 2. Create refund via Shopify Admin GraphQL refundCreate
            var refundInput = new Dictionary<string, object?>
            {
                ["orderId"] = orderId,
                ["currency"] = refundCurrency,
                ["note"] = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
                ["transactions"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["orderId"] = orderId,
                        ["parentId"] = parentTransactionId,
                        ["amount"] = FormatDecimalAmount(refundAmount.Value, refundCurrency),
                        ["kind"] = "REFUND",
                        ["gateway"] = string.IsNullOrWhiteSpace(parentGateway) ? "shopify_payments" : parentGateway
                    }
                }
            };

            var refundMutation = new ShopPayGraphQlRequest
            {
                Query = RefundCreateMutation,
                Variables = new Dictionary<string, object?>
                {
                    ["input"] = refundInput,
                    ["idempotencyKey"] = string.IsNullOrWhiteSpace(request.IdempotencyKey)
                        ? Guid.NewGuid().ToString()
                        : request.IdempotencyKey.Trim()
                }
            };

            isSent = true;
            var (refundOk, refundDoc, refundError, refundErrorCode) = await SendGraphQlAsync(
                endpointUrl: adminUrl,
                accessTokenHeaderName: "X-Shopify-Access-Token",
                accessToken: config.AdminAccessToken,
                graphQlRequest: refundMutation,
                idempotencyKey: request.IdempotencyKey,
                cancellationToken: cancellationToken);

            if (!refundOk || refundDoc is null)
            {
                // The code is the HTTP status when Shopify refused the request itself
                return RefundFailure.FromStatus(
                    int.TryParse(refundErrorCode, out var refundHttpStatus) ? refundHttpStatus : 0,
                    refundError ?? "Failed to create Shop Pay refund.",
                    refundErrorCode);
            }

            using (refundDoc)
            {
                if (!TryGetObjectProperty(refundDoc.RootElement, "data", out var refundData) ||
                    !TryGetObjectProperty(refundData, "refundCreate", out var refundPayload))
                {
                    return RefundResult.Failure("Shopify did not return a refundCreate payload.");
                }

                if (TryExtractUserError(refundPayload, out var userErrorMsg, out var userErrorCode))
                {
                    return RefundResult.Refused(userErrorMsg, userErrorCode);
                }

                if (!TryGetObjectProperty(refundPayload, "refund", out var refundElement))
                {
                    return RefundResult.Failure("Shopify did not return a refund object.");
                }

                var refundId = GetStringProperty(refundElement, "id") ?? $"{request.TransactionId}-refund";
                if (IsRefundDeclined(refundElement))
                {
                    return RefundResult.Refused($"Shopify could not process refund '{refundId}'.", "REFUND_FAILED");
                }

                // A refund that is still pending may not be counted in the total yet
                var refundedAmount = ExtractRefundedAmount(refundElement) is { } reported && reported > 0m
                    ? reported
                    : refundAmount.Value;

                return RefundResult.Successful(refundId, refundedAmount);
            }
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error refunding Shop Pay receipt {TransactionId}", request.TransactionId);
            return RefundFailure.FromException(ex, $"Network error communicating with Shopify: {ex.Message}", isSent);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Shop Pay receipt {TransactionId}", request.TransactionId);
            return RefundFailure.FromException(ex, ex.Message, isSent);
        }
    }

    /// <summary>
    /// The Shopify order of a charge. The webhook names it too, so that both are known to be about the same payment. The
    /// shopper has paid already, so a lookup that fails or takes long must not change that.
    /// </summary>
    private async Task<string?> FindOrderIdAsync(ShopPayConfig config, string receiptToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(config.AdminAccessToken))
        {
            return null;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(OrderLookupTimeout);
            var (_, document, _, _) = await SendGraphQlAsync(
                endpointUrl: BuildAdminGraphQlUrl(config),
                accessTokenHeaderName: "X-Shopify-Access-Token",
                accessToken: config.AdminAccessToken,
                graphQlRequest: new ShopPayGraphQlRequest
                {
                    Query = ReceiptLookupQuery,
                    Variables = new Dictionary<string, object?> { ["token"] = receiptToken }
                },
                idempotencyKey: null,
                cancellationToken: timeout.Token);
            using (document)
            {
                return document != null &&
                       TryGetObjectProperty(document.RootElement, "data", out var data) &&
                       TryGetObjectProperty(data, "shopPayPaymentRequestReceipt", out var receipt) &&
                       TryGetObjectProperty(receipt, "order", out var order)
                    ? GetStringProperty(order, "id")
                    : null;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not look up the Shopify order of Shop Pay payment {ReceiptToken}.", receiptToken);
            return null;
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
        var config = _config;
        if (IsSkipValidation(headers) && config?.IsTestMode == true)
        {
            return Task.FromResult(true);
        }

        var webhookSecret = config?.WebhookSecret;
        if (string.IsNullOrWhiteSpace(webhookSecret) || string.IsNullOrEmpty(payload))
        {
            logger.LogWarning("Shop Pay webhook validation failed: webhookSecret not configured or empty payload.");
            return Task.FromResult(false);
        }

        // Require and verify X-Shopify-Shop-Domain against configured ShopDomain (fail closed if header is missing or mismatched)
        if (!string.IsNullOrWhiteSpace(config?.ShopDomain))
        {
            if (!TryGetHeader(headers, "X-Shopify-Shop-Domain", out var webhookShopDomain))
            {
                logger.LogWarning(
                    "Shop Pay webhook validation failed: missing X-Shopify-Shop-Domain header for configured shop '{ConfiguredDomain}'.",
                    config.ShopDomain);
                return Task.FromResult(false);
            }

            var normalizedIncomingDomain = NormalizeShopDomain(webhookShopDomain);
            if (!string.Equals(normalizedIncomingDomain, config.ShopDomain, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Shop Pay webhook validation failed: X-Shopify-Shop-Domain '{IncomingDomain}' does not match configured shop '{ConfiguredDomain}'.",
                    webhookShopDomain,
                    config.ShopDomain);
                return Task.FromResult(false);
            }
        }

        if (!TryGetHeader(headers, "X-Shopify-Hmac-Sha256", out var providedHmac))
        {
            logger.LogWarning("Shop Pay webhook validation failed: missing X-Shopify-Hmac-Sha256 header.");
            return Task.FromResult(false);
        }

        var expectedHmac = ComputeHmacBase64(webhookSecret, payload);
        var isValid = FixedTimeEqualsUtf8(providedHmac.Trim(), expectedHmac);

        if (!isValid)
        {
            logger.LogWarning("Shop Pay webhook validation failed: HMAC signature mismatch.");
        }

        return Task.FromResult(isValid);
    }

    /// <inheritdoc />
    public override async Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return WebhookProcessingResult.Failure("Webhook payload is empty.");
        }

        TryGetHeader(headers, "X-Shopify-Topic", out var topicHeader);
        TryGetHeader(headers, "X-Shopify-Webhook-Id", out var webhookIdHeader);
        TryGetHeader(headers, "X-Shopify-Triggered-At", out var triggeredAtHeader);

        var topic = topicHeader.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(topic))
        {
            topic = TryReadTopLevelString(payload, "topic")?.Trim().ToLowerInvariant() ?? string.Empty;
        }

        var webhookId = string.IsNullOrWhiteSpace(webhookIdHeader) ? null : webhookIdHeader.Trim();
        var config = _config;

        try
        {
            var isTestMode = config?.IsTestMode ?? IsTestMode;
            return topic switch
            {
                "orders/paid" => ProcessOrderWebhook(payload, WebhookEventType.PaymentCompleted, topic, webhookId, isTestMode),
                "orders/cancelled" => ProcessOrderWebhook(payload, WebhookEventType.PaymentCancelled, topic, webhookId, isTestMode),
                "refunds/create" => await ProcessRefundWebhookAsync(payload, topic, webhookId, config, cancellationToken),
                "disputes/create" => await ProcessDisputeWebhookAsync(payload, isUpdate: false, topic, webhookId, config, cancellationToken),
                "disputes/update" => WithTime(
                    await ProcessDisputeWebhookAsync(payload, isUpdate: true, topic, webhookId, config, cancellationToken),
                    triggeredAtHeader),
                _ => WebhookProcessingResult.Successful(
                    eventType: WebhookEventType.Unknown,
                    transactionId: webhookId ?? "unknown",
                    eventId: webhookId ?? $"unknown:{Guid.NewGuid():N}")
            };
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid JSON in Shop Pay webhook payload for topic {Topic}", topic);
            return WebhookProcessingResult.Failure("Invalid JSON in Shop Pay webhook payload.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing Shop Pay webhook for topic {Topic}", topic);
            return WebhookProcessingResult.Failure($"Error processing Shop Pay webhook: {ex.Message}");
        }
    }

    // =====================================================
    // Webhook Testing
    // =====================================================

    /// <inheritdoc />
    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<WebhookEventTemplate> templates =
        [
            new()
            {
                EventType = "orders/paid",
                DisplayName = "Order Paid",
                Description = "Fired when a Shop Pay order is paid in Shopify.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "orders/cancelled",
                DisplayName = "Order Cancelled",
                Description = "Fired when a Shop Pay order is cancelled in Shopify.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCancelled
            },
            new()
            {
                EventType = "refunds/create",
                DisplayName = "Refund Created",
                Description = "Fired when a refund is issued for a Shop Pay order in Shopify.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            },
            new()
            {
                EventType = "disputes/create",
                DisplayName = "Dispute Created",
                Description = "Fired when a chargeback or dispute is opened in Shopify Payments.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeOpened
            },
            new()
            {
                EventType = "disputes/update",
                DisplayName = "Dispute Resolved",
                Description = "Fired when a Shopify Payments dispute transitions to won or lost.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeResolved
            }
        ];

        return ValueTask.FromResult(templates);
    }

    /// <inheritdoc />
    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        var topic = string.IsNullOrWhiteSpace(parameters.EventType) ? "orders/paid" : parameters.EventType.Trim();
        var webhookId = $"wh_{Guid.NewGuid():N}";

        string payload;
        if (!string.IsNullOrWhiteSpace(parameters.CustomPayload))
        {
            payload = parameters.CustomPayload;
        }
        else
        {
            var invoiceId = (parameters.InvoiceId ?? Guid.NewGuid()).ToString();
            var currency = string.IsNullOrWhiteSpace(parameters.Currency)
                ? "USD"
                : parameters.Currency.Trim().ToUpperInvariant();
            var formattedAmount = FormatDecimalAmount(parameters.Amount, currency);
            var tokenOrTxId = string.IsNullOrWhiteSpace(parameters.TransactionId)
                ? $"sp_tok_{Guid.NewGuid():N}"
                : parameters.TransactionId;

            if (string.Equals(topic, "refunds/create", StringComparison.OrdinalIgnoreCase))
            {
                var refundPayload = new
                {
                    id = tokenOrTxId,
                    order_id = 9001002003L,
                    source_identifier = invoiceId,
                    note_attributes = new[]
                    {
                        new { name = "invoiceId", value = invoiceId }
                    },
                    transactions = new[]
                    {
                        new
                        {
                            id = 9001002999L,
                            kind = "refund",
                            status = "success",
                            amount = formattedAmount,
                            currency
                        }
                    }
                };
                payload = JsonSerializer.Serialize(refundPayload, ShopPayJsonOptions.Webhook);
            }
            else if (string.Equals(topic, "disputes/create", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(topic, "disputes/update", StringComparison.OrdinalIgnoreCase))
            {
                var isUpdate = string.Equals(topic, "disputes/update", StringComparison.OrdinalIgnoreCase);
                var disputePayload = new
                {
                    id = tokenOrTxId,
                    order_id = 9001002003L,
                    amount = formattedAmount,
                    currency,
                    reason = "fraudulent",
                    status = isUpdate ? "won" : "needs_response",
                    source_identifier = invoiceId,
                    note_attributes = new[]
                    {
                        new { name = "invoiceId", value = invoiceId }
                    }
                };
                payload = JsonSerializer.Serialize(disputePayload, ShopPayJsonOptions.Webhook);
            }
            else
            {
                var orderPayload = new
                {
                    id = 9001002003L,
                    admin_graphql_api_id = "gid://shopify/Order/9001002003",
                    checkout_token = tokenOrTxId,
                    source_identifier = invoiceId,
                    total_price = formattedAmount,
                    currency,
                    presentment_currency = currency,
                    total_price_set = new
                    {
                        shop_money = new { amount = formattedAmount, currency_code = currency },
                        presentment_money = new { amount = formattedAmount, currency_code = currency }
                    },
                    note_attributes = new[]
                    {
                        new { name = "invoiceId", value = invoiceId }
                    }
                };
                payload = JsonSerializer.Serialize(orderPayload, ShopPayJsonOptions.Webhook);
            }
        }

        var webhookSecret = config?.WebhookSecret;
        var hmac = !string.IsNullOrWhiteSpace(webhookSecret)
            ? ComputeHmacBase64(webhookSecret, payload)
            : "test_hmac";

        IDictionary<string, string> headers = new Dictionary<string, string>
        {
            ["Content-Type"] = "application/json",
            ["X-Shopify-Topic"] = topic,
            ["X-Shopify-Webhook-Id"] = webhookId,
            ["X-Shopify-Shop-Domain"] = config?.ShopDomain ?? "test-store.myshopify.com",
            ["X-Shopify-Hmac-Sha256"] = hmac
        };

        return ValueTask.FromResult((payload, headers));
    }

    // =====================================================
    // Webhook Helpers
    // =====================================================

    private WebhookProcessingResult ProcessOrderWebhook(
        string payload,
        WebhookEventType eventType,
        string topic,
        string? webhookId,
        bool isTestMode)
    {
        var order = JsonSerializer.Deserialize<ShopPayWebhookOrder>(payload, ShopPayJsonOptions.Webhook);
        if (order is null)
        {
            return WebhookProcessingResult.Failure("Invalid Shop Pay order webhook payload.");
        }

        if (!isTestMode && order.Test)
        {
            logger.LogWarning(
                "Rejected Shop Pay test-mode webhook for topic {Topic} (OrderId={OrderId}) on live store configuration.",
                topic,
                ExtractJsonIdString(order.Id));
            return WebhookProcessingResult.Failure("Test-mode Shop Pay webhooks cannot be accepted in live mode.");
        }

        var invoiceId = ExtractInvoiceId(order.NoteAttributes, order.SourceIdentifier, order.CheckoutToken);
        var transactionId = !string.IsNullOrWhiteSpace(order.CheckoutToken)
            ? order.CheckoutToken.Trim()
            : ExtractJsonIdString(order.Id)
                ?? order.AdminGraphqlApiId
                ?? order.SourceIdentifier
                ?? webhookId
                ?? Guid.NewGuid().ToString("N");

        var (amount, currency) = ResolveOrderWebhookMoney(order);

        var eventId = !string.IsNullOrWhiteSpace(webhookId)
            ? webhookId
            : $"{topic}:{transactionId}";

        var shopifyOrderId = (order.AdminGraphqlApiId ?? ExtractJsonIdString(order.Id)) is { Length: > 0 } orderId
            ? NormalizeShopifyGid(orderId, "Order")
            : null;
        var sessionSourceRef = IsSessionSourceIdentifier(order.SourceIdentifier, invoiceId)
            ? order.SourceIdentifier!.Trim()
            : null;
        var primaryGatewayReference = shopifyOrderId ?? sessionSourceRef;
        var additionalGatewayReferences = shopifyOrderId != null && sessionSourceRef != null
            ? new[] { sessionSourceRef }
            : null;

        return new WebhookProcessingResult
        {
            Success = true,
            EventType = eventType,
            EventId = eventId,
            TransactionId = transactionId,
            GatewayReference = primaryGatewayReference,
            AdditionalGatewayReferences = additionalGatewayReferences,
            InvoiceId = invoiceId,
            Amount = amount,
            CurrencyCode = currency
        };
    }

    private static (decimal? Amount, string? Currency) ResolveOrderWebhookMoney(ShopPayWebhookOrder order)
    {
        if (TryExtractWebhookMoney(order.TotalPriceSet?.PresentmentMoney, out var presentmentAmount, out var presentmentCurrency))
        {
            return (presentmentAmount, presentmentCurrency);
        }

        if (TryExtractWebhookMoney(order.TotalPriceSet?.ShopMoney, out var shopAmount, out var shopCurrency))
        {
            return (shopAmount, shopCurrency);
        }

        decimal? fallbackAmount = null;
        var priceRaw = order.TotalPrice ?? order.CurrentTotalPrice;
        if (decimal.TryParse(priceRaw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedAmount))
        {
            fallbackAmount = parsedAmount;
        }

        var fallbackCurrency = !string.IsNullOrWhiteSpace(order.Currency)
            ? order.Currency.Trim().ToUpperInvariant()
            : null;

        return (fallbackAmount, fallbackCurrency);
    }

    private static bool TryExtractWebhookMoney(
        ShopPayWebhookMoney? money,
        out decimal amount,
        out string currency)
    {
        if (money is not null &&
            !string.IsNullOrWhiteSpace(money.CurrencyCode) &&
            decimal.TryParse(money.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out amount))
        {
            currency = money.CurrencyCode.Trim().ToUpperInvariant();
            return true;
        }

        amount = 0m;
        currency = string.Empty;
        return false;
    }

    private async Task<WebhookProcessingResult> ProcessRefundWebhookAsync(
        string payload,
        string topic,
        string? webhookId,
        ShopPayConfig? config,
        CancellationToken cancellationToken)
    {
        var refund = JsonSerializer.Deserialize<ShopPayWebhookRefund>(payload, ShopPayJsonOptions.Webhook);
        if (refund is null)
        {
            return WebhookProcessingResult.Failure("Invalid Shop Pay refund webhook payload.");
        }

        var invoiceId = ExtractInvoiceId(refund.NoteAttributes, refund.SourceIdentifier, refund.CheckoutToken);
        var rawRefundId = ExtractJsonIdString(refund.Id);
        var rawOrderId = ExtractJsonIdString(refund.OrderId);
        string? originalTransactionId = !string.IsNullOrWhiteSpace(refund.CheckoutToken)
            ? refund.CheckoutToken.Trim()
            : null;

        // Normalize TransactionId to gid://shopify/Refund/{id} so it matches RefundPaymentAsync
        var transactionId = !string.IsNullOrWhiteSpace(rawRefundId)
            ? NormalizeShopifyGid(rawRefundId, "Refund")
            : !string.IsNullOrWhiteSpace(rawOrderId)
                ? NormalizeShopifyGid(rawOrderId, "Order")
                : refund.CheckoutToken
                    ?? webhookId
                    ?? Guid.NewGuid().ToString("N");

        // Enrich missing InvoiceId / OriginalTransactionId via Shopify Admin GraphQL when AdminAccessToken is configured
        string? lookupError = null;
        if ((!invoiceId.HasValue || string.IsNullOrWhiteSpace(originalTransactionId)) &&
            !string.IsNullOrWhiteSpace(rawOrderId) &&
            config is { IsConfigured: true } &&
            !string.IsNullOrWhiteSpace(config.AdminAccessToken))
        {
            var lookup = await LookupOrderForReconciliationAsync(config, rawOrderId, cancellationToken);
            invoiceId ??= lookup.InvoiceId;
            originalTransactionId ??= lookup.OriginalTransactionId;
            lookupError = lookup.Error;
        }

        decimal? amount = null;
        string? currency = !string.IsNullOrWhiteSpace(refund.Currency)
            ? refund.Currency.Trim().ToUpperInvariant()
            : null;

        if (refund.Transactions is { Count: > 0 })
        {
            // First sum successful transactions; if none are "success" yet, accept "pending" transactions
            var (successSum, hasSuccess, successCurrency) = SumRefundTransactionsByStatus(refund.Transactions, acceptPending: false);
            if (hasSuccess)
            {
                amount = successSum;
                currency ??= successCurrency;
            }
            else
            {
                var (pendingSum, hasPending, pendingCurrency) = SumRefundTransactionsByStatus(refund.Transactions, acceptPending: true);
                if (hasPending)
                {
                    amount = pendingSum;
                    currency ??= pendingCurrency;
                }
            }
        }

        if (!amount.HasValue &&
            decimal.TryParse(refund.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var fallbackAmount))
        {
            amount = fallbackAmount;
        }

        var eventId = !string.IsNullOrWhiteSpace(webhookId)
            ? webhookId
            : $"{topic}:{transactionId}";

        if (amount is null or <= 0m)
        {
            logger.LogInformation(
                "Ignoring Shop Pay refunds/create webhook {EventId} for transaction {TransactionId}: no successful or pending positive refund transaction amount was reported.",
                eventId,
                transactionId);

            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.Unknown,
                transactionId: transactionId,
                invoiceId: invoiceId,
                amount: null,
                eventId: eventId,
                currencyCode: currency,
                originalTransactionId: originalTransactionId);
        }

        return new WebhookProcessingResult
        {
            Success = true,
            EventType = WebhookEventType.RefundCompleted,
            EventId = eventId,
            TransactionId = transactionId,
            OriginalTransactionId = originalTransactionId,
            GatewayReference = ToOrderReference(rawOrderId),
            OrderLookupError = lookupError,
            InvoiceId = invoiceId,
            Amount = amount,
            CurrencyCode = currency
        };
    }

    /// <summary>
    /// Shopify may deliver messages in another order than they happened.
    /// </summary>
    private static WebhookProcessingResult WithTime(WebhookProcessingResult result, string? triggeredAt)
    {
        if (DateTimeOffset.TryParse(triggeredAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
        {
            result.OccurredAtUtc = time.UtcDateTime;
        }

        return result;
    }

    private async Task<WebhookProcessingResult> ProcessDisputeWebhookAsync(
        string payload,
        bool isUpdate,
        string topic,
        string? webhookId,
        ShopPayConfig? config,
        CancellationToken cancellationToken)
    {
        var dispute = JsonSerializer.Deserialize<ShopPayWebhookDispute>(payload, ShopPayJsonOptions.Webhook);
        if (dispute is null)
        {
            return WebhookProcessingResult.Failure("Invalid Shop Pay dispute webhook payload.");
        }

        var rawDisputeId = ExtractJsonIdString(dispute.Id);
        var rawOrderId = ExtractJsonIdString(dispute.OrderId);
        var transactionId = !string.IsNullOrWhiteSpace(rawDisputeId)
            ? NormalizeShopifyGid(rawDisputeId, "ShopifyPaymentsDispute")
            : webhookId ?? Guid.NewGuid().ToString("N");

        var invoiceId = ExtractInvoiceId(dispute.NoteAttributes, dispute.SourceIdentifier, dispute.CheckoutToken);
        string? originalTransactionId = !string.IsNullOrWhiteSpace(dispute.CheckoutToken)
            ? dispute.CheckoutToken.Trim()
            : null;

        string? lookupError = null;
        if ((!invoiceId.HasValue || string.IsNullOrWhiteSpace(originalTransactionId)) &&
            !string.IsNullOrWhiteSpace(rawOrderId) &&
            config is { IsConfigured: true } &&
            !string.IsNullOrWhiteSpace(config.AdminAccessToken))
        {
            var lookup = await LookupOrderForReconciliationAsync(config, rawOrderId, cancellationToken);
            invoiceId ??= lookup.InvoiceId;
            originalTransactionId ??= lookup.OriginalTransactionId;
            lookupError = lookup.Error;
        }

        originalTransactionId ??= ToOrderReference(rawOrderId);

        decimal? amount = decimal.TryParse(dispute.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedAmount)
            ? parsedAmount
            : null;
        var currency = !string.IsNullOrWhiteSpace(dispute.Currency)
            ? dispute.Currency.Trim().ToUpperInvariant()
            : null;
        var normalizedStatus = dispute.Status?.Trim().ToLowerInvariant();

        WebhookEventType eventType;
        string? disputeOutcome = null;

        if (!isUpdate)
        {
            eventType = WebhookEventType.DisputeOpened;
        }
        else if (normalizedStatus is "won" or "lost" or "accepted")
        {
            // An accepted dispute is one that the merchant does not contest, so the money is gone
            eventType = WebhookEventType.DisputeResolved;
            disputeOutcome = normalizedStatus == "won" ? "won" : "lost";
        }
        else if (normalizedStatus == "charge_refunded")
        {
            // The inquiry ended because the money was refunded. The refund has a webhook of its own.
            eventType = WebhookEventType.DisputeResolved;
            disputeOutcome = normalizedStatus;
        }
        else
        {
            eventType = WebhookEventType.Unknown;
        }

        var eventId = !string.IsNullOrWhiteSpace(webhookId)
            ? webhookId
            : $"{topic}:{transactionId}";

        return new WebhookProcessingResult
        {
            Success = true,
            EventType = eventType,
            EventId = eventId,
            TransactionId = transactionId,
            OriginalTransactionId = originalTransactionId,
            GatewayReference = ToOrderReference(rawOrderId),
            OrderLookupError = lookupError,
            InvoiceId = invoiceId,
            Amount = amount,
            CurrencyCode = currency,
            Reason = dispute.Reason,
            DisputeOutcome = disputeOutcome,
            IsUnnamedDispute = string.IsNullOrWhiteSpace(rawDisputeId)
        };
    }

    /// <summary>
    /// The reference that a payment gets from its <c>orders/paid</c> webhook.
    /// </summary>
    private static string? ToOrderReference(string? rawOrderId) =>
        string.IsNullOrWhiteSpace(rawOrderId) ? null : NormalizeShopifyGid(rawOrderId, "Order");

    /// <summary>
    /// Asks Shopify which invoice and payment an order is about. An error means that Shopify did not say, not that there is none,
    /// and that the webhook must come again.
    /// </summary>
    private async Task<(Guid? InvoiceId, string? OriginalTransactionId, string? Error)> LookupOrderForReconciliationAsync(
        ShopPayConfig config,
        string rawOrderId,
        CancellationToken cancellationToken)
    {
        try
        {
            var orderGid = NormalizeShopifyGid(rawOrderId, "Order");
            var query = new ShopPayGraphQlRequest
            {
                Query = OrderReconciliationQuery,
                Variables = new Dictionary<string, object?>
                {
                    ["id"] = orderGid
                }
            };

            var (ok, doc, errorMsg, errorCode) = await SendGraphQlAsync(
                endpointUrl: BuildAdminGraphQlUrl(config),
                accessTokenHeaderName: "X-Shopify-Access-Token",
                accessToken: config.AdminAccessToken!,
                graphQlRequest: query,
                idempotencyKey: null,
                cancellationToken: cancellationToken);

            if (!ok || doc is null)
            {
                var isRefused = IsAccessRefused(errorCode);
                logger.Log(
                    isRefused ? LogLevel.Error : LogLevel.Warning,
                    "Shop Pay Admin GraphQL order lookup failed during webhook reconciliation for order '{OrderId}': {Error} {Advice}",
                    orderGid,
                    errorMsg,
                    isRefused ? AccessRefusedMessage : "Shopify is expected to send the webhook again.");

                // Another copy of the webhook would be refused too, and Shopify removes a webhook after eight failures. The health
                // check shows a refused token to staff
                return (null, null, isRefused ? null : NoAnswerMessage);
            }

            using (doc)
            {
                if (!TryGetObjectProperty(doc.RootElement, "data", out var dataElement))
                {
                    return (null, null, NoAnswerMessage);
                }

                if (!TryGetObjectProperty(dataElement, "order", out var orderElement))
                {
                    return (null, null, null);
                }

                var resolvedInvoiceId = ReadSourceIdentifier(GetStringProperty(orderElement, "sourceIdentifier"));
                if (!resolvedInvoiceId.HasValue &&
                    orderElement.TryGetProperty("customAttributes", out var attrsElement) &&
                    attrsElement.ValueKind == JsonValueKind.Array)
                {
                    List<ShopPayNoteAttribute> attrs = [];
                    foreach (var attr in attrsElement.EnumerateArray())
                    {
                        attrs.Add(new ShopPayNoteAttribute
                        {
                            Name = GetStringProperty(attr, "key"),
                            Value = GetStringProperty(attr, "value")
                        });
                    }

                    resolvedInvoiceId = ExtractInvoiceId(attrs, null, null);
                }

                string? resolvedOriginalTxId = null;
                if (orderElement.TryGetProperty("transactions", out var txElement) &&
                    txElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tx in txElement.EnumerateArray())
                    {
                        var kind = GetStringProperty(tx, "kind")?.ToUpperInvariant();
                        var status = GetStringProperty(tx, "status")?.ToUpperInvariant();
                        if ((kind is "CAPTURE" or "SALE") && (status is null or "SUCCESS"))
                        {
                            resolvedOriginalTxId = GetStringProperty(tx, "paymentId") ?? GetStringProperty(tx, "id");
                            if (!string.IsNullOrWhiteSpace(resolvedOriginalTxId))
                            {
                                break;
                            }
                        }
                    }
                }

                return (resolvedInvoiceId, resolvedOriginalTxId, null);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Failed to query Shopify Admin GraphQL for order '{OrderId}' during webhook reconciliation.",
                rawOrderId);
            return (null, null, NoAnswerMessage);
        }
    }

    /// <summary>
    /// Whether Shopify turned the Admin API token down. Asking again does not help then.
    /// </summary>
    private static bool IsAccessRefused(string? errorCode) => errorCode is "401" or "403" or "ACCESS_DENIED";

    /// <inheritdoc />
    /// <remarks>
    /// Checkout works without a valid Admin API token, so nothing else tells staff that refunds and disputes made in Shopify
    /// are no longer recorded.
    /// </remarks>
    public override async Task<string?> FindSettingsProblemAsync(CancellationToken cancellationToken = default)
    {
        if (_config is not { IsConfigured: true, AdminAccessToken: { Length: > 0 } adminAccessToken } config)
        {
            return null;
        }

        var (ok, doc, _, errorCode) = await SendGraphQlAsync(
            endpointUrl: BuildAdminGraphQlUrl(config),
            accessTokenHeaderName: "X-Shopify-Access-Token",
            accessToken: adminAccessToken,
            graphQlRequest: new ShopPayGraphQlRequest { Query = "query { orders(first: 1) { nodes { id } } }" },
            idempotencyKey: null,
            cancellationToken: cancellationToken);
        doc?.Dispose();
        return !ok && IsAccessRefused(errorCode) ? AccessRefusedMessage : null;
    }

    private static (decimal Total, bool HasAny, string? Currency) SumRefundTransactionsByStatus(
        List<ShopPayWebhookTransaction> transactions,
        bool acceptPending)
    {
        decimal total = 0m;
        var hasAny = false;
        string? currency = null;

        foreach (var tx in transactions)
        {
            var normalizedStatus = tx.Status?.Trim().ToLowerInvariant();
            var matches = acceptPending
                ? normalizedStatus == "pending"
                : string.IsNullOrEmpty(normalizedStatus) || normalizedStatus == "success";

            if (!matches)
            {
                continue;
            }

            if (decimal.TryParse(tx.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var txAmount))
            {
                total += txAmount;
                hasAny = true;
            }

            if (currency is null && !string.IsNullOrWhiteSpace(tx.Currency))
            {
                currency = tx.Currency.Trim().ToUpperInvariant();
            }
        }

        return (total, hasAny, currency);
    }

    private static string EscapeShopifySearchValue(string value)
    {
        var sanitized = value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{sanitized}\"";
    }

    private static string NormalizeShopifyGid(string rawId, string resourceType)
    {
        var trimmed = rawId.Trim();
        var prefix = $"gid://shopify/{resourceType}/";
        return trimmed.StartsWith("gid://shopify/", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"{prefix}{trimmed}";
    }

    /// <summary>
    /// The invoice ID and a random part, because Shopify wants another identifier for each session, also when the shopper
    /// tries to pay the same invoice again.
    /// </summary>
    private static string BuildSourceIdentifier(Guid invoiceId) =>
        invoiceId == Guid.Empty ? Guid.NewGuid().ToString() : $"{invoiceId}-{Guid.NewGuid().ToString("N")[..12]}";

    /// <summary>
    /// True when <paramref name="sourceIdentifier"/> carries a per-session random suffix (<c>{invoiceId}-{12 hex}</c>)
    /// rather than a legacy bare invoice GUID, making it unique to a single Shop Pay payment attempt (and matching
    /// <paramref name="expectedInvoiceId"/> when supplied).
    /// </summary>
    private static bool IsSessionSourceIdentifier(string? sourceIdentifier, Guid? expectedInvoiceId = null)
    {
        const int guidLength = 36;
        var value = sourceIdentifier?.Trim() ?? string.Empty;
        return value.Length > guidLength + 1 &&
               value[guidLength] == '-' &&
               Guid.TryParseExact(value[..guidLength], "D", out var parsedInvoiceId) &&
               (!expectedInvoiceId.HasValue || expectedInvoiceId.Value == Guid.Empty || parsedInvoiceId == expectedInvoiceId.Value);
    }

    /// <summary>
    /// The invoice of a source identifier. Earlier versions sent only the invoice ID.
    /// </summary>
    private static Guid? ReadSourceIdentifier(string? sourceIdentifier)
    {
        const int guidLength = 36;
        var value = sourceIdentifier?.Trim() ?? string.Empty;
        if (Guid.TryParse(value, out var invoiceId))
        {
            return invoiceId;
        }

        return value.Length > guidLength && value[guidLength] == '-' && Guid.TryParseExact(value[..guidLength], "D", out invoiceId)
            ? invoiceId
            : null;
    }

    private static Guid? ExtractInvoiceId(
        List<ShopPayNoteAttribute>? noteAttributes,
        string? sourceIdentifier,
        string? checkoutToken)
    {
        if (noteAttributes is { Count: > 0 })
        {
            foreach (var attr in noteAttributes)
            {
                if (string.IsNullOrWhiteSpace(attr.Name) || string.IsNullOrWhiteSpace(attr.Value))
                {
                    continue;
                }

                var normalizedName = attr.Name.Trim();
                if ((string.Equals(normalizedName, "invoiceId", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(normalizedName, "invoice_id", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(normalizedName, "source_identifier", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(normalizedName, "merchello_invoice_id", StringComparison.OrdinalIgnoreCase)) &&
                    ReadSourceIdentifier(attr.Value) is { } noteInvoiceId)
                {
                    return noteInvoiceId;
                }
            }
        }

        if (ReadSourceIdentifier(sourceIdentifier) is { } sourceInvoiceId)
        {
            return sourceInvoiceId;
        }

        if (!string.IsNullOrWhiteSpace(checkoutToken) &&
            Guid.TryParse(checkoutToken.Trim(), out var parsedTokenGuid))
        {
            return parsedTokenGuid;
        }

        return null;
    }

    // =====================================================
    // GraphQL & HTTP Helpers
    // =====================================================

    private HttpClient GetHttpClient() =>
        httpClientFactory?.CreateClient("ShopPay") ?? FallbackHttpClient.Value;

    private static string BuildStorefrontGraphQlUrl(ShopPayConfig config) =>
        $"https://{config.ShopDomain}/api/{Uri.EscapeDataString(config.ApiVersion)}/graphql.json";

    private static string BuildAdminGraphQlUrl(ShopPayConfig config) =>
        $"https://{config.ShopDomain}/admin/api/{Uri.EscapeDataString(config.ApiVersion)}/graphql.json";

    private async Task<(bool Success, JsonDocument? Document, string? ErrorMessage, string? ErrorCode)> SendGraphQlAsync(
        string endpointUrl,
        string accessTokenHeaderName,
        string accessToken,
        ShopPayGraphQlRequest graphQlRequest,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(graphQlRequest, ShopPayJsonOptions.GraphQl);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpointUrl);
        httpRequest.Headers.TryAddWithoutValidation(accessTokenHeaderName, accessToken);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            httpRequest.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey.Trim());
        }

        httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var response = await GetHttpClient().SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Shopify GraphQL request to {Url} failed: {StatusCode} - {Response}",
                endpointUrl, response.StatusCode, responseBody);
            return (false, null, $"Shopify API request failed with status {(int)response.StatusCode}.", ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(responseBody);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid JSON returned by Shopify GraphQL API.");
            return (false, null, "Invalid JSON returned by Shopify API.", InvalidResponseCode);
        }

        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("errors", out var errorsElement) &&
            errorsElement.ValueKind == JsonValueKind.Array &&
            errorsElement.GetArrayLength() > 0)
        {
            var firstError = errorsElement[0];
            var errorMsg = GetStringProperty(firstError, "message") ?? "Shopify GraphQL error.";
            string? errorCode = null;
            if (TryGetObjectProperty(firstError, "extensions", out var extensionsElement))
            {
                errorCode = GetStringProperty(extensionsElement, "code");
            }

            doc.Dispose();
            return (false, null, errorMsg, errorCode);
        }

        return (true, doc, null, null);
    }

    private static object BuildPaymentRequestInput(
        string formattedAmount,
        string currency,
        string label,
        string locale,
        string? paymentMethod) =>
        new
        {
            locale = NormalizeLocale(locale),
            presentmentCurrency = currency,
            // One-time token from the paymentconfirmationrequested event
            paymentMethod = string.IsNullOrWhiteSpace(paymentMethod) ? null : paymentMethod.Trim(),
            subtotal = new { amount = formattedAmount, currencyCode = currency },
            total = new { amount = formattedAmount, currencyCode = currency },
            lineItems = new[]
            {
                new
                {
                    label,
                    quantity = 1,
                    finalItemPrice = new { amount = formattedAmount, currencyCode = currency },
                    finalLinePrice = new { amount = formattedAmount, currencyCode = currency }
                }
            }
        };

    internal static string NormalizeLocale(string? rawLocale)
    {
        if (string.IsNullOrWhiteSpace(rawLocale))
        {
            return "en";
        }

        var normalized = rawLocale.Trim().Replace('_', '-');
        return LocaleRegex().IsMatch(normalized) ? normalized : "en";
    }

    internal static string BuildDeterministicIdempotencyKey(Guid invoiceId, string token)
    {
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
        return $"sp_{invoiceId:N}_{tokenHash[..16]}";
    }

    private string FormatDecimalAmount(decimal amount, string currencyCode)
    {
        var decimals = currencyService?.GetDecimalPlaces(currencyCode) ?? 2;
        var rounded = currencyService is not null
            ? currencyService.Round(amount, currencyCode)
            : Math.Round(amount, decimals, MidpointRounding.AwayFromZero);

        return rounded.ToString($"F{decimals}", CultureInfo.InvariantCulture);
    }

    private static (string? ParentId, string? Gateway, decimal? Amount, string? Currency) ExtractParentTransaction(
        JsonElement orderElement)
    {
        if (!orderElement.TryGetProperty("transactions", out var transactionsElement))
        {
            return (null, null, null, null);
        }

        List<JsonElement> nodes = [];
        if (transactionsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in transactionsElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    nodes.Add(item);
                }
            }
        }
        else if (transactionsElement.ValueKind == JsonValueKind.Object &&
                 transactionsElement.TryGetProperty("edges", out var edgesElement) &&
                 edgesElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var edge in edgesElement.EnumerateArray())
            {
                if (TryGetObjectProperty(edge, "node", out var node))
                {
                    nodes.Add(node);
                }
            }
        }

        JsonElement? selected = null;
        foreach (var node in nodes)
        {
            var kind = GetStringProperty(node, "kind")?.ToUpperInvariant();
            var status = GetStringProperty(node, "status")?.ToUpperInvariant();
            if ((kind is "CAPTURE" or "SALE") && (status is null or "SUCCESS"))
            {
                selected = node;
                break;
            }
        }

        // Fail closed: never fall back to nodes[0] (which could be a failed/voided/refund transaction)
        if (selected is null)
        {
            return (null, null, null, null);
        }

        var parentId = GetStringProperty(selected.Value, "id");
        var gateway = GetStringProperty(selected.Value, "gateway");
        decimal? amount = null;
        string? currency = null;

        if (TryGetObjectProperty(selected.Value, "amountSet", out var amountSet))
        {
            if (TryGetObjectProperty(amountSet, "presentmentMoney", out var presentmentMoney) ||
                TryGetObjectProperty(amountSet, "shopMoney", out presentmentMoney))
            {
                var amtRaw = GetStringProperty(presentmentMoney, "amount");
                if (decimal.TryParse(amtRaw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
                {
                    amount = parsed;
                }

                currency = GetStringProperty(presentmentMoney, "currencyCode");
            }
        }

        return (parentId, gateway, amount, currency);
    }

    /// <summary>
    /// Whether a failed payment submission may still have reached Shopify.
    /// </summary>
    private static bool IsUnknownOutcome(string? errorCode) =>
        errorCode is InvalidResponseCode or "INTERNAL_SERVER_ERROR" or "408" ||
        (int.TryParse(errorCode, NumberStyles.None, CultureInfo.InvariantCulture, out var status) && status >= 500);

    private static bool IsRefundDeclined(JsonElement refundElement)
    {
        if (!TryGetObjectProperty(refundElement, "transactions", out var transactions) ||
            !transactions.TryGetProperty("nodes", out var nodes) ||
            nodes.ValueKind != JsonValueKind.Array ||
            nodes.GetArrayLength() == 0)
        {
            return false;
        }

        return nodes.EnumerateArray().All(node => GetStringProperty(node, "status") is "FAILURE" or "ERROR");
    }

    private static decimal? ExtractRefundedAmount(JsonElement refundElement)
    {
        if (!TryGetObjectProperty(refundElement, "totalRefundedSet", out var totalSet))
        {
            return null;
        }

        if (TryGetObjectProperty(totalSet, "presentmentMoney", out var money) ||
            TryGetObjectProperty(totalSet, "shopMoney", out money))
        {
            var raw = GetStringProperty(money, "amount");
            if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static bool TryExtractUserError(JsonElement container, out string message, out string? code)
    {
        if (container.TryGetProperty("userErrors", out var userErrors) &&
            userErrors.ValueKind == JsonValueKind.Array &&
            userErrors.GetArrayLength() > 0)
        {
            var first = userErrors[0];
            message = GetStringProperty(first, "message") ?? "Shopify returned a validation error.";
            code = GetStringProperty(first, "code");
            return true;
        }

        message = string.Empty;
        code = null;
        return false;
    }

    private static bool TryGetObjectProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out value) &&
            value.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static string? GetStringProperty(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static string? ExtractJsonIdString(JsonElement? element) =>
        element switch
        {
            { ValueKind: JsonValueKind.String } s => s.GetString(),
            { ValueKind: JsonValueKind.Number } n => n.GetRawText(),
            _ => null
        };

    private static string? TryReadTopLevelString(string json, string propertyName)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return GetStringProperty(doc.RootElement, propertyName);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? NormalizeShopDomain(string? rawDomain)
    {
        if (string.IsNullOrWhiteSpace(rawDomain))
        {
            return null;
        }

        var trimmed = rawDomain.Trim();
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["https://".Length..];
        }
        else if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["http://".Length..];
        }

        trimmed = trimmed.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(trimmed) ||
            trimmed.Length > 253 ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains('@') ||
            trimmed.Contains(':') ||
            trimmed.Contains('?') ||
            trimmed.Contains('#') ||
            trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c > 0x7F))
        {
            return null;
        }

        var host = trimmed.ToLowerInvariant();

        if (IPAddress.TryParse(host, out _) ||
            IPAddress.TryParse(host.Trim('[', ']'), out _))
        {
            return null;
        }

        if (Uri.CheckHostName(host) != UriHostNameType.Dns)
        {
            return null;
        }

        if (!host.Contains('.') || host.StartsWith('.') || host.EndsWith('.'))
        {
            return null;
        }

        if (UrlSecurityValidator.IsLocalHostName(host))
        {
            return null;
        }

        var labels = host.Split('.');
        if (labels.Length < 3 || !host.EndsWith(".myshopify.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 ||
                label[0] == '-' ||
                label[^1] == '-')
            {
                return null;
            }

            foreach (var ch in label)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch != '-')
                {
                    return null;
                }
            }
        }

        var tld = labels[^1];
        if (tld.Length < 2 || tld.All(char.IsAsciiDigit))
        {
            return null;
        }

        return host;
    }

    private static string ComputeHmacBase64(string secret, string payload)
    {
        var hash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(payload));
        return Convert.ToBase64String(hash);
    }

    private static bool IsSkipValidation(IDictionary<string, string> headers) =>
        TryGetHeader(headers, "X-Merchello-Skip-Validation", out var skipValue) &&
        string.Equals(skipValue.Trim(), "true", StringComparison.OrdinalIgnoreCase);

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
}
