using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.Pay.API;
using Amazon.Pay.API.Types;
using Amazon.Pay.API.WebStore;
using Amazon.Pay.API.WebStore.Charge;
using Amazon.Pay.API.WebStore.CheckoutSession;
using Amazon.Pay.API.WebStore.Dispute;
using Amazon.Pay.API.WebStore.Interfaces;
using Amazon.Pay.API.WebStore.Refund;
using Amazon.Pay.API.WebStore.Types;
using AmazonEnvironment = Amazon.Pay.API.Types.Environment;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using MerchelloAddress = Merchello.Core.Locality.Models.Address;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.AmazonPay.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Providers.AmazonPay;

/// <summary>
/// Amazon Pay payment provider using Amazon Pay API v2 (Checkout Session, Charges, Refunds, and AWS SNS IPNs).
/// Implements a redirect-based end-of-checkout flow with full capture, void, refund, and IPN support.
/// </summary>
/// <remarks>
/// Configuration required:
/// - publicKeyId: Amazon Pay public key ID (SANDBOX-* or LIVE-*)
/// - privateKey: Amazon Pay private key (PEM)
/// - storeId: Amazon Pay store ID
/// - region: Region (NA/EU/JP)
/// - captureMode: automatic (default, AuthorizeWithCapture) or manual (Authorize)
///
/// Webhook endpoint: /umbraco/merchello/webhooks/payments/amazonpay
/// </remarks>
public partial class AmazonPayPaymentProvider : PaymentProviderBase
{
    private const string ProviderAlias = "amazonpay";
    private const string MethodAlias = "amazonpay";
    private const int MaxCachedSigningCerts = 32;
    private static readonly TimeSpan MaxWebhookTimestampSkew = TimeSpan.FromMinutes(15);

    // SNS signs the original publish time, and Amazon Pay retries a timed-out IPN hourly for 3 hours
    private static readonly TimeSpan MaxWebhookAge = TimeSpan.FromHours(4);

    private static readonly JsonSerializerOptions WebhookJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly Lazy<HttpClient> FallbackHttpClient = new(() =>
        new HttpClient(UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli))
        {
            Timeout = TimeSpan.FromSeconds(15)
        });

    private static readonly ConcurrentDictionary<string, byte[]> SigningCertCache = new(StringComparer.Ordinal);

    private readonly ILogger<AmazonPayPaymentProvider> _logger;
    private readonly ICurrencyService? _currencyService;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly IServiceScopeFactory? _serviceScopeFactory;
    private readonly IInvoiceService? _invoiceService;

    private sealed record AmazonPayConfig(
        string PublicKeyId,
        string PrivateKey,
        string StoreId,
        Region Region,
        string CaptureMode,
        bool IsTestMode,
        ApiConfiguration ApiConfiguration,
        string? SnsTopicArn = null)
    {
        public bool IsManualCapture => string.Equals(CaptureMode, "manual", StringComparison.OrdinalIgnoreCase);
    }

    private volatile AmazonPayConfig? _config;

    /// <summary>
    /// Optional internal test seam for instantiating mocked <see cref="IWebStoreClient"/> instances.
    /// </summary>
    internal Func<ApiConfiguration, IWebStoreClient>? WebStoreClientFactory { get; set; }

    [GeneratedRegex(@"^https://sns\.[a-z0-9-]+\.amazonaws\.com(\.cn)?/[A-Za-z0-9/_\.\-]+\.pem$", RegexOptions.CultureInvariant)]
    private static partial Regex SnsSigningCertUrlRegex();

    [ActivatorUtilitiesConstructor]
    public AmazonPayPaymentProvider(
        ILogger<AmazonPayPaymentProvider> logger,
        ICurrencyService? currencyService = null,
        IHttpClientFactory? httpClientFactory = null,
        IServiceScopeFactory? serviceScopeFactory = null)
    {
        _logger = logger;
        _currencyService = currencyService;
        _httpClientFactory = httpClientFactory;
        _serviceScopeFactory = serviceScopeFactory;
    }

    public AmazonPayPaymentProvider(
        IInvoiceService invoiceService,
        ILogger<AmazonPayPaymentProvider> logger,
        ICurrencyService? currencyService = null,
        IHttpClientFactory? httpClientFactory = null,
        IServiceScopeFactory? serviceScopeFactory = null)
    {
        _invoiceService = invoiceService;
        _logger = logger;
        _currencyService = currencyService;
        _httpClientFactory = httpClientFactory;
        _serviceScopeFactory = serviceScopeFactory;
    }

    /// <summary>
    /// Whether the provider is configured in test mode.
    /// </summary>
    public bool IsTestMode => _config?.IsTestMode ?? Configuration?.IsTestMode ?? true;

    /// <inheritdoc />
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Amazon Pay",
        Icon = "icon-amazon",
        IconHtml = ProviderBrandLogoCatalog.AmazonPay,
        Description = "Accept payments via Amazon Pay using the buyer's Amazon account. Supports auth & capture, refunds, and IPN webhooks.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsRefundIdempotency = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## Amazon Pay Setup Instructions

            ### 1. Create an Amazon Pay Merchant Account
            1. Sign up at the Amazon Pay developer portal
            2. Create a new web store in your Amazon Pay account

            ### 2. Generate API Keys
            1. In Seller Central, generate a **Public Key ID** (`SANDBOX-...` for test mode, `LIVE-...` for production) and **Private Key** (PEM)
            2. Copy the **Store ID** (`amzn1.application-oa2-client...`) for your web store

            ### 3. Configure Merchello
            1. Enter your Public Key ID, Private Key (PEM), Store ID, Region (`NA`, `EU`, or `JP`), and Capture Mode
            2. Enable **Test Mode** for Sandbox credentials (`SANDBOX-` keys)
            3. Uncheck **Test Mode** when using Production credentials (`LIVE-` keys)

            ### 4. Configure Return URL & IPN Webhooks
            1. Ensure your Amazon Pay web store allows the return URL:
               ```
               https://your-site.com/checkout/return
               ```
            2. Configure your Amazon Pay Instant Payment Notification (IPN) endpoint in Seller Central (Settings → Integration Settings):
               ```
               https://your-site.com/umbraco/merchello/webhooks/payments/amazonpay
               ```
            3. When AWS SNS sends a `SubscriptionConfirmation`, confirm the subscription URL logged by Merchello
            """
    };

    /// <inheritdoc />
    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = MethodAlias,
            DisplayName = "Amazon Pay",
            Icon = "icon-amazon",
            IconHtml = ProviderBrandLogoCatalog.AmazonPay,
            CheckoutIconHtml = ProviderBrandLogoCatalog.AmazonPay,
            Description = "Pay securely using your Amazon account.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            DefaultSortOrder = 50,
            MethodType = PaymentMethodTypes.AmazonPay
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
                Key = "publicKeyId",
                Label = "Public Key ID",
                Description = "Amazon Pay Public Key ID (SANDBOX-... in Test Mode, LIVE-... in Production)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "SANDBOX-... or LIVE-..."
            },
            new()
            {
                Key = "privateKey",
                Label = "Private Key (PEM)",
                Description = "Amazon Pay Private Key in PEM format",
                FieldType = ConfigurationFieldType.Textarea,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "-----BEGIN PRIVATE KEY-----"
            },
            new()
            {
                Key = "storeId",
                Label = "Store ID",
                Description = "Amazon Pay Store ID",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "amzn1.application-oa2-client..."
            },
            new()
            {
                Key = "region",
                Label = "Region",
                Description = "Amazon Pay region for your merchant account",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = true,
                DefaultValue = "NA",
                Options =
                [
                    new SelectOption { Value = "NA", Label = "North America" },
                    new SelectOption { Value = "EU", Label = "Europe" },
                    new SelectOption { Value = "JP", Label = "Japan" }
                ]
            },
            new()
            {
                Key = "captureMode",
                Label = "Capture Mode",
                Description = "Authorize and capture immediately, or authorize now and capture manually later",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "automatic",
                Options =
                [
                    new SelectOption { Value = "automatic", Label = "Automatic (Authorize & Capture)" },
                    new SelectOption { Value = "manual", Label = "Manual (Authorize Only)" }
                ]
            },
            new()
            {
                Key = "snsTopicArn",
                Label = "SNS Topic ARN",
                Description = "Optional AWS SNS Topic ARN expected on incoming Amazon Pay IPN webhooks. When set, notifications from any other TopicArn are rejected.",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "arn:aws:sns:us-east-1:123456789012:amazon-pay-ipn"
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

        var publicKeyId = configuration.GetValue("publicKeyId")?.Trim();
        var privateKey = NormalizePrivateKey(configuration.GetValue("privateKey"));
        var storeId = configuration.GetValue("storeId")?.Trim();
        var region = ParseRegion(configuration.GetValue("region"));
        var captureMode = configuration.GetValue("captureMode")?.Trim();
        var snsTopicArn = configuration.GetValue("snsTopicArn")?.Trim();
        if (string.IsNullOrWhiteSpace(captureMode))
        {
            captureMode = "automatic";
        }

        if (string.IsNullOrWhiteSpace(publicKeyId) ||
            string.IsNullOrWhiteSpace(privateKey) ||
            string.IsNullOrWhiteSpace(storeId))
        {
            _config = null;
            return;
        }

        try
        {
            var apiConfig = new ApiConfiguration(
                environment: configuration.IsTestMode ? AmazonEnvironment.Sandbox : AmazonEnvironment.Live,
                publicKeyId: publicKeyId,
                privateKey: privateKey,
                region: region,
                algorithm: AmazonSignatureAlgorithm.V2);

            _config = new AmazonPayConfig(
                PublicKeyId: publicKeyId,
                PrivateKey: privateKey,
                StoreId: storeId,
                Region: region,
                CaptureMode: captureMode,
                IsTestMode: configuration.IsTestMode,
                ApiConfiguration: apiConfig,
                SnsTopicArn: string.IsNullOrWhiteSpace(snsTopicArn) ? null : snsTopicArn);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Amazon Pay configuration failed: invalid private key PEM or API settings. Provider marked unconfigured.");
            _config = null;
        }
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
        if (config is null)
        {
            return PaymentSessionResult.Failed("Amazon Pay is not configured. Please add your API credentials.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
        }

        if (!TryParseCurrency(request.Currency, out var currency))
        {
            return PaymentSessionResult.Failed($"Unsupported currency for Amazon Pay: {request.Currency}");
        }

        if (!IsCurrencySupportedForRegion(config.Region, currency))
        {
            return PaymentSessionResult.Failed(
                $"Currency '{currency}' is not supported for Amazon Pay region '{config.Region}'.");
        }

        try
        {
            var roundedAmount = RoundAmount(request.Amount, currency.ToString());
            if (roundedAmount <= 0m)
            {
                return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
            }

            var returnUrl = BuildReturnUrl(request.ReturnUrl, request.InvoiceId, ProviderAlias, MethodAlias);
            var cancelUrl = BuildReturnUrl(request.CancelUrl, request.InvoiceId, ProviderAlias, MethodAlias);

            // Use parameterless ctor so CheckoutReviewReturnUrl remains null (mutually exclusive with CheckoutMode.ProcessOrder)
            var createRequest = new CreateCheckoutSessionRequest
            {
                StoreId = config.StoreId
            };
            createRequest.WebCheckoutDetails.CheckoutMode = CheckoutMode.ProcessOrder;
            createRequest.WebCheckoutDetails.CheckoutReviewReturnUrl = null;
            createRequest.WebCheckoutDetails.CheckoutResultReturnUrl = returnUrl;
            createRequest.WebCheckoutDetails.CheckoutCancelUrl = cancelUrl;

            createRequest.PaymentDetails.PaymentIntent = config.IsManualCapture
                ? PaymentIntent.Authorize
                : PaymentIntent.AuthorizeWithCapture;
            createRequest.PaymentDetails.PresentmentCurrency = currency;
            createRequest.PaymentDetails.ChargeAmount.Amount = roundedAmount;
            createRequest.PaymentDetails.ChargeAmount.CurrencyCode = currency;

            var invoice = await GetInvoiceAsync(request.InvoiceId, cancellationToken);
            var shippingAddress = invoice?.ShippingAddress;
            if (shippingAddress is not null && IsAddressUsable(shippingAddress))
            {
                ApplyAddressDetails(createRequest.AddressDetails, shippingAddress);
            }

            createRequest.MerchantMetadata.MerchantReferenceId = Truncate(request.InvoiceId.ToString(), 255);
            createRequest.MerchantMetadata.NoteToBuyer = Truncate(request.Description, 255);

            var headers = new Dictionary<string, string>
            {
                ["x-amz-pay-idempotency-key"] = BuildAmazonPayIdempotencyKey(
                    request.Metadata?.GetValueOrDefault("idempotencyKey"))
            };

            var client = CreateClient(config);
            var response = await Task.Run(
                () => client.CreateCheckoutSession(createRequest, headers),
                cancellationToken);

            if (!response.Success)
            {
                var safeReason = ExtractSafeErrorSummary(response.RawResponse);
                _logger.LogWarning(
                    "Amazon Pay CreateCheckoutSession failed for invoice {InvoiceId}: HTTP {Status}, RequestId {RequestId}, Reason: {Reason}",
                    request.InvoiceId,
                    response.Status,
                    response.RequestId,
                    safeReason);
                return PaymentSessionResult.Failed(
                    string.IsNullOrWhiteSpace(safeReason)
                        ? $"Failed to create Amazon Pay checkout session (HTTP {response.Status})."
                        : $"Failed to create Amazon Pay checkout session: {safeReason}");
            }

            var redirectUrl = response.WebCheckoutDetails?.AmazonPayRedirectUrl;
            if (string.IsNullOrWhiteSpace(redirectUrl))
            {
                _logger.LogWarning(
                    "Amazon Pay CreateCheckoutSession returned no redirect URL for invoice {InvoiceId} (SessionId {SessionId}, HTTP {Status}).",
                    request.InvoiceId,
                    response.CheckoutSessionId,
                    response.Status);
                return PaymentSessionResult.Failed(
                    "Amazon Pay did not return a redirect URL. Check required fields (store ID, amount, return URL, and address details).");
            }

            return PaymentSessionResult.Redirect(redirectUrl, response.CheckoutSessionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Amazon Pay payment session creation failed for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed($"Amazon Pay error: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is null)
        {
            return PaymentResult.Failed("Amazon Pay is not configured.");
        }

        var checkoutSessionId = request.SessionId;
        if (string.IsNullOrWhiteSpace(checkoutSessionId))
        {
            checkoutSessionId = request.RedirectParams?.GetValueOrDefault("checkoutSessionId")
                ?? request.RedirectParams?.GetValueOrDefault("amazonCheckoutSessionId");
        }

        if (string.IsNullOrWhiteSpace(checkoutSessionId))
        {
            return PaymentResult.Failed("Amazon Pay checkout session ID is required.");
        }

        if (!TryParseCurrency(request.CurrencyCode, out var currency))
        {
            return PaymentResult.Failed($"Unsupported currency for Amazon Pay: {request.CurrencyCode}");
        }

        if (!IsCurrencySupportedForRegion(config.Region, currency))
        {
            return PaymentResult.Failed(
                $"Currency '{currency}' is not supported for Amazon Pay region '{config.Region}'.");
        }

        var rawAmount = request.Amount ?? 0m;
        var amount = RoundAmount(rawAmount, currency.ToString());
        if (amount <= 0m)
        {
            return PaymentResult.Failed("Payment amount is required.");
        }

        try
        {
            var client = CreateClient(config);
            var completeRequest = new CompleteCheckoutSessionRequest(amount, currency);
            var completeResponse = await Task.Run(
                () => client.CompleteCheckoutSession(checkoutSessionId, completeRequest),
                cancellationToken);

            if (!completeResponse.Success && MayBeCompleted(completeResponse))
            {
                // Amazon charges at the first completion, and a session tells afterwards how that went
                var session = await Task.Run(() => client.GetCheckoutSession(checkoutSessionId), cancellationToken);
                switch (session?.Success == true ? session.StatusDetails?.State?.Trim().ToLowerInvariant() : null)
                {
                    case "completed":
                        var reference = await FindMerchantReferenceAsync(client, session!, cancellationToken);
                        if (string.IsNullOrWhiteSpace(reference))
                        {
                            return PaymentMismatch.CreateWithoutReference(isKnownUnpaid: false, session!.ChargeId ?? session.ChargePermissionId);
                        }

                        if (ParseGuidOrNull(reference) != request.InvoiceId)
                        {
                            return PaymentResult.Failed("The Amazon Pay session belongs to another order.", "invoice_mismatch");
                        }

                        completeResponse = session!;
                        break;
                    case "canceled":
                        return PaymentResult.Declined(
                            session!.StatusDetails?.ReasonDescription ?? "Amazon Pay declined the payment.",
                            session.StatusDetails?.ReasonCode);
                    default:
                        return PaymentResult.TransientFailure("Amazon Pay did not say whether the payment was made.");
                }
            }

            if (!completeResponse.Success)
            {
                var safeReason = ExtractSafeErrorSummary(completeResponse.RawResponse);
                _logger.LogWarning(
                    "Amazon Pay CompleteCheckoutSession failed for invoice {InvoiceId}: HTTP {Status}, RequestId {RequestId}, Reason: {Reason}",
                    request.InvoiceId,
                    completeResponse.Status,
                    completeResponse.RequestId,
                    safeReason);
                var errorMessage = string.IsNullOrWhiteSpace(safeReason)
                    ? "Failed to complete Amazon Pay checkout session."
                    : $"Failed to complete Amazon Pay checkout session: {safeReason}";
                return completeResponse.Status is 401 or 403
                    ? PaymentResult.TransientFailure(errorMessage)
                    : PaymentResult.Failed(errorMessage);
            }

            ChargeResponse chargeResponse;

            if (!string.IsNullOrWhiteSpace(completeResponse.ChargeId))
            {
                var existingChargeId = completeResponse.ChargeId;
                chargeResponse = await Task.Run(
                    () => client.GetCharge(existingChargeId),
                    cancellationToken);

                if (!chargeResponse.Success)
                {
                    _logger.LogWarning(
                        "Amazon Pay GetCharge failed for charge {ChargeId}: HTTP {Status}, Reason: {Reason}",
                        existingChargeId,
                        chargeResponse.Status,
                        ExtractSafeErrorSummary(chargeResponse.RawResponse));
                    return PaymentResult.TransientFailure("Failed to retrieve Amazon Pay charge status.");
                }
            }
            else
            {
                var chargePermissionId = completeResponse.ChargePermissionId;
                if (string.IsNullOrWhiteSpace(chargePermissionId))
                {
                    return PaymentResult.TransientFailure("Amazon Pay did not return a charge ID or charge permission ID.");
                }

                var chargeRequest = new CreateChargeRequest(chargePermissionId, amount, currency)
                {
                    CaptureNow = !config.IsManualCapture
                };

                var headers = new Dictionary<string, string>
                {
                    ["x-amz-pay-idempotency-key"] = BuildAmazonPayIdempotencyKey(request.IdempotencyKey ?? checkoutSessionId)
                };

                chargeResponse = await Task.Run(
                    () => client.CreateCharge(chargeRequest, headers),
                    cancellationToken);

                if (!chargeResponse.Success)
                {
                    var safeReason = ExtractSafeErrorSummary(chargeResponse.RawResponse);
                    _logger.LogWarning(
                        "Amazon Pay CreateCharge failed for invoice {InvoiceId}: HTTP {Status}, Reason: {Reason}",
                        request.InvoiceId,
                        chargeResponse.Status,
                        safeReason);
                    var errorMessage = string.IsNullOrWhiteSpace(safeReason)
                        ? "Amazon Pay charge failed."
                        : $"Amazon Pay charge failed: {safeReason}";
                    return IsUnknownOutcome(chargeResponse)
                        ? PaymentResult.TransientFailure(errorMessage)
                        : PaymentResult.Failed(errorMessage);
                }
            }

            var status = chargeResponse.StatusDetails?.State?.Trim().ToLowerInvariant();
            var transactionId = chargeResponse.ChargeId ?? completeResponse.ChargeId ?? checkoutSessionId;

            var reportedCurrency = chargeResponse.CaptureAmount?.CurrencyCode
                ?? chargeResponse.ChargeAmount?.CurrencyCode;
            if (reportedCurrency.HasValue && reportedCurrency.Value != currency)
            {
                return PaymentMismatch.Create(
                    status is not ("declined" or "canceled" or "cancelled" or "nonchargeable"),
                    $"Amazon Pay charge currency ({reportedCurrency.Value}) does not match expected currency ({currency}).",
                    "currency_mismatch",
                    transactionId);
            }

            var chargedAmount = chargeResponse.CaptureAmount?.Amount
                ?? chargeResponse.ChargeAmount?.Amount
                ?? amount;

            return status switch
            {
                "captured" => PaymentResult.Completed(transactionId, chargedAmount),
                "authorized" => PaymentResult.Authorized(transactionId, chargedAmount),
                "pending" or "authorizationinitiated" or "captureinitiated" => PaymentResult.Pending(transactionId, chargedAmount),
                "declined" or "canceled" or "cancelled" or "nonchargeable" => PaymentResult.Declined(
                    chargeResponse.StatusDetails?.ReasonDescription ?? "Amazon Pay declined the charge.",
                    chargeResponse.StatusDetails?.ReasonCode),
                _ => PaymentResult.TransientFailure($"Unexpected Amazon Pay charge state: {chargeResponse.StatusDetails?.State ?? "unknown"}")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The SDK throws for timeouts, lost connections and unreadable responses, none of which rule out a charge
            _logger.LogError(ex, "Amazon Pay payment processing failed for invoice {InvoiceId}", request.InvoiceId);
            return PaymentResult.TransientFailure($"Amazon Pay error: {ex.Message}");
        }
    }

    /// <summary>
    /// The order that a completed session was for. Amazon shows a completed session without merchantMetadata and refers to
    /// the charge permission for it. A charge only has it for recurring payments. See:
    /// https://developer.amazon.com/docs/amazon-pay-api-v2/checkout-session.html#complete-checkout-session
    /// </summary>
    /// <returns>Null when Amazon does not say it.</returns>
    private static async Task<string?> FindMerchantReferenceAsync(
        IWebStoreClient client,
        CheckoutSessionResponse session,
        CancellationToken cancellationToken)
    {
        var reference = session.MerchantMetadata?.MerchantReferenceId;
        if (string.IsNullOrWhiteSpace(reference) && !string.IsNullOrWhiteSpace(session.ChargePermissionId))
        {
            var permission = await Task.Run(() => client.GetChargePermission(session.ChargePermissionId), cancellationToken);
            reference = permission?.Success == true ? permission.MerchantMetadata?.MerchantReferenceId : null;
        }

        if (string.IsNullOrWhiteSpace(reference) && !string.IsNullOrWhiteSpace(session.ChargeId))
        {
            var charge = await Task.Run(() => client.GetCharge(session.ChargeId), cancellationToken);
            reference = charge?.Success == true ? charge.MerchantMetadata?.MerchantReferenceId : null;
        }

        return reference;
    }

    /// <summary>
    /// Whether an unsuccessful SDK response leaves the charge outcome unknown. The SDK reports status 0 once its
    /// own retries of 408, 425, 429 and 5xx responses are exhausted. A refusal after such a retry can be about the retry.
    /// </summary>
    private static bool IsUnknownOutcome(AmazonPayResponse response) =>
        response.Status is 0 or 408 or 425 or 429 or >= 500 || response.Retries > 0;

    /// <summary>
    /// Whether an earlier completion of the session may have gone through. See:
    /// https://developer.amazon.com/docs/amazon-pay-api-v2/checkout-session.html#complete-checkout-session
    /// </summary>
    private static bool MayBeCompleted(CheckoutSessionResponse response) =>
        IsUnknownOutcome(response) ||
        response.RawResponse?.Contains("InvalidCheckoutSessionStatus", StringComparison.OrdinalIgnoreCase) == true;

    // =====================================================
    // Capture, Void & Refunds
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
            return PaymentCaptureResult.Failure("Amazon Pay is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentCaptureResult.Failure("Charge ID is required for Amazon Pay capture.");
        }

        if (amount.HasValue && amount.Value <= 0m)
        {
            return PaymentCaptureResult.Failure("Capture amount must be greater than zero.");
        }

        try
        {
            var client = CreateClient(config);
            Currency resolvedCurrency;
            decimal resolvedAmount;

            if (!amount.HasValue || string.IsNullOrWhiteSpace(currencyCode))
            {
                var existingCharge = await Task.Run(
                    () => client.GetCharge(transactionId.Trim()),
                    cancellationToken);

                if (!existingCharge.Success)
                {
                    var reason = ExtractSafeErrorSummary(existingCharge.RawResponse);
                    _logger.LogWarning(
                        "Amazon Pay GetCharge failed prior to capture for {ChargeId}: HTTP {Status}, Reason: {Reason}",
                        transactionId,
                        existingCharge.Status,
                        reason);
                    return PaymentCaptureResult.Failure(
                        string.IsNullOrWhiteSpace(reason)
                            ? "Failed to retrieve Amazon Pay charge before capture."
                            : $"Failed to retrieve Amazon Pay charge: {reason}");
                }

                if (!string.IsNullOrWhiteSpace(currencyCode))
                {
                    if (!TryParseCurrency(currencyCode, out resolvedCurrency))
                    {
                        return PaymentCaptureResult.Failure($"Unsupported currency for Amazon Pay: {currencyCode}");
                    }
                }
                else
                {
                    var chargeCurrency = existingCharge.ChargeAmount?.CurrencyCode
                        ?? existingCharge.CaptureAmount?.CurrencyCode;
                    if (!chargeCurrency.HasValue)
                    {
                        return PaymentCaptureResult.Failure("Could not determine currency for Amazon Pay capture.");
                    }

                    resolvedCurrency = chargeCurrency.Value;
                }

                if (amount.HasValue)
                {
                    resolvedAmount = amount.Value;
                }
                else
                {
                    var authorizedTotal = existingCharge.ChargeAmount?.Amount ?? 0m;
                    var alreadyCaptured = existingCharge.CaptureAmount?.Amount ?? 0m;
                    resolvedAmount = authorizedTotal - alreadyCaptured;
                }
            }
            else
            {
                if (!TryParseCurrency(currencyCode, out resolvedCurrency))
                {
                    return PaymentCaptureResult.Failure($"Unsupported currency for Amazon Pay: {currencyCode}");
                }

                resolvedAmount = amount.Value;
            }

            if (!IsCurrencySupportedForRegion(config.Region, resolvedCurrency))
            {
                return PaymentCaptureResult.Failure(
                    $"Currency '{resolvedCurrency}' is not supported for Amazon Pay region '{config.Region}'.");
            }

            var roundedAmount = RoundAmount(resolvedAmount, resolvedCurrency.ToString());
            if (roundedAmount <= 0m)
            {
                return PaymentCaptureResult.Failure("Remaining capturable amount must be greater than zero.");
            }

            var captureRequest = new CaptureChargeRequest(roundedAmount, resolvedCurrency);
            var headers = new Dictionary<string, string>
            {
                ["x-amz-pay-idempotency-key"] = BuildAmazonPayIdempotencyKey(request.IdempotencyKey)
            };

            var captureResponse = await Task.Run(
                () => client.CaptureCharge(transactionId.Trim(), captureRequest, headers),
                cancellationToken);

            if (!captureResponse.Success)
            {
                var safeReason = ExtractSafeErrorSummary(captureResponse.RawResponse);
                _logger.LogWarning(
                    "Amazon Pay CaptureCharge failed for {ChargeId}: HTTP {Status}, RequestId {RequestId}, Reason: {Reason}",
                    transactionId,
                    captureResponse.Status,
                    captureResponse.RequestId,
                    safeReason);
                var message = string.IsNullOrWhiteSpace(safeReason)
                    ? $"Amazon Pay capture failed (HTTP {captureResponse.Status})."
                    : $"Amazon Pay capture failed: {safeReason}";
                return IsUnknownOutcome(captureResponse)
                    ? CaptureFailure.Unclear(message)
                    : CaptureFailure.FromStatus(captureResponse.Status, message);
            }

            var state = captureResponse.StatusDetails?.State?.Trim().ToLowerInvariant();
            if (state is "declined" or "canceled" or "cancelled")
            {
                return PaymentCaptureResult.Failure(
                    captureResponse.StatusDetails?.ReasonDescription ?? $"Amazon Pay capture {state}.",
                    captureResponse.StatusDetails?.ReasonCode);
            }

            if (state is "captureinitiated" or "pending")
            {
                return PaymentCaptureResult.Pending(
                    transactionId: captureResponse.ChargeId ?? transactionId.Trim(),
                    amount: captureResponse.CaptureAmount?.Amount ?? roundedAmount);
            }

            if (state is { Length: > 0 } and not ("captured" or "completed"))
            {
                return CaptureFailure.Unclear($"Unexpected Amazon Pay charge state: {captureResponse.StatusDetails?.State}.");
            }

            return PaymentCaptureResult.Successful(
                transactionId: captureResponse.ChargeId ?? transactionId.Trim(),
                amount: captureResponse.CaptureAmount?.Amount ?? roundedAmount);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error capturing Amazon Pay charge {ChargeId}", transactionId);
            return CaptureFailure.FromException(ex, $"Amazon Pay capture error: {ex.Message}");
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
            return PaymentVoidResult.Failure("Amazon Pay is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentVoidResult.Failure("Charge ID is required to cancel an Amazon Pay authorization.");
        }

        try
        {
            var client = CreateClient(config);
            var cancelRequest = new CancelChargeRequest("Cancelled by merchant");
            var cancelResponse = await Task.Run(
                () => client.CancelCharge(transactionId.Trim(), cancelRequest),
                cancellationToken);

            if (!cancelResponse.Success)
            {
                var safeReason = ExtractSafeErrorSummary(cancelResponse.RawResponse);
                _logger.LogWarning(
                    "Amazon Pay CancelCharge failed for {ChargeId}: HTTP {Status}, RequestId {RequestId}, Reason: {Reason}",
                    transactionId,
                    cancelResponse.Status,
                    cancelResponse.RequestId,
                    safeReason);
                return PaymentVoidResult.Failure(
                    string.IsNullOrWhiteSpace(safeReason)
                        ? $"Amazon Pay void failed (HTTP {cancelResponse.Status})."
                        : $"Amazon Pay void failed: {safeReason}");
            }

            return PaymentVoidResult.Successful(cancelResponse.ChargeId ?? transactionId.Trim());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error voiding Amazon Pay charge {ChargeId}", transactionId);
            return PaymentVoidResult.Failure($"Amazon Pay void error: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public override async Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is null)
        {
            return RefundResult.Refused("Amazon Pay is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Refused("Charge ID is required for Amazon Pay refund.");
        }

        if (request.Amount.HasValue && request.Amount.Value <= 0m)
        {
            return RefundResult.Refused("Refund amount must be greater than zero.");
        }

        var isSent = false;
        try
        {
            var client = CreateClient(config);
            var chargeId = request.TransactionId.Trim();
            Currency resolvedCurrency;
            decimal resolvedAmount;

            if (!request.Amount.HasValue || string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                var existingCharge = await Task.Run(
                    () => client.GetCharge(chargeId),
                    cancellationToken);

                if (!existingCharge.Success)
                {
                    var reason = ExtractSafeErrorSummary(existingCharge.RawResponse);
                    _logger.LogWarning(
                        "Amazon Pay GetCharge failed prior to refund for {ChargeId}: HTTP {Status}, Reason: {Reason}",
                        chargeId,
                        existingCharge.Status,
                        reason);
                    return RefundResult.Refused(
                        string.IsNullOrWhiteSpace(reason)
                            ? "Failed to retrieve Amazon Pay charge before refund."
                            : $"Failed to retrieve Amazon Pay charge: {reason}");
                }

                if (!string.IsNullOrWhiteSpace(request.CurrencyCode))
                {
                    if (!TryParseCurrency(request.CurrencyCode, out resolvedCurrency))
                    {
                        return RefundResult.Refused($"Unsupported currency for Amazon Pay: {request.CurrencyCode}");
                    }
                }
                else
                {
                    var chargeCurrency = existingCharge.CaptureAmount?.CurrencyCode
                        ?? existingCharge.ChargeAmount?.CurrencyCode;
                    if (!chargeCurrency.HasValue)
                    {
                        return RefundResult.Refused("Could not determine currency for Amazon Pay refund.");
                    }

                    resolvedCurrency = chargeCurrency.Value;
                }

                if (request.Amount.HasValue)
                {
                    resolvedAmount = request.Amount.Value;
                }
                else
                {
                    var capturedTotal = existingCharge.CaptureAmount?.Amount
                        ?? existingCharge.ChargeAmount?.Amount
                        ?? 0m;
                    var alreadyRefunded = existingCharge.RefundedAmount?.Amount ?? 0m;
                    resolvedAmount = capturedTotal - alreadyRefunded;
                }
            }
            else
            {
                if (!TryParseCurrency(request.CurrencyCode, out resolvedCurrency))
                {
                    return RefundResult.Refused($"Unsupported currency for Amazon Pay: {request.CurrencyCode}");
                }

                resolvedAmount = request.Amount.Value;
            }

            if (!IsCurrencySupportedForRegion(config.Region, resolvedCurrency))
            {
                return RefundResult.Refused(
                    $"Currency '{resolvedCurrency}' is not supported for Amazon Pay region '{config.Region}'.");
            }

            var roundedAmount = RoundAmount(resolvedAmount, resolvedCurrency.ToString());
            if (roundedAmount <= 0m)
            {
                return RefundResult.Refused("Remaining refundable amount must be greater than zero.");
            }

            var refundRequest = new CreateRefundRequest(chargeId, roundedAmount, resolvedCurrency);
            var softDescriptor = SanitizeSoftDescriptor(request.Reason);
            if (!string.IsNullOrWhiteSpace(softDescriptor))
            {
                refundRequest.SoftDescriptor = softDescriptor;
            }

            var headers = new Dictionary<string, string>
            {
                ["x-amz-pay-idempotency-key"] = BuildAmazonPayIdempotencyKey(request.IdempotencyKey)
            };

            isSent = true;
            var refundResponse = await Task.Run(
                () => client.CreateRefund(refundRequest, headers),
                cancellationToken);

            if (!refundResponse.Success)
            {
                var safeReason = ExtractSafeErrorSummary(refundResponse.RawResponse);
                _logger.LogWarning(
                    "Amazon Pay CreateRefund failed for {ChargeId}: HTTP {Status}, RequestId {RequestId}, Reason: {Reason}",
                    chargeId,
                    refundResponse.Status,
                    refundResponse.RequestId,
                    safeReason);
                return RefundFailure.FromStatus(
                    refundResponse.Status,
                    string.IsNullOrWhiteSpace(safeReason)
                        ? $"Amazon Pay refund failed (HTTP {refundResponse.Status})."
                        : $"Amazon Pay refund failed: {safeReason}");
            }

            var state = refundResponse.StatusDetails?.State?.Trim().ToLowerInvariant();
            if (state == "declined")
            {
                return RefundResult.Refused(
                    refundResponse.StatusDetails?.ReasonDescription ?? "Amazon Pay declined the refund.",
                    refundResponse.StatusDetails?.ReasonCode);
            }

            return RefundResult.Successful(
                refundTransactionId: refundResponse.RefundId ?? $"{chargeId}-refund",
                amount: refundResponse.RefundAmount?.Amount ?? roundedAmount);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error refunding Amazon Pay charge {ChargeId}", request.TransactionId);
            return RefundFailure.FromException(ex, $"Amazon Pay refund error: {ex.Message}", isSent);
        }
    }

    // =====================================================
    // Webhooks (AWS SNS IPN)
    // =====================================================

    /// <inheritdoc />
    public override async Task<bool> ValidateWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is null)
        {
            _logger.LogWarning("Amazon Pay SNS webhook validation failed: provider is not configured.");
            return false;
        }

        if (IsSkipValidation(headers) && config.IsTestMode)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        AmazonPaySnsEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<AmazonPaySnsEnvelope>(payload, WebhookJsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Amazon Pay SNS webhook validation failed: invalid JSON payload.");
            return false;
        }

        if (envelope is null ||
            string.IsNullOrWhiteSpace(envelope.Signature) ||
            string.IsNullOrWhiteSpace(envelope.SigningCertUrl))
        {
            _logger.LogWarning("Amazon Pay SNS webhook validation failed: missing required SNS envelope fields.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(envelope.TopicArn) ||
            !envelope.TopicArn.Trim().StartsWith("arn:aws:sns:", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Amazon Pay SNS webhook validation failed: missing or invalid TopicArn.");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(config.SnsTopicArn) &&
            !string.Equals(envelope.TopicArn.Trim(), config.SnsTopicArn, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "Amazon Pay SNS webhook validation failed: TopicArn '{Actual}' does not match configured SnsTopicArn.",
                envelope.TopicArn);
            return false;
        }

        if (string.IsNullOrWhiteSpace(envelope.Timestamp) ||
            !DateTimeOffset.TryParse(
                envelope.Timestamp.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var envelopeTimestamp))
        {
            _logger.LogWarning("Amazon Pay SNS webhook validation failed: missing or unparseable Timestamp.");
            return false;
        }

        var envelopeAge = DateTimeOffset.UtcNow - envelopeTimestamp;
        if (envelopeAge > MaxWebhookAge || envelopeAge < -MaxWebhookTimestampSkew)
        {
            _logger.LogWarning(
                "Amazon Pay SNS webhook validation failed: Timestamp '{Timestamp}' is outside the accepted delivery window.",
                envelope.Timestamp);
            return false;
        }

        if (!IsValidSnsSigningCertUrl(envelope.SigningCertUrl))
        {
            _logger.LogWarning(
                "Amazon Pay SNS webhook validation rejected untrusted SigningCertURL: {SigningCertUrl}",
                envelope.SigningCertUrl);
            return false;
        }

        var hashAlgorithm = envelope.SignatureVersion?.Trim() switch
        {
            "2" => HashAlgorithmName.SHA256,
            "1" => HashAlgorithmName.SHA1,
            _ => default
        };

        if (hashAlgorithm == default)
        {
            _logger.LogWarning(
                "Amazon Pay SNS webhook validation failed: unsupported SignatureVersion '{Version}'.",
                envelope.SignatureVersion);
            return false;
        }

        var canonicalString = BuildSnsCanonicalString(envelope);
        if (string.IsNullOrEmpty(canonicalString))
        {
            _logger.LogWarning(
                "Amazon Pay SNS webhook validation failed: could not construct canonical string for SNS Type '{Type}'.",
                envelope.Type);
            return false;
        }

        byte[] signatureBytes;
        try
        {
            signatureBytes = Convert.FromBase64String(envelope.Signature.Trim());
        }
        catch (FormatException)
        {
            _logger.LogWarning("Amazon Pay SNS webhook validation failed: malformed Base64 signature.");
            return false;
        }

        // Outside the try: a certificate that can't be downloaded says nothing about the signature, and rejecting
        // the message as invalid would stop Amazon from sending it again.
        var certBytes = await GetSnsSigningCertificateBytesAsync(envelope.SigningCertUrl, cancellationToken);

        try
        {
            using var cert = X509CertificateLoader.LoadCertificate(certBytes);
            var nowUtc = DateTime.UtcNow;
            if (nowUtc < cert.NotBefore.ToUniversalTime() || nowUtc > cert.NotAfter.ToUniversalTime())
            {
                _logger.LogWarning("Amazon Pay SNS signing certificate is outside its validity window.");
                return false;
            }

            using var rsa = cert.GetRSAPublicKey();
            if (rsa is null)
            {
                _logger.LogWarning("Amazon Pay SNS signing certificate does not contain an RSA public key.");
                return false;
            }

            var isValid = rsa.VerifyData(
                Encoding.UTF8.GetBytes(canonicalString),
                signatureBytes,
                hashAlgorithm,
                RSASignaturePadding.Pkcs1);

            if (!isValid)
            {
                _logger.LogWarning("Amazon Pay SNS webhook signature verification failed.");
            }

            return isValid;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Amazon Pay SNS webhook signature verification threw an exception.");
            return false;
        }
    }

    /// <inheritdoc />
    public override async Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return WebhookProcessingResult.Failure("Amazon Pay webhook payload is empty.");
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<AmazonPaySnsEnvelope>(payload, WebhookJsonOptions);
            if (envelope is null || string.IsNullOrWhiteSpace(envelope.Type))
            {
                return WebhookProcessingResult.Failure("Invalid Amazon Pay SNS envelope.");
            }

            if (string.Equals(envelope.Type, "SubscriptionConfirmation", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation(
                    "Amazon Pay AWS SNS SubscriptionConfirmation received for TopicArn '{TopicArn}'. Confirm subscription via SubscribeURL: {SubscribeUrl}",
                    envelope.TopicArn,
                    envelope.SubscribeUrl);

                return WebhookProcessingResult.Successful(
                    eventType: WebhookEventType.Unknown,
                    transactionId: envelope.MessageId ?? "sns-subscription-confirmation",
                    eventId: envelope.MessageId ?? $"sns-sub:{Guid.NewGuid():N}");
            }

            if (string.Equals(envelope.Type, "UnsubscribeConfirmation", StringComparison.OrdinalIgnoreCase))
            {
                return WebhookProcessingResult.Successful(
                    eventType: WebhookEventType.Unknown,
                    transactionId: envelope.MessageId ?? "sns-unsubscribe",
                    eventId: envelope.MessageId ?? $"sns-unsub:{Guid.NewGuid():N}");
            }

            if (!string.Equals(envelope.Type, "Notification", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(envelope.Message))
            {
                return WebhookProcessingResult.Failure($"Unsupported Amazon Pay SNS message type: '{envelope.Type}'.");
            }

            var ipn = JsonSerializer.Deserialize<AmazonPayIpnMessage>(envelope.Message, WebhookJsonOptions);
            if (ipn is null ||
                string.IsNullOrWhiteSpace(ipn.ObjectType) ||
                string.IsNullOrWhiteSpace(ipn.ObjectId))
            {
                return WebhookProcessingResult.Failure("Invalid Amazon Pay IPN notification message.");
            }

            var objectType = ipn.ObjectType.Trim().ToUpperInvariant();
            var objectId = ipn.ObjectId.Trim();
            var eventId = !string.IsNullOrWhiteSpace(ipn.NotificationId)
                ? ipn.NotificationId.Trim()
                : (!string.IsNullOrWhiteSpace(envelope.MessageId)
                    ? envelope.MessageId.Trim()
                    : $"{objectType}:{objectId}:{Guid.NewGuid():N}");

            // Support simulated test payloads in Test Mode when X-Merchello-Skip-Validation is present
            if (IsSkipValidation(headers) && IsTestMode && !string.IsNullOrWhiteSpace(ipn.State))
            {
                return MapSimulatedIpnResult(ipn, objectType, objectId, eventId);
            }

            var config = _config;
            if (config is null)
            {
                return WebhookProcessingResult.Failure("Amazon Pay is not configured.");
            }

            var client = CreateClient(config);

            if (objectType == "CHARGE")
            {
                var charge = await Task.Run(() => client.GetCharge(objectId), cancellationToken);
                if (!charge.Success)
                {
                    return WebhookProcessingResult.Failure(
                        $"Failed to retrieve authoritative Amazon Pay charge '{objectId}' (HTTP {charge.Status}).");
                }

                var chargeState = charge.StatusDetails?.State?.Trim();
                Guid? invoiceId = ParseGuidOrNull(charge.MerchantMetadata?.MerchantReferenceId);
                if (!invoiceId.HasValue && !string.IsNullOrWhiteSpace(charge.ChargePermissionId ?? ipn.ChargePermissionId))
                {
                    var permissionId = charge.ChargePermissionId ?? ipn.ChargePermissionId!;
                    var permission = await Task.Run(() => client.GetChargePermission(permissionId), cancellationToken);
                    if (permission.Success)
                    {
                        invoiceId = ParseGuidOrNull(permission.MerchantMetadata?.MerchantReferenceId);
                    }
                }

                var amount = charge.CaptureAmount?.Amount ?? charge.ChargeAmount?.Amount;
                var currencyCode = (charge.CaptureAmount?.CurrencyCode ?? charge.ChargeAmount?.CurrencyCode)?.ToString();
                var reason = charge.StatusDetails?.ReasonDescription ?? charge.StatusDetails?.ReasonCode;

                return MapChargeStateToWebhookResult(
                    chargeState,
                    transactionId: charge.ChargeId ?? objectId,
                    invoiceId: invoiceId,
                    amount: amount,
                    currencyCode: currencyCode,
                    eventId: eventId,
                    reason: reason);
            }

            if (objectType == "REFUND")
            {
                var refund = await Task.Run(() => client.GetRefund(objectId), cancellationToken);
                if (!refund.Success)
                {
                    return WebhookProcessingResult.Failure(
                        $"Failed to retrieve authoritative Amazon Pay refund '{objectId}' (HTTP {refund.Status}).");
                }

                var refundState = refund.StatusDetails?.State?.Trim();
                var amount = refund.RefundAmount?.Amount;
                var currencyCode = refund.RefundAmount?.CurrencyCode?.ToString();
                var originalChargeId = refund.ChargeId;
                var reason = refund.StatusDetails?.ReasonDescription ?? refund.StatusDetails?.ReasonCode;

                return MapRefundStateToWebhookResult(
                    refundState,
                    refundId: refund.RefundId ?? objectId,
                    originalChargeId: originalChargeId,
                    invoiceId: null,
                    amount: amount,
                    currencyCode: currencyCode,
                    eventId: eventId,
                    reason: reason);
            }

            if (objectType is "CHARGEBACK" or "DISPUTE")
            {
                if (client is not IDisputesClient disputesClient)
                {
                    return WebhookProcessingResult.Failure(
                        "Amazon Pay client does not support dispute lookups.");
                }

                var dispute = await Task.Run(() => disputesClient.GetDispute(objectId), cancellationToken);
                if (!dispute.Success)
                {
                    return WebhookProcessingResult.Failure(
                        $"Failed to retrieve authoritative Amazon Pay dispute '{objectId}' (HTTP {dispute.Status}).");
                }

                Guid? invoiceId = null;
                if (!string.IsNullOrWhiteSpace(ipn.ChargePermissionId))
                {
                    var permission = await Task.Run(() => client.GetChargePermission(ipn.ChargePermissionId), cancellationToken);
                    if (permission.Success)
                    {
                        invoiceId = ParseGuidOrNull(permission.MerchantMetadata?.MerchantReferenceId);
                    }
                }

                if (!invoiceId.HasValue && !string.IsNullOrWhiteSpace(dispute.ChargeId))
                {
                    var charge = await Task.Run(() => client.GetCharge(dispute.ChargeId), cancellationToken);
                    if (charge.Success)
                    {
                        invoiceId = ParseGuidOrNull(charge.MerchantMetadata?.MerchantReferenceId);
                        if (!invoiceId.HasValue && !string.IsNullOrWhiteSpace(charge.ChargePermissionId))
                        {
                            var permission = await Task.Run(() => client.GetChargePermission(charge.ChargePermissionId), cancellationToken);
                            if (permission.Success)
                            {
                                invoiceId = ParseGuidOrNull(permission.MerchantMetadata?.MerchantReferenceId);
                            }
                        }
                    }
                }

                var disputeReason = dispute.StatusDetails?.ReasonDescription
                    ?? dispute.StatusDetails?.ReasonCode
                    ?? dispute.FilingReason;

                return MapDisputeStateToWebhookResult(
                    disputeState: dispute.StatusDetails?.State,
                    resolution: dispute.StatusDetails?.Resolution,
                    disputeId: dispute.DisputeId ?? objectId,
                    originalChargeId: dispute.ChargeId ?? ipn.ChargeId,
                    invoiceId: invoiceId,
                    amount: dispute.DisputeAmount?.Amount,
                    currencyCode: dispute.DisputeAmount?.CurrencyCode?.ToString(),
                    eventId: eventId,
                    reason: disputeReason,
                    occurredAtUtc: dispute.StatusDetails?.LastUpdatedTimestamp);
            }

            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.Unknown,
                transactionId: objectId,
                eventId: eventId);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Invalid JSON in Amazon Pay webhook payload.");
            return WebhookProcessingResult.Failure("Invalid JSON in Amazon Pay webhook payload.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing Amazon Pay webhook.");
            return WebhookProcessingResult.Failure($"Error processing Amazon Pay webhook: {ex.Message}");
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
                EventType = "CHARGE.CAPTURED",
                DisplayName = "Charge Captured",
                Description = "Fired when an Amazon Pay charge transitions to Captured.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "CHARGE.AUTHORIZED",
                DisplayName = "Charge Authorized",
                Description = "Fired when an Amazon Pay charge is authorized and awaiting manual capture.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "CHARGE.DECLINED",
                DisplayName = "Charge Declined",
                Description = "Fired when an Amazon Pay charge is declined.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "CHARGE.CANCELED",
                DisplayName = "Charge Canceled",
                Description = "Fired when an authorized Amazon Pay charge is canceled/voided.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCancelled
            },
            new()
            {
                EventType = "REFUND.REFUNDED",
                DisplayName = "Refund Completed",
                Description = "Fired when an Amazon Pay refund transitions to Refunded.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            },
            new()
            {
                EventType = "REFUND.DECLINED",
                DisplayName = "Refund Declined",
                Description = "Fired when an Amazon Pay refund that was accepted is later declined.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundFailed
            },
            new()
            {
                EventType = "CHARGEBACK.ACTION_REQUIRED",
                DisplayName = "Chargeback Opened (Action Required)",
                Description = "Fired when an Amazon Pay dispute or chargeback is opened and requires merchant response.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeOpened
            },
            new()
            {
                EventType = "CHARGEBACK.RESOLVED_WON",
                DisplayName = "Chargeback Resolved (Merchant Won)",
                Description = "Fired when an Amazon Pay dispute or chargeback is resolved in the merchant's favor.",
                Category = WebhookEventCategory.Dispute,
                MerchelloEventType = WebhookEventType.DisputeResolved
            },
            new()
            {
                EventType = "CHARGEBACK.RESOLVED_LOST",
                DisplayName = "Chargeback Resolved (Buyer Won)",
                Description = "Fired when an Amazon Pay dispute or chargeback is resolved in the buyer's favor.",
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
        if (!string.IsNullOrWhiteSpace(parameters.CustomPayload))
        {
            IDictionary<string, string> customHeaders = new Dictionary<string, string>
            {
                ["Content-Type"] = "application/json",
                ["X-Merchello-Skip-Validation"] = "true"
            };
            return ValueTask.FromResult((parameters.CustomPayload, customHeaders));
        }

        var normalizedEvent = (parameters.EventType ?? "CHARGE.CAPTURED").Trim().ToUpperInvariant();
        var (objectType, state, resolution) = normalizedEvent switch
        {
            "CHARGE.AUTHORIZED" => ("CHARGE", "Authorized", (string?)null),
            "CHARGE.DECLINED" => ("CHARGE", "Declined", (string?)null),
            "CHARGE.CANCELED" or "CHARGE.CANCELLED" => ("CHARGE", "Canceled", (string?)null),
            "REFUND.REFUNDED" => ("REFUND", "Refunded", (string?)null),
            "REFUND.DECLINED" => ("REFUND", "Declined", (string?)null),
            "CHARGEBACK.ACTION_REQUIRED" => ("CHARGEBACK", "ActionRequired", (string?)null),
            "CHARGEBACK.RESOLVED_WON" => ("CHARGEBACK", "Resolved", "MerchantWon"),
            "CHARGEBACK.RESOLVED_LOST" => ("CHARGEBACK", "Resolved", "BuyerWon"),
            _ => ("CHARGE", "Captured", (string?)null)
        };

        var objectId = string.IsNullOrWhiteSpace(parameters.TransactionId)
            ? objectType switch
            {
                "REFUND" => $"S01-REF-{Guid.NewGuid():N}"[..24],
                "CHARGEBACK" => $"S01-DSP-{Guid.NewGuid():N}"[..24],
                _ => $"S01-CHG-{Guid.NewGuid():N}"[..24]
            }
            : parameters.TransactionId.Trim();
        var currency = string.IsNullOrWhiteSpace(parameters.Currency)
            ? "USD"
            : parameters.Currency.Trim().ToUpperInvariant();
        var notificationId = Guid.NewGuid().ToString();

        var ipnPayload = JsonSerializer.Serialize(new
        {
            MerchantID = "TEST_MERCHANT",
            ObjectType = objectType,
            ObjectId = objectId,
            ChargePermissionId = $"S01-CP-{Guid.NewGuid():N}"[..24],
            ChargeId = objectType is "REFUND" or "CHARGEBACK" ? $"S01-CHG-{Guid.NewGuid():N}"[..24] : objectId,
            NotificationType = "STATE_CHANGE",
            NotificationId = notificationId,
            NotificationVersion = "V2",
            State = state,
            Resolution = resolution,
            Amount = parameters.Amount,
            CurrencyCode = currency,
            MerchantReferenceId = parameters.InvoiceId?.ToString()
        });

        var snsEnvelope = JsonSerializer.Serialize(new
        {
            Type = "Notification",
            MessageId = Guid.NewGuid().ToString(),
            TopicArn = "arn:aws:sns:us-east-1:123456789012:amazon-pay-ipn-test",
            Message = ipnPayload,
            Timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            SignatureVersion = "2",
            Signature = "TEST_SIGNATURE",
            SigningCertURL = "https://sns.us-east-1.amazonaws.com/SimpleNotificationService-test.pem"
        });

        IDictionary<string, string> headers = new Dictionary<string, string>
        {
            ["Content-Type"] = "application/json",
            ["x-amz-sns-message-type"] = "Notification",
            ["X-Merchello-Skip-Validation"] = "true"
        };

        return ValueTask.FromResult((snsEnvelope, headers));
    }

    // =====================================================
    // Helpers
    // =====================================================

    internal static bool IsValidSnsSigningCertUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            !SnsSigningCertUrlRegex().IsMatch(trimmed))
        {
            return false;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               string.IsNullOrEmpty(uri.Query) &&
               string.IsNullOrEmpty(uri.Fragment) &&
               uri.IsDefaultPort;
    }

    internal static string? BuildSnsCanonicalString(AmazonPaySnsEnvelope envelope)
    {
        var sb = new StringBuilder();

        if (string.Equals(envelope.Type, "Notification", StringComparison.Ordinal))
        {
            if (envelope.Message is null ||
                string.IsNullOrEmpty(envelope.MessageId) ||
                string.IsNullOrEmpty(envelope.Timestamp) ||
                string.IsNullOrEmpty(envelope.TopicArn))
            {
                return null;
            }

            AppendSnsField(sb, "Message", envelope.Message);
            AppendSnsField(sb, "MessageId", envelope.MessageId);
            if (!string.IsNullOrEmpty(envelope.Subject))
            {
                AppendSnsField(sb, "Subject", envelope.Subject);
            }

            AppendSnsField(sb, "Timestamp", envelope.Timestamp);
            AppendSnsField(sb, "TopicArn", envelope.TopicArn);
            AppendSnsField(sb, "Type", envelope.Type!);
            return sb.ToString();
        }

        if (string.Equals(envelope.Type, "SubscriptionConfirmation", StringComparison.Ordinal) ||
            string.Equals(envelope.Type, "UnsubscribeConfirmation", StringComparison.Ordinal))
        {
            if (envelope.Message is null ||
                string.IsNullOrEmpty(envelope.MessageId) ||
                string.IsNullOrEmpty(envelope.SubscribeUrl) ||
                string.IsNullOrEmpty(envelope.Timestamp) ||
                string.IsNullOrEmpty(envelope.Token) ||
                string.IsNullOrEmpty(envelope.TopicArn))
            {
                return null;
            }

            AppendSnsField(sb, "Message", envelope.Message);
            AppendSnsField(sb, "MessageId", envelope.MessageId);
            AppendSnsField(sb, "SubscribeURL", envelope.SubscribeUrl);
            AppendSnsField(sb, "Timestamp", envelope.Timestamp);
            AppendSnsField(sb, "Token", envelope.Token);
            AppendSnsField(sb, "TopicArn", envelope.TopicArn);
            AppendSnsField(sb, "Type", envelope.Type!);
            return sb.ToString();
        }

        return null;
    }

    internal static void ClearSigningCertCache() => SigningCertCache.Clear();

    private static void AppendSnsField(StringBuilder sb, string key, string value)
    {
        sb.Append(key).Append('\n').Append(value).Append('\n');
    }

    private async Task<byte[]> GetSnsSigningCertificateBytesAsync(string certUrl, CancellationToken cancellationToken)
    {
        if (SigningCertCache.TryGetValue(certUrl, out var cachedBytes))
        {
            return cachedBytes;
        }

        var client = _httpClientFactory?.CreateClient("AmazonPay") ?? FallbackHttpClient.Value;
        using var response = await client.GetAsync(certUrl, cancellationToken);
        response.EnsureSuccessStatusCode();

        var pemOrDerBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);

        // Validate it parses as a real X.509 certificate before caching its raw DER bytes
        using var parsedCert = X509CertificateLoader.LoadCertificate(pemOrDerBytes);
        var rawDer = parsedCert.RawData;

        if (SigningCertCache.Count >= MaxCachedSigningCerts)
        {
            SigningCertCache.Clear();
        }

        SigningCertCache[certUrl] = rawDer;
        return rawDer;
    }

    private WebhookProcessingResult MapSimulatedIpnResult(
        AmazonPayIpnMessage ipn,
        string objectType,
        string objectId,
        string eventId)
    {
        var invoiceId = ParseGuidOrNull(ipn.MerchantReferenceId);
        if (objectType == "CHARGE")
        {
            return MapChargeStateToWebhookResult(
                ipn.State,
                transactionId: objectId,
                invoiceId: invoiceId,
                amount: ipn.Amount,
                currencyCode: ipn.CurrencyCode,
                eventId: eventId,
                reason: null);
        }

        if (objectType == "REFUND")
        {
            return MapRefundStateToWebhookResult(
                ipn.State,
                refundId: objectId,
                originalChargeId: ipn.ChargeId,
                invoiceId: invoiceId,
                amount: ipn.Amount,
                currencyCode: ipn.CurrencyCode,
                eventId: eventId,
                reason: null);
        }

        if (objectType is "CHARGEBACK" or "DISPUTE")
        {
            return MapDisputeStateToWebhookResult(
                disputeState: ipn.State,
                resolution: ipn.Resolution,
                disputeId: objectId,
                originalChargeId: ipn.ChargeId,
                invoiceId: invoiceId,
                amount: ipn.Amount,
                currencyCode: ipn.CurrencyCode,
                eventId: eventId,
                reason: null,
                occurredAtUtc: null);
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.Unknown,
            transactionId: objectId,
            eventId: eventId);
    }

    private static WebhookProcessingResult MapChargeStateToWebhookResult(
        string? chargeState,
        string transactionId,
        Guid? invoiceId,
        decimal? amount,
        string? currencyCode,
        string eventId,
        string? reason)
    {
        var normalized = chargeState?.Trim().ToLowerInvariant();
        return normalized switch
        {
            "captured" => WebhookProcessingResult.Successful(
                eventType: WebhookEventType.PaymentCompleted,
                transactionId: transactionId,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                currencyCode: currencyCode,
                isAuthorizedOnly: false),
            "authorized" => WebhookProcessingResult.Successful(
                eventType: WebhookEventType.PaymentCompleted,
                transactionId: transactionId,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                currencyCode: currencyCode,
                isAuthorizedOnly: true),
            "declined" => WebhookProcessingResult.Successful(
                eventType: WebhookEventType.PaymentFailed,
                transactionId: transactionId,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                currencyCode: currencyCode,
                reason: reason),
            "canceled" or "cancelled" => WebhookProcessingResult.Successful(
                eventType: WebhookEventType.PaymentCancelled,
                transactionId: transactionId,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                currencyCode: currencyCode,
                reason: reason),
            _ => WebhookProcessingResult.Successful(
                eventType: WebhookEventType.Unknown,
                transactionId: transactionId,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                currencyCode: currencyCode)
        };
    }

    private WebhookProcessingResult MapRefundStateToWebhookResult(
        string? refundState,
        string refundId,
        string? originalChargeId,
        Guid? invoiceId,
        decimal? amount,
        string? currencyCode,
        string eventId,
        string? reason)
    {
        var normalized = refundState?.Trim().ToLowerInvariant();
        if (normalized == "refunded")
        {
            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.RefundCompleted,
                transactionId: refundId,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                currencyCode: currencyCode,
                originalTransactionId: originalChargeId);
        }

        if (normalized == "declined")
        {
            _logger.LogWarning(
                "Amazon Pay refund {RefundId} for charge {ChargeId} transitioned to Declined ({Reason}).",
                refundId,
                originalChargeId,
                reason);

            return WebhookProcessingResult.Successful(
                eventType: WebhookEventType.RefundFailed,
                transactionId: refundId,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                currencyCode: currencyCode,
                originalTransactionId: originalChargeId,
                reason: reason);
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.Unknown,
            transactionId: refundId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: eventId,
            currencyCode: currencyCode,
            originalTransactionId: originalChargeId,
            reason: reason);
    }

    private static WebhookProcessingResult MapDisputeStateToWebhookResult(
        string? disputeState,
        string? resolution,
        string disputeId,
        string? originalChargeId,
        Guid? invoiceId,
        decimal? amount,
        string? currencyCode,
        string eventId,
        string? reason,
        DateTime? occurredAtUtc)
    {
        var normalizedState = disputeState?.Trim().ToLowerInvariant();
        if (normalizedState is "actionrequired" or "underreview" or "open")
        {
            var opened = WebhookProcessingResult.Successful(
                eventType: WebhookEventType.DisputeOpened,
                transactionId: disputeId,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                currencyCode: currencyCode,
                originalTransactionId: originalChargeId,
                reason: reason);
            opened.OccurredAtUtc = occurredAtUtc;
            return opened;
        }

        if (normalizedState is "resolved" or "closed")
        {
            var normalizedResolution = resolution?.Trim().ToLowerInvariant();
            var outcome = normalizedResolution switch
            {
                "merchantwon" or "nofault" => "won",
                "buyerwon" => "lost",
                _ => "resolved_unknown"
            };

            var resolved = WebhookProcessingResult.Successful(
                eventType: WebhookEventType.DisputeResolved,
                transactionId: disputeId,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                currencyCode: currencyCode,
                originalTransactionId: originalChargeId,
                reason: reason,
                disputeOutcome: outcome);
            resolved.OccurredAtUtc = occurredAtUtc;
            return resolved;
        }

        var unknown = WebhookProcessingResult.Successful(
            eventType: WebhookEventType.Unknown,
            transactionId: disputeId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: eventId,
            currencyCode: currencyCode,
            originalTransactionId: originalChargeId,
            reason: reason);
        unknown.OccurredAtUtc = occurredAtUtc;
        return unknown;
    }

    private IWebStoreClient CreateClient(AmazonPayConfig config) =>
        WebStoreClientFactory?.Invoke(config.ApiConfiguration) ?? new WebStoreClient(config.ApiConfiguration);

    private async Task<Invoice?> GetInvoiceAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        if (invoiceId == Guid.Empty)
        {
            return null;
        }

        if (_serviceScopeFactory is not null)
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var scopedInvoiceService = scope.ServiceProvider.GetService<IInvoiceService>();
            if (scopedInvoiceService is not null)
            {
                return await scopedInvoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
            }
        }

        if (_invoiceService is not null)
        {
            return await _invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
        }

        return null;
    }

    private decimal RoundAmount(decimal amount, string currencyCode)
    {
        if (_currencyService is not null && !string.IsNullOrWhiteSpace(currencyCode))
        {
            return _currencyService.Round(amount, currencyCode);
        }

        var decimals = string.Equals(currencyCode, "JPY", StringComparison.OrdinalIgnoreCase) ? 0 : 2;
        return Math.Round(amount, decimals, MidpointRounding.AwayFromZero);
    }

    private static string BuildReturnUrl(string url, Guid invoiceId, string providerAlias, string methodAlias)
    {
        var query = new Dictionary<string, string>
        {
            ["invoiceId"] = invoiceId.ToString(),
            ["provider"] = providerAlias,
            ["methodAlias"] = methodAlias
        };

        return AppendQuery(url, query);
    }

    internal static string AppendQuery(string url, IDictionary<string, string> parameters)
    {
        if (string.IsNullOrWhiteSpace(url) || parameters.Count == 0)
        {
            return url;
        }

        var fragmentIndex = url.IndexOf('#');
        var fragment = fragmentIndex >= 0 ? url[fragmentIndex..] : string.Empty;
        var withoutFragment = fragmentIndex >= 0 ? url[..fragmentIndex] : url;

        var queryIndex = withoutFragment.IndexOf('?');
        var basePart = queryIndex >= 0 ? withoutFragment[..queryIndex] : withoutFragment;
        var existingQuery = queryIndex >= 0 ? withoutFragment[(queryIndex + 1)..] : string.Empty;

        var merged = new List<(string Key, string Value)>();
        var overrideKeys = new HashSet<string>(
            parameters.Where(kvp => !string.IsNullOrWhiteSpace(kvp.Value)).Select(kvp => kvp.Key),
            StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(existingQuery))
        {
            foreach (var segment in existingQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eqIdx = segment.IndexOf('=');
                var rawKey = eqIdx >= 0 ? segment[..eqIdx] : segment;
                var rawVal = eqIdx >= 0 ? segment[(eqIdx + 1)..] : string.Empty;
                var decodedKey = Uri.UnescapeDataString(rawKey);
                if (!overrideKeys.Contains(decodedKey))
                {
                    merged.Add((rawKey, rawVal));
                }
            }
        }

        foreach (var kvp in parameters)
        {
            if (!string.IsNullOrWhiteSpace(kvp.Value))
            {
                merged.Add((Uri.EscapeDataString(kvp.Key), Uri.EscapeDataString(kvp.Value)));
            }
        }

        if (merged.Count == 0)
        {
            return basePart + fragment;
        }

        var queryString = string.Join("&", merged.Select(p => $"{p.Key}={p.Value}"));
        return $"{basePart}?{queryString}{fragment}";
    }

    private static void ApplyAddressDetails(AddressDetails target, MerchelloAddress address)
    {
        target.Name = Truncate(address.Name, 50);
        target.AddressLine1 = Truncate(address.AddressOne, 60);
        target.AddressLine2 = Truncate(address.AddressTwo, 60);
        target.AddressLine3 = Truncate(address.Company, 60);
        target.City = Truncate(address.TownCity, 50);
        target.StateOrRegion = Truncate(
            !string.IsNullOrWhiteSpace(address.CountyState?.RegionCode)
                ? address.CountyState.RegionCode
                : address.CountyState?.Name,
            50);
        target.PostalCode = Truncate(address.PostalCode, 20);
        target.CountryCode = address.CountryCode?.Trim().ToUpperInvariant();
        target.PhoneNumber = Truncate(address.Phone, 20);
    }

    private static bool IsAddressUsable(MerchelloAddress address)
    {
        return !string.IsNullOrWhiteSpace(address.Name) &&
               !string.IsNullOrWhiteSpace(address.AddressOne) &&
               !string.IsNullOrWhiteSpace(address.TownCity) &&
               !string.IsNullOrWhiteSpace(address.PostalCode) &&
               !string.IsNullOrWhiteSpace(address.CountryCode) &&
               address.CountryCode.Trim().Length == 2 &&
               !string.IsNullOrWhiteSpace(address.Phone);
    }

    internal static bool IsCurrencySupportedForRegion(Region region, Currency currency) =>
        region switch
        {
            Region.UnitedStates => currency == Currency.USD,
            Region.Japan => currency == Currency.JPY,
            Region.Europe => currency is Currency.EUR or Currency.GBP or Currency.USD
                or Currency.CHF or Currency.DKK or Currency.NOK or Currency.SEK
                or Currency.AUD or Currency.HKD or Currency.NZD or Currency.ZAR,
            _ => false
        };

    private static Region ParseRegion(string? value)
    {
        return value?.Trim().ToUpperInvariant() switch
        {
            "EU" or "EUROPE" or "UK" => Region.Europe,
            "JP" or "JAPAN" => Region.Japan,
            "US" or "USA" or "NA" or "NORTHAMERICA" or "NORTH_AMERICA" => Region.UnitedStates,
            _ => Region.UnitedStates
        };
    }

    private static string? NormalizePrivateKey(string? privateKey)
    {
        if (string.IsNullOrWhiteSpace(privateKey))
        {
            return null;
        }

        var trimmed = privateKey.Trim();
        if (trimmed.Contains("\\n", StringComparison.Ordinal) && !trimmed.Contains('\n'))
        {
            return trimmed.Replace("\\n", "\n", StringComparison.Ordinal);
        }

        return trimmed;
    }

    private static bool TryParseCurrency(string? currencyCode, out Currency currency)
    {
        if (!string.IsNullOrWhiteSpace(currencyCode) &&
            currencyCode.Trim().Length == 3 &&
            currencyCode.Trim().All(char.IsAsciiLetter) &&
            Enum.TryParse(currencyCode.Trim(), true, out Currency parsed) &&
            Enum.IsDefined(parsed))
        {
            currency = parsed;
            return true;
        }

        currency = default;
        return false;
    }

    private static string BuildAmazonPayIdempotencyKey(string? idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return Guid.NewGuid().ToString("N");
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey.Trim()));
        return Convert.ToHexString(hash)[..32];
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static string? SanitizeSoftDescriptor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var sb = new StringBuilder(16);
        foreach (var ch in value.Trim())
        {
            if (ch is >= ' ' and <= '~')
            {
                sb.Append(ch);
                if (sb.Length == 16)
                {
                    break;
                }
            }
        }

        var result = sb.ToString().Trim();
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    private static string? ExtractSafeErrorSummary(string? rawResponse)
    {
        if (string.IsNullOrWhiteSpace(rawResponse))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawResponse);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? reasonCode = null;
            string? message = null;

            if (doc.RootElement.TryGetProperty("reasonCode", out var rc) && rc.ValueKind == JsonValueKind.String)
            {
                reasonCode = rc.GetString();
            }

            if (doc.RootElement.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
            {
                message = msg.GetString();
            }

            if (!string.IsNullOrWhiteSpace(reasonCode) && !string.IsNullOrWhiteSpace(message))
            {
                return Truncate($"{reasonCode}: {message}", 250);
            }

            return Truncate(message ?? reasonCode, 250);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Guid? ParseGuidOrNull(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Guid.TryParse(value.Trim(), out var parsed) && parsed != Guid.Empty
            ? parsed
            : null;

    private static bool IsSkipValidation(IDictionary<string, string> headers)
    {
        foreach (var kvp in headers)
        {
            if (string.Equals(kvp.Key, "X-Merchello-Skip-Validation", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(kvp.Value?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
