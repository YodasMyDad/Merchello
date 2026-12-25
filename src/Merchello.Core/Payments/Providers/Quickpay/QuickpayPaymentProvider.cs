using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Quickpay.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Providers.Quickpay;

/// <summary>
/// Quickpay payment provider using the Quickpay Payment API v10.
/// Supports redirect checkout, Credit Cards, MobilePay, Klarna, ViaBill,
/// auth-and-capture, full/partial refunds, payment links, and HMAC-SHA256 signed callbacks.
/// </summary>
/// <remarks>
/// Configuration:
/// - apiKey: Quickpay API User Key
/// - privateKey: Quickpay Account Private Key (used for QuickPay-Checksum-Sha256 callback verification)
/// - autoCapture: Automatically capture upon authorization (default: true)
/// - language: Payment window language code (default: en)
/// - paymentMethods: Optional payment_methods override (e.g., creditcard,mobilepay)
///
/// Webhook endpoint: /umbraco/merchello/webhooks/payments/quickpay
/// </remarks>
public partial class QuickpayPaymentProvider(
    ILogger<QuickpayPaymentProvider> logger,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, IDisposable
{
    private const string ProviderAlias = "quickpay";
    private const string HttpClientName = "Quickpay";
    private const string ApiBaseUrl = "https://api.quickpay.net/";
    private const string ApiVersion = "v10";
    private const string ApprovedStatusCode = "20000";
    private const string SkipValidationHeader = "X-Merchello-Skip-Validation";
    private const string ChecksumHeader = "QuickPay-Checksum-Sha256";

    private const string CardIconSvg = """<svg viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg"><rect x="2" y="5" width="20" height="14" rx="2" stroke="currentColor" stroke-width="1.5"/><path d="M2 9h20" stroke="currentColor" stroke-width="1.5"/><rect x="5" y="13" width="5" height="2" rx="0.5" fill="currentColor" opacity="0.5"/></svg>""";

    private static readonly Uri BaseUri = new(ApiBaseUrl);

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

    private volatile QuickpayConfiguration? _config;

    /// <summary>
    /// Whether the provider is operating in test mode.
    /// </summary>
    public bool IsTestMode => _config?.IsTestMode ?? Configuration?.IsTestMode ?? true;

    /// <inheritdoc />
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Quickpay",
        Icon = "icon-credit-card",
        IconHtml = ProviderBrandLogoCatalog.Quickpay,
        Description = "Accept Nordic and European payments via Quickpay. Supports Quickpay hosted window, Credit Cards, MobilePay, Klarna, and ViaBill.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = true,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## Quickpay Setup Instructions

            ### 1. Get API Credentials from Quickpay Manager

            1. Sign in to [Quickpay Manager](https://manage.quickpay.net)
            2. Navigate to **Settings → Integration**
            3. Copy your **API User Key** (ensure the API user has permissions for payments, links, captures, cancellations, and refunds)
            4. Copy your **Account Private Key** (required to verify `QuickPay-Checksum-Sha256` callback signatures)

            ### 2. Configure Callbacks (Webhooks)

            Merchello automatically sends your public HTTPS callback URL when creating checkout sessions and payment links. You can also configure the default callback URL in Quickpay Manager:
            ```
            https://your-site.com/umbraco/merchello/webhooks/payments/quickpay
            ```
            For **Multi-Store** setups with per-store Quickpay credentials, use the store-scoped callback URL:
            ```
            https://your-site.com/umbraco/merchello/webhooks/payments/quickpay/{storeKey}
            ```

            ### 3. Auto Capture & Language

            - **Auto Capture** (checked by default): Captures authorized funds automatically. Uncheck for manual auth-and-capture.
            - **Language**: Two-letter code for the Quickpay payment window (e.g., `en`, `da`, `sv`, `nb`, `de`).
            - **Payment Methods**: Optional filter (e.g., `creditcard,mobilepay`). Leave blank to show all methods enabled on your merchant account.

            ### 4. Going Live

            1. Enable your production acquirers in Quickpay Manager
            2. Verify your live **API User Key** and **Private Key**
            3. Uncheck **Test Mode** in the provider settings
            """
    };

    /// <inheritdoc />
    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "quickpay",
            DisplayName = "Quickpay",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Quickpay,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Quickpay,
            Description = "Pay with your preferred payment method via Quickpay.",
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
            Description = "Pay with Visa, Mastercard, or Dankort via Quickpay.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 20,
            MethodType = PaymentMethodTypes.Cards
        },
        new PaymentMethodDefinition
        {
            Alias = "mobilepay",
            DisplayName = "MobilePay",
            Icon = "icon-phone",
            IconHtml = ProviderBrandLogoCatalog.Quickpay,
            Description = "Pay quickly with MobilePay via Quickpay.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 21,
            MethodType = null,
            SupportedRegions =
            [
                new PaymentMethodRegion { Code = "DK", Name = "Denmark" },
                new PaymentMethodRegion { Code = "FI", Name = "Finland" }
            ]
        },
        new PaymentMethodDefinition
        {
            Alias = "klarna",
            DisplayName = "Klarna",
            Icon = "icon-klarna",
            IconHtml = ProviderBrandLogoCatalog.Klarna,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Klarna,
            Description = "Buy now, pay later with Klarna via Quickpay.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 22,
            MethodType = PaymentMethodTypes.BuyNowPayLater
        },
        new PaymentMethodDefinition
        {
            Alias = "viabill",
            DisplayName = "ViaBill",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Quickpay,
            Description = "Split your payment with ViaBill via Quickpay.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 23,
            MethodType = null,
            SupportedRegions = [new PaymentMethodRegion { Code = "DK", Name = "Denmark" }]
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
                Label = "API User Key",
                Description = "Your Quickpay API user key from Quickpay Manager (Settings → Integration)",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Your Quickpay API user key"
            },
            new()
            {
                Key = "privateKey",
                Label = "Private Key",
                Description = "Your Quickpay account private key used to verify QuickPay-Checksum-Sha256 callback signatures",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Your Quickpay private key"
            },
            new()
            {
                Key = "autoCapture",
                Label = "Auto Capture",
                Description = "Automatically capture authorized payments immediately upon completion",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "true"
            },
            new()
            {
                Key = "language",
                Label = "Language",
                Description = "Two-letter language code for the Quickpay payment window (e.g., en, da, sv, nb, de)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "en",
                Placeholder = "en"
            },
            new()
            {
                Key = "paymentMethods",
                Label = "Payment Methods",
                Description = "Optional Quickpay payment_methods filter (leave blank to allow all account methods)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "Optional override, e.g. creditcard,mobilepay"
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
        var privateKey = configuration?.GetValue("privateKey")?.Trim();

        if (string.IsNullOrWhiteSpace(apiKey) && string.IsNullOrWhiteSpace(privateKey))
        {
            _config = null;
            return;
        }

        var autoCapture = configuration?.GetBool("autoCapture", defaultValue: true) ?? true;
        var language = configuration?.GetValue("language")?.Trim();
        var paymentMethods = configuration?.GetValue("paymentMethods")?.Trim();
        var basicAuth = !string.IsNullOrWhiteSpace(apiKey)
            ? Convert.ToBase64String(Encoding.UTF8.GetBytes($":{apiKey}"))
            : null;

        _config = new QuickpayConfiguration(
            ApiKey: string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
            BasicAuthCredentials: basicAuth,
            PrivateKey: string.IsNullOrWhiteSpace(privateKey) ? null : privateKey,
            AutoCapture: autoCapture,
            Language: string.IsNullOrWhiteSpace(language) ? "en" : language,
            PaymentMethods: string.IsNullOrWhiteSpace(paymentMethods) ? null : paymentMethods,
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
        if (_config is not { BasicAuthCredentials: not null } config)
        {
            return PaymentSessionResult.Failed("Quickpay is not configured. Please add your API key.");
        }

        if (!request.IsTestMode && string.IsNullOrWhiteSpace(config.PrivateKey))
        {
            return PaymentSessionResult.Failed("Quickpay Private Key is required to verify payment callbacks.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return PaymentSessionResult.Failed("Currency is required for Quickpay payments.");
        }

        if (string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            return PaymentSessionResult.Failed("Return URL is required for Quickpay payments.");
        }

        try
        {
            var normalizedCurrency = request.Currency.Trim().ToUpperInvariant();
            var amountMinorUnits = currencyService.ToMinorUnits(request.Amount, normalizedCurrency);

            // Step 1: Create payment resource in Quickpay
            var createPaymentRequest = new QuickpayCreatePaymentRequest
            {
                Currency = normalizedCurrency,
                OrderId = GenerateOrderId(request.InvoiceId),
                Variables = BuildVariables(request.InvoiceId, "merchello", request.MethodAlias, request.Metadata),
                Basket = string.Equals(request.MethodAlias?.Trim(), "klarna", StringComparison.OrdinalIgnoreCase)
                    ? BuildBasket(request, amountMinorUnits, normalizedCurrency)
                    : null
            };

            var (payment, createError, createCode) = await CreatePaymentResourceAsync(
                createPaymentRequest,
                config.BasicAuthCredentials,
                cancellationToken);

            if (payment is null)
            {
                return PaymentSessionResult.Failed(
                    createError ?? "Failed to create Quickpay payment.",
                    createCode);
            }

            // Step 2: Create hosted payment link for the payment
            var linkRequest = new QuickpayCreateLinkRequest
            {
                Amount = amountMinorUnits,
                ContinueUrl = BuildReturnUrl(request.ReturnUrl, request.InvoiceId),
                CancelUrl = !string.IsNullOrWhiteSpace(request.CancelUrl)
                    ? BuildReturnUrl(request.CancelUrl, request.InvoiceId)
                    : null,
                CallbackUrl = IsPublicHttpsUrl(request.WebhookUrl) ? request.WebhookUrl : null,
                AutoCapture = config.AutoCapture,
                Language = config.Language,
                PaymentMethods = ResolvePaymentMethods(request.MethodAlias, config.PaymentMethods),
                CustomerEmail = !string.IsNullOrWhiteSpace(request.CustomerEmail) ? request.CustomerEmail : null
            };

            var (linkUrl, linkError, linkCode) = await CreatePaymentWindowLinkAsync(
                payment.Id,
                linkRequest,
                config.BasicAuthCredentials,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(linkUrl))
            {
                return PaymentSessionResult.Failed(
                    linkError ?? "Failed to create Quickpay payment link.",
                    linkCode);
            }

            return PaymentSessionResult.Redirect(
                redirectUrl: linkUrl,
                sessionId: payment.Id.ToString(CultureInfo.InvariantCulture));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Quickpay API while creating payment session");
            return PaymentSessionResult.Failed($"Network error communicating with Quickpay: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Quickpay payment session");
            return PaymentSessionResult.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { BasicAuthCredentials: not null } config)
        {
            return PaymentResult.Failed("Quickpay is not configured.");
        }

        var paymentId = ResolvePaymentId(request);
        if (string.IsNullOrWhiteSpace(paymentId))
        {
            return PaymentResult.Failed("Quickpay payment ID (SessionId) is required.");
        }

        try
        {
            var (payment, errorMessage, errorCode, isUnconfirmed) = await FetchPaymentAsync(
                paymentId,
                config.BasicAuthCredentials,
                cancellationToken);

            if (payment is null)
            {
                errorMessage ??= "Failed to retrieve Quickpay payment.";
                return isUnconfirmed
                    ? PaymentResult.TransientFailure(errorMessage, errorCode)
                    : PaymentResult.Failed(errorMessage, "payment_not_found");
            }

            if (!config.IsTestMode && payment.TestMode)
            {
                logger.LogWarning(
                    "Rejected Quickpay test-mode payment {PaymentId} on live store configuration.",
                    payment.Id);
                return PaymentResult.Failed(
                    "Test-mode Quickpay payments cannot be accepted in live mode.",
                    "test_mode_mismatch");
            }

            // Validate invoice correlation (fail closed when invoice_id is missing or mismatched)
            if (request.InvoiceId != Guid.Empty)
            {
                var variableInvoiceId = TryExtractInvoiceId(payment.Variables);
                if (!variableInvoiceId.HasValue || variableInvoiceId.Value != request.InvoiceId)
                {
                    logger.LogWarning(
                        "Quickpay payment {PaymentId} invoice_id missing or mismatch. Expected {ExpectedInvoiceId}, got {ActualInvoiceId}.",
                        payment.Id,
                        request.InvoiceId,
                        variableInvoiceId);
                    return variableInvoiceId.HasValue
                        ? PaymentResult.Failed("Quickpay payment does not match this invoice.", "invoice_mismatch")
                        : PaymentMismatch.CreateWithoutReference(
                            payment.State?.Trim().ToLowerInvariant() is "cancelled" or "rejected",
                            paymentId);
                }
            }

            // Validate currency correlation when provided
            if (!string.IsNullOrWhiteSpace(request.CurrencyCode) &&
                !string.IsNullOrWhiteSpace(payment.Currency) &&
                !string.Equals(payment.Currency, request.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Quickpay payment {PaymentId} currency mismatch. Expected {ExpectedCurrency}, got {ActualCurrency}.",
                    payment.Id,
                    request.CurrencyCode,
                    payment.Currency);
                return PaymentMismatch.Create(
                    payment.Accepted && !string.Equals(payment.State, "cancelled", StringComparison.OrdinalIgnoreCase),
                    "Quickpay payment currency does not match invoice currency.",
                    "currency_mismatch",
                    paymentId);
            }

            var transactionId = payment.Id > 0
                ? payment.Id.ToString(CultureInfo.InvariantCulture)
                : paymentId;
            var currency = !string.IsNullOrWhiteSpace(payment.Currency)
                ? payment.Currency.Trim().ToUpperInvariant()
                : request.CurrencyCode?.Trim().ToUpperInvariant() ?? "DKK";

            var operations = payment.Operations?.OrderBy(o => o.Id).ToList() ?? [];
            var completedOps = operations.Where(o => !o.Pending).ToList();
            var latestCompletedOp = completedOps.LastOrDefault();

            // Check approved captures (sum all approved captures for multi-capture payments). A cancellation only ends the rest.
            var approvedCaptures = completedOps
                .Where(o => string.Equals(o.Type, "capture", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(o.QpStatusCode, ApprovedStatusCode, StringComparison.Ordinal))
                .ToList();

            if (approvedCaptures.Count > 0)
            {
                var totalCapturedMinor = approvedCaptures.Sum(o => o.Amount);
                var capturedAmount = currencyService.FromMinorUnits(totalCapturedMinor, currency);
                return PaymentResult.Completed(transactionId, capturedAmount);
            }

            // Check cancellation
            if (string.Equals(payment.State, "cancelled", StringComparison.OrdinalIgnoreCase) ||
                (latestCompletedOp is not null &&
                 string.Equals(latestCompletedOp.Type, "cancel", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(latestCompletedOp.QpStatusCode, ApprovedStatusCode, StringComparison.Ordinal)))
            {
                return PaymentResult.Cancelled("Payment was cancelled.");
            }

            // Check approved authorization
            var approvedAuthorize = completedOps.LastOrDefault(o =>
                string.Equals(o.Type, "authorize", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(o.QpStatusCode, ApprovedStatusCode, StringComparison.Ordinal));

            if (approvedAuthorize is not null && payment.Accepted)
            {
                var authorizedAmount = currencyService.FromMinorUnits(approvedAuthorize.Amount, currency);
                return PaymentResult.Authorized(transactionId, authorizedAmount);
            }

            // Check rejection / failure
            if (string.Equals(payment.State, "rejected", StringComparison.OrdinalIgnoreCase) ||
                (latestCompletedOp is not null &&
                 !string.Equals(latestCompletedOp.QpStatusCode, ApprovedStatusCode, StringComparison.Ordinal)))
            {
                var statusMessage = latestCompletedOp?.QpStatusMsg;
                var message = !string.IsNullOrWhiteSpace(statusMessage)
                    ? statusMessage
                    : "Quickpay payment was rejected.";
                return PaymentResult.Declined(message, latestCompletedOp?.QpStatusCode ?? "rejected");
            }

            // Initial / pending state
            if (string.Equals(payment.State, "initial", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(payment.State, "pending", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(payment.State, "new", StringComparison.OrdinalIgnoreCase) ||
                operations.Any(o => o.Pending) ||
                operations.Count == 0)
            {
                var pendingAmount = request.Amount
                    ?? (payment.Balance > 0 ? currencyService.FromMinorUnits(payment.Balance, currency) : 0m);
                return PaymentResult.Pending(transactionId, pendingAmount);
            }

            return PaymentResult.TransientFailure($"Unexpected Quickpay payment state: {payment.State}", payment.State);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Quickpay API while processing payment {PaymentId}", paymentId);
            return PaymentResult.TransientFailure($"Network error communicating with Quickpay: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing Quickpay payment {PaymentId}", paymentId);
            return PaymentResult.TransientFailure("The Quickpay payment status could not be confirmed.");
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
        if (_config is not { BasicAuthCredentials: not null } config)
        {
            return PaymentCaptureResult.Failure("Quickpay is not configured.");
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
            string? normalizedCurrency = !string.IsNullOrWhiteSpace(currencyCode)
                ? currencyCode.Trim().ToUpperInvariant()
                : null;
            long amountMinorUnits;

            if (amount.HasValue && !string.IsNullOrWhiteSpace(normalizedCurrency))
            {
                amountMinorUnits = currencyService.ToMinorUnits(amount.Value, normalizedCurrency);
            }
            else
            {
                var (payment, fetchError, fetchCode, _) = await FetchPaymentAsync(
                    transactionId,
                    config.BasicAuthCredentials,
                    cancellationToken);

                if (payment is null)
                {
                    return PaymentCaptureResult.Failure(
                        fetchError ?? "Failed to retrieve Quickpay payment for capture.",
                        fetchCode);
                }

                normalizedCurrency ??= payment.Currency?.Trim().ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(normalizedCurrency))
                {
                    return PaymentCaptureResult.Failure("Unable to determine currency for Quickpay capture.");
                }

                if (amount.HasValue)
                {
                    amountMinorUnits = currencyService.ToMinorUnits(amount.Value, normalizedCurrency);
                }
                else
                {
                    amountMinorUnits = CalculateRemainingCapturableMinorUnits(payment);
                    if (amountMinorUnits <= 0)
                    {
                        return PaymentCaptureResult.Failure("No remaining authorized balance to capture.");
                    }
                }
            }

            var payload = new QuickpayAmountRequest { Amount = amountMinorUnits };
            var json = JsonSerializer.Serialize(payload, QuickpayJsonOptions.Default);
            var relativeUri = $"payments/{Uri.EscapeDataString(transactionId)}/capture?synchronized";
            using var httpRequest = CreateHttpRequest(
                HttpMethod.Post,
                relativeUri,
                config.BasicAuthCredentials,
                json);

            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
                logger.LogWarning("Quickpay capture failed for {TransactionId}: {StatusCode} - {Error}",
                    transactionId, response.StatusCode, errorMessage);
                return CaptureFailure.FromStatus((int)response.StatusCode, errorMessage, errorCode);
            }

            var updatedPayment = TryDeserializePayment(responseBody);
            var captureOp = updatedPayment?.Operations?
                .OrderBy(o => o.Id)
                .LastOrDefault(o => string.Equals(o.Type, "capture", StringComparison.OrdinalIgnoreCase));

            if (captureOp is null)
            {
                return CaptureFailure.Unclear("Quickpay capture response did not contain a capture operation.");
            }

            if (captureOp.Pending)
            {
                logger.LogWarning("Quickpay capture operation {OperationId} for {TransactionId} remained pending.",
                    captureOp.Id, transactionId);
                return CaptureFailure.Unclear("Quickpay capture operation is still pending and could not be confirmed synchronously.");
            }

            if (!string.Equals(captureOp.QpStatusCode, ApprovedStatusCode, StringComparison.Ordinal))
            {
                var message = captureOp.QpStatusMsg ?? "Quickpay capture was rejected.";
                return IsRefusedOperation(captureOp)
                    ? PaymentCaptureResult.Failure(message, captureOp.QpStatusCode)
                    : CaptureFailure.Unclear(message);
            }

            var capturedMinor = captureOp.Amount > 0 ? captureOp.Amount : amountMinorUnits;
            var captureTransactionId = captureOp.Id > 0
                ? $"{transactionId}:{captureOp.Id}"
                : transactionId;

            return PaymentCaptureResult.Successful(
                captureTransactionId,
                currencyService.FromMinorUnits(capturedMinor, normalizedCurrency));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Quickpay API while capturing payment {TransactionId}", transactionId);
            return CaptureFailure.FromException(ex, $"Network error communicating with Quickpay: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing Quickpay payment {TransactionId}", transactionId);
            return CaptureFailure.FromException(ex, ex.Message);
        }
    }

    // =====================================================
    // Void / Cancel Authorization
    // =====================================================

    /// <inheritdoc />
    public override async Task<PaymentVoidResult> VoidPaymentAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { BasicAuthCredentials: not null } config)
        {
            return PaymentVoidResult.Failure("Quickpay is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentVoidResult.Failure("Transaction ID is required to void a payment.");
        }

        try
        {
            var relativeUri = $"payments/{Uri.EscapeDataString(transactionId)}/cancel?synchronized";
            using var httpRequest = CreateHttpRequest(
                HttpMethod.Post,
                relativeUri,
                config.BasicAuthCredentials);

            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
                logger.LogWarning("Quickpay cancel failed for {TransactionId}: {StatusCode} - {Error}",
                    transactionId, response.StatusCode, errorMessage);
                return PaymentVoidResult.Failure(errorMessage, errorCode);
            }

            var updatedPayment = TryDeserializePayment(responseBody);
            var cancelOp = updatedPayment?.Operations?
                .OrderBy(o => o.Id)
                .LastOrDefault(o => string.Equals(o.Type, "cancel", StringComparison.OrdinalIgnoreCase));

            if (cancelOp is null)
            {
                return PaymentVoidResult.Failure(
                    "Quickpay cancel response did not contain a cancel operation.",
                    "missing_operation");
            }

            if (cancelOp.Pending)
            {
                logger.LogWarning("Quickpay cancel operation {OperationId} for {TransactionId} remained pending.",
                    cancelOp.Id, transactionId);
                return PaymentVoidResult.Failure(
                    "Quickpay cancel operation is still pending and could not be confirmed synchronously.",
                    "operation_pending");
            }

            if (!string.Equals(cancelOp.QpStatusCode, ApprovedStatusCode, StringComparison.Ordinal))
            {
                return PaymentVoidResult.Failure(
                    cancelOp.QpStatusMsg ?? "Quickpay cancellation was rejected.",
                    cancelOp.QpStatusCode);
            }

            return PaymentVoidResult.Successful(transactionId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Quickpay API while voiding payment {TransactionId}", transactionId);
            return PaymentVoidResult.Failure($"Network error communicating with Quickpay: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error voiding Quickpay payment {TransactionId}", transactionId);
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
        if (_config is not { BasicAuthCredentials: not null } config)
        {
            return RefundResult.Refused("Quickpay is not configured.");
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
            string? normalizedCurrency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
                ? request.CurrencyCode.Trim().ToUpperInvariant()
                : null;
            long amountMinorUnits;

            if (request.Amount.HasValue && !string.IsNullOrWhiteSpace(normalizedCurrency))
            {
                amountMinorUnits = currencyService.ToMinorUnits(request.Amount.Value, normalizedCurrency);
            }
            else
            {
                var (payment, fetchError, fetchCode, _) = await FetchPaymentAsync(
                    request.TransactionId,
                    config.BasicAuthCredentials,
                    cancellationToken);

                if (payment is null)
                {
                    return RefundResult.Refused(
                        fetchError ?? "Failed to retrieve Quickpay payment for refund.",
                        fetchCode);
                }

                normalizedCurrency ??= payment.Currency?.Trim().ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(normalizedCurrency))
                {
                    return RefundResult.Refused("Unable to determine currency for Quickpay refund.");
                }

                if (request.Amount.HasValue)
                {
                    amountMinorUnits = currencyService.ToMinorUnits(request.Amount.Value, normalizedCurrency);
                }
                else
                {
                    amountMinorUnits = CalculateRefundableMinorUnits(payment, request.OriginalAmount, normalizedCurrency);
                    if (amountMinorUnits <= 0)
                    {
                        return RefundResult.Refused("No refundable balance remaining on Quickpay payment.");
                    }
                }
            }

            var payload = new QuickpayAmountRequest { Amount = amountMinorUnits };
            var json = JsonSerializer.Serialize(payload, QuickpayJsonOptions.Default);
            var relativeUri = $"payments/{Uri.EscapeDataString(request.TransactionId)}/refund?synchronized";
            using var httpRequest = CreateHttpRequest(
                HttpMethod.Post,
                relativeUri,
                config.BasicAuthCredentials,
                json);

            isSent = true;
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
                logger.LogWarning("Quickpay refund failed for {TransactionId}: {StatusCode} - {Error}",
                    request.TransactionId, response.StatusCode, errorMessage);
                return RefundFailure.FromStatus((int)response.StatusCode, errorMessage, errorCode);
            }

            var updatedPayment = TryDeserializePayment(responseBody);
            var refundOp = updatedPayment?.Operations?
                .OrderBy(o => o.Id)
                .LastOrDefault(o => string.Equals(o.Type, "refund", StringComparison.OrdinalIgnoreCase));

            if (refundOp is null)
            {
                return RefundResult.Failure(
                    "Quickpay refund response did not contain a refund operation.",
                    "missing_operation");
            }

            if (refundOp.Pending && refundOp.Id <= 0)
            {
                return RefundResult.Failure(
                    "Quickpay refund operation is still pending and could not be confirmed synchronously.",
                    "operation_pending");
            }

            // A pending refund was accepted. The callback reports it when it is refused after all.
            if (!refundOp.Pending && !string.Equals(refundOp.QpStatusCode, ApprovedStatusCode, StringComparison.Ordinal))
            {
                var refusal = refundOp.QpStatusMsg ?? "Quickpay refund was rejected.";
                return new RefundResult
                {
                    IsRefused = IsClearRefusal(refundOp.QpStatusCode),
                    RefundTransactionId = refundOp.Id > 0 ? $"{request.TransactionId}:{refundOp.Id}" : null,
                    ErrorMessage = refusal,
                    ErrorCode = refundOp.QpStatusCode
                };
            }

            var refundedMinor = refundOp.Amount > 0 ? refundOp.Amount : amountMinorUnits;
            var refundTransactionId = refundOp.Id > 0
                ? $"{request.TransactionId}:{refundOp.Id}"
                : $"{request.TransactionId}-refund";

            return RefundResult.Successful(
                refundTransactionId,
                currencyService.FromMinorUnits(refundedMinor, normalizedCurrency));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Quickpay API while refunding payment {TransactionId}", request.TransactionId);
            return RefundFailure.FromException(ex, $"Network error communicating with Quickpay: {ex.Message}", isSent);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Quickpay payment {TransactionId}", request.TransactionId);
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
        if (_config is not { BasicAuthCredentials: not null } config)
        {
            return PaymentLinkResult.Failed("Quickpay is not configured. Please add your API key.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentLinkResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return PaymentLinkResult.Failed("Currency is required for Quickpay payment links.");
        }

        try
        {
            var normalizedCurrency = request.Currency.Trim().ToUpperInvariant();
            var amountMinorUnits = currencyService.ToMinorUnits(request.Amount, normalizedCurrency);

            // Step 1: Create payment resource
            var createPaymentRequest = new QuickpayCreatePaymentRequest
            {
                Currency = normalizedCurrency,
                OrderId = GenerateOrderId(request.InvoiceId),
                Variables = BuildVariables(request.InvoiceId, "merchello-payment-link", methodAlias: null, request.Metadata)
            };

            var (payment, createError, createCode) = await CreatePaymentResourceAsync(
                createPaymentRequest,
                config.BasicAuthCredentials,
                cancellationToken);

            if (payment is null)
            {
                return PaymentLinkResult.Failed(
                    createError ?? "Failed to create Quickpay payment for payment link.",
                    createCode);
            }

            // Step 2: Generate link on the payment
            var linkRequest = new QuickpayCreateLinkRequest
            {
                Amount = amountMinorUnits,
                ContinueUrl = !string.IsNullOrWhiteSpace(request.ReturnUrl) ? request.ReturnUrl.Trim() : null,
                CallbackUrl = IsPublicHttpsUrl(request.WebhookUrl) ? request.WebhookUrl : null,
                AutoCapture = config.AutoCapture,
                Language = config.Language,
                PaymentMethods = config.PaymentMethods,
                CustomerEmail = !string.IsNullOrWhiteSpace(request.CustomerEmail) ? request.CustomerEmail : null
            };

            var (linkUrl, linkError, linkCode) = await CreatePaymentWindowLinkAsync(
                payment.Id,
                linkRequest,
                config.BasicAuthCredentials,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(linkUrl))
            {
                return PaymentLinkResult.Failed(
                    linkError ?? "Failed to generate Quickpay payment link.",
                    linkCode);
            }

            return PaymentLinkResult.Created(
                paymentUrl: linkUrl,
                providerLinkId: payment.Id.ToString(CultureInfo.InvariantCulture));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "HTTP error calling Quickpay API while creating payment link");
            return PaymentLinkResult.Failed($"Network error communicating with Quickpay: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Quickpay payment link");
            return PaymentLinkResult.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    public override async Task<bool> DeactivatePaymentLinkAsync(
        string providerLinkId,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { BasicAuthCredentials: not null } config ||
            string.IsNullOrWhiteSpace(providerLinkId))
        {
            return false;
        }

        try
        {
            var relativeUri = $"payments/{Uri.EscapeDataString(providerLinkId)}/link";
            using var httpRequest = CreateHttpRequest(HttpMethod.Delete, relativeUri, config.BasicAuthCredentials);
            using var response = await SendAsync(httpRequest, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            // A link can be used until the payment is completed: https://learn.quickpay.net/tech-talk/payments/link/
            var (payment, _, _, _) = await FetchPaymentAsync(providerLinkId, config.BasicAuthCredentials, cancellationToken);
            return payment is { Accepted: true };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deactivate Quickpay payment link {ProviderLinkId}", providerLinkId);
            return false;
        }
    }

    // =====================================================
    // Webhooks (QuickPay-Checksum-Sha256)
    // =====================================================

    /// <inheritdoc />
    public override Task<bool> ValidateWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        var config = _config;

        // Only allow backoffice webhook tester bypass when explicitly configured in test mode
        if (HasSkipValidationHeader(headers) && config?.IsTestMode == true)
        {
            return Task.FromResult(true);
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            return Task.FromResult(false);
        }

        var privateKey = config?.PrivateKey;
        if (string.IsNullOrWhiteSpace(privateKey))
        {
            logger.LogWarning("Quickpay webhook validation failed: privateKey is not configured.");
            return Task.FromResult(false);
        }

        if (!TryGetHeader(headers, ChecksumHeader, out var providedChecksum))
        {
            logger.LogWarning("Quickpay webhook validation failed: missing {Header} header.", ChecksumHeader);
            return Task.FromResult(false);
        }

        var expectedChecksum = ComputeChecksumHex(payload, privateKey);
        var normalizedProvided = providedChecksum.Trim().ToLowerInvariant();
        var isValid = FixedTimeEqualsUtf8(normalizedProvided, expectedChecksum);

        if (!isValid)
        {
            logger.LogWarning("Quickpay webhook validation failed: checksum mismatch.");
        }

        return Task.FromResult(isValid);
    }

    /// <inheritdoc />
    public override Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        var skipValidation = HasSkipValidationHeader(headers) && config?.IsTestMode == true;

        if (!skipValidation && (config is null || string.IsNullOrWhiteSpace(config.PrivateKey)))
        {
            return Task.FromResult(WebhookProcessingResult.Failure("Quickpay is not configured."));
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            return Task.FromResult(WebhookProcessingResult.Failure("Empty Quickpay webhook payload."));
        }

        try
        {
            var payment = JsonSerializer.Deserialize<QuickpayPaymentResponse>(payload, QuickpayJsonOptions.Default);
            if (payment is null || (payment.Id <= 0 && string.IsNullOrWhiteSpace(payment.State)))
            {
                return Task.FromResult(WebhookProcessingResult.Failure("Invalid Quickpay webhook payload."));
            }

            if (!skipValidation && config is { IsTestMode: false } && payment.TestMode)
            {
                logger.LogWarning(
                    "Rejected Quickpay test-mode webhook for payment {PaymentId} on live store configuration.",
                    payment.Id);
                return Task.FromResult(WebhookProcessingResult.Failure(
                    "Test-mode Quickpay webhooks cannot be accepted in live mode."));
            }

            var transactionId = payment.Id.ToString(CultureInfo.InvariantCulture);
            var invoiceId = TryExtractInvoiceId(payment.Variables);
            var currency = !string.IsNullOrWhiteSpace(payment.Currency)
                ? payment.Currency.Trim().ToUpperInvariant()
                : null;

            var latestCompletedOp = payment.Operations?
                .Where(o => !o.Pending)
                .OrderBy(o => o.Id)
                .LastOrDefault();

            if (latestCompletedOp is null)
            {
                return Task.FromResult(WebhookProcessingResult.Successful(
                    eventType: WebhookEventType.Unknown,
                    transactionId: transactionId,
                    invoiceId: invoiceId,
                    eventId: $"{transactionId}:pending",
                    currencyCode: currency));
            }

            var eventId = $"{transactionId}:{latestCompletedOp.Id}";
            decimal? amount = !string.IsNullOrWhiteSpace(currency)
                ? currencyService.FromMinorUnits(latestCompletedOp.Amount, currency)
                : null;
            var normalizedOpType = latestCompletedOp.Type?.Trim().ToLowerInvariant();

            // The operation can fail while the payment stands, and a second capture has only its own amount
            var isApproved = IsApproved(latestCompletedOp);
            if (currency is not null &&
                (normalizedOpType is "capture" or "session" ||
                 (isApproved ? normalizedOpType == "cancel" : normalizedOpType == "authorize")) &&
                ReadPaymentState(payment, currency) is { } state)
            {
                if (!isApproved)
                {
                    logger.LogWarning(
                        "Quickpay {OperationType} (OpId={OperationId}) for payment {PaymentId} failed with status {QpStatusCode} ({QpStatusMsg}).",
                        latestCompletedOp.Type,
                        latestCompletedOp.Id,
                        transactionId,
                        latestCompletedOp.QpStatusCode,
                        latestCompletedOp.QpStatusMsg);
                }

                return Task.FromResult(new WebhookProcessingResult
                {
                    Success = true,
                    EventType = state.EventType,
                    EventId = eventId,
                    TransactionId = transactionId,
                    InvoiceId = invoiceId,
                    Amount = state.Amount,
                    CurrencyCode = currency,
                    IsAuthorizedOnly = state.IsAuthorizedOnly,
                    IsCapturedTotal = state is { EventType: WebhookEventType.PaymentCompleted, IsAuthorizedOnly: false },
                    Reason = isApproved ? null : latestCompletedOp.QpStatusMsg
                });
            }

            // Non-20000 Quickpay status codes: map authorize/capture/session to PaymentFailed, a refused refund to
            // RefundFailed and any other refund to RefundUnclear; map a failed cancel (and other secondary operations) to
            // Unknown with a warning log.
            if (!isApproved)
            {
                var failedEventType = normalizedOpType switch
                {
                    "authorize" or "capture" or "session" => WebhookEventType.PaymentFailed,
                    "refund" => IsClearRefusal(latestCompletedOp.QpStatusCode) ? WebhookEventType.RefundFailed : WebhookEventType.RefundUnclear,
                    _ => WebhookEventType.Unknown
                };

                var isRefund = failedEventType is WebhookEventType.RefundFailed or WebhookEventType.RefundUnclear;

                if (failedEventType == WebhookEventType.Unknown)
                {
                    logger.LogWarning(
                        "Quickpay webhook operation '{OperationType}' (OpId={OperationId}) for payment {PaymentId} failed with status {QpStatusCode} ({QpStatusMsg}); ignoring as Unknown.",
                        latestCompletedOp.Type,
                        latestCompletedOp.Id,
                        transactionId,
                        latestCompletedOp.QpStatusCode,
                        latestCompletedOp.QpStatusMsg);
                }

                return Task.FromResult(WebhookProcessingResult.Successful(
                    eventType: failedEventType,
                    transactionId: isRefund ? eventId : transactionId,
                    invoiceId: invoiceId,
                    amount: amount,
                    eventId: eventId,
                    currencyCode: currency,
                    originalTransactionId: isRefund ? transactionId : null,
                    reason: latestCompletedOp.QpStatusMsg));
            }

            var eventType = normalizedOpType switch
            {
                "capture" => WebhookEventType.PaymentCompleted,
                "authorize" => payment.Accepted ? WebhookEventType.PaymentCompleted : WebhookEventType.PaymentFailed,
                "refund" => WebhookEventType.RefundCompleted,
                "cancel" => WebhookEventType.PaymentCancelled,
                "chargeback" => WebhookEventType.DisputeOpened,
                _ => WebhookEventType.Unknown
            };

            var resultTransactionId = normalizedOpType is "refund" or "chargeback"
                ? $"{transactionId}:{latestCompletedOp.Id}"
                : transactionId;
            var originalTransactionId = normalizedOpType is "refund" or "chargeback"
                ? transactionId
                : null;

            return Task.FromResult(WebhookProcessingResult.Successful(
                eventType: eventType,
                transactionId: resultTransactionId,
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId,
                currencyCode: currency,
                originalTransactionId: originalTransactionId,
                reason: normalizedOpType == "chargeback" ? DescribeChargeback(latestCompletedOp.QpStatusMsg) : null,
                isAuthorizedOnly: normalizedOpType == "authorize" && payment.Accepted));
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid JSON in Quickpay webhook payload");
            return Task.FromResult(WebhookProcessingResult.Failure($"Invalid JSON in Quickpay webhook payload: {ex.Message}"));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing Quickpay webhook");
            return Task.FromResult(WebhookProcessingResult.Failure($"Error processing Quickpay webhook: {ex.Message}"));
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
                EventType = "capture",
                DisplayName = "Payment Captured",
                Description = "Fired when a Quickpay payment is captured (auto-capture or manual capture).",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "authorize",
                DisplayName = "Payment Authorized",
                Description = "Fired when a Quickpay payment is authorized and accepted.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "refund",
                DisplayName = "Payment Refunded",
                Description = "Fired when a Quickpay payment is refunded (full or partial).",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            },
            new()
            {
                EventType = "cancel",
                DisplayName = "Payment Cancelled",
                Description = "Fired when an authorized Quickpay payment is cancelled.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCancelled
            },
            new()
            {
                EventType = "rejected",
                DisplayName = "Payment Rejected",
                Description = "Fired when a Quickpay authorization or capture is declined by the acquirer.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "chargeback",
                DisplayName = "Payment Chargeback",
                Description = "Fired when a chargeback/dispute is opened on a captured Quickpay payment.",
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
        var privateKey = _config?.PrivateKey;

        if (!string.IsNullOrWhiteSpace(parameters.CustomPayload))
        {
            var customHeaders = new Dictionary<string, string>
            {
                ["Content-Type"] = "application/json",
                [ChecksumHeader] = !string.IsNullOrWhiteSpace(privateKey)
                    ? ComputeChecksumHex(parameters.CustomPayload, privateKey)
                    : "test_checksum_for_simulation"
            };

            return ValueTask.FromResult<(string, IDictionary<string, string>)>((parameters.CustomPayload, customHeaders));
        }

        var paymentId = long.TryParse(parameters.TransactionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId) && parsedId > 0
            ? parsedId
            : Random.Shared.Next(10_000_000, 99_999_999);

        var invoiceId = parameters.InvoiceId ?? Guid.NewGuid();
        var currency = string.IsNullOrWhiteSpace(parameters.Currency)
            ? "DKK"
            : parameters.Currency.Trim().ToUpperInvariant();
        var minorAmount = currencyService.ToMinorUnits(parameters.Amount, currency);
        var normalizedEvent = parameters.EventType.Trim().ToLowerInvariant();

        var (accepted, state, balance, operations) = normalizedEvent switch
        {
            "authorize" => (
                true,
                "new",
                0L,
                new List<QuickpayOperation>
                {
                    new()
                    {
                        Id = 1,
                        Type = "authorize",
                        Amount = minorAmount,
                        Pending = false,
                        QpStatusCode = ApprovedStatusCode,
                        QpStatusMsg = "Approved",
                        AqStatusCode = "000",
                        AqStatusMsg = "Approved"
                    }
                }),
            "refund" => (
                true,
                "processed",
                0L,
                new List<QuickpayOperation>
                {
                    new()
                    {
                        Id = 1,
                        Type = "authorize",
                        Amount = minorAmount,
                        Pending = false,
                        QpStatusCode = ApprovedStatusCode,
                        QpStatusMsg = "Approved"
                    },
                    new()
                    {
                        Id = 2,
                        Type = "capture",
                        Amount = minorAmount,
                        Pending = false,
                        QpStatusCode = ApprovedStatusCode,
                        QpStatusMsg = "Approved"
                    },
                    new()
                    {
                        Id = 3,
                        Type = "refund",
                        Amount = minorAmount,
                        Pending = false,
                        QpStatusCode = ApprovedStatusCode,
                        QpStatusMsg = "Approved"
                    }
                }),
            "cancel" => (
                false,
                "cancelled",
                0L,
                new List<QuickpayOperation>
                {
                    new()
                    {
                        Id = 1,
                        Type = "authorize",
                        Amount = minorAmount,
                        Pending = false,
                        QpStatusCode = ApprovedStatusCode,
                        QpStatusMsg = "Approved"
                    },
                    new()
                    {
                        Id = 2,
                        Type = "cancel",
                        Amount = minorAmount,
                        Pending = false,
                        QpStatusCode = ApprovedStatusCode,
                        QpStatusMsg = "Approved"
                    }
                }),
            "rejected" => (
                false,
                "rejected",
                0L,
                new List<QuickpayOperation>
                {
                    new()
                    {
                        Id = 1,
                        Type = "authorize",
                        Amount = minorAmount,
                        Pending = false,
                        QpStatusCode = "40000",
                        QpStatusMsg = "Rejected By Acquirer",
                        AqStatusCode = "05",
                        AqStatusMsg = "Do not honor"
                    }
                }),
            "chargeback" => (
                true,
                "processed",
                0L,
                new List<QuickpayOperation>
                {
                    new()
                    {
                        Id = 1,
                        Type = "authorize",
                        Amount = minorAmount,
                        Pending = false,
                        QpStatusCode = ApprovedStatusCode,
                        QpStatusMsg = "Approved"
                    },
                    new()
                    {
                        Id = 2,
                        Type = "capture",
                        Amount = minorAmount,
                        Pending = false,
                        QpStatusCode = ApprovedStatusCode,
                        QpStatusMsg = "Approved"
                    },
                    new()
                    {
                        Id = 3,
                        Type = "chargeback",
                        Amount = minorAmount,
                        Pending = false,
                        QpStatusCode = ApprovedStatusCode,
                        QpStatusMsg = "Chargeback"
                    }
                }),
            _ => (
                true,
                "processed",
                minorAmount,
                new List<QuickpayOperation>
                {
                    new()
                    {
                        Id = 1,
                        Type = "authorize",
                        Amount = minorAmount,
                        Pending = false,
                        QpStatusCode = ApprovedStatusCode,
                        QpStatusMsg = "Approved"
                    },
                    new()
                    {
                        Id = 2,
                        Type = "capture",
                        Amount = minorAmount,
                        Pending = false,
                        QpStatusCode = ApprovedStatusCode,
                        QpStatusMsg = "Approved"
                    }
                })
        };

        var callbackPayload = new
        {
            id = paymentId,
            order_id = GenerateOrderId(invoiceId),
            accepted,
            test_mode = _config?.IsTestMode ?? true,
            state,
            currency,
            balance,
            variables = new Dictionary<string, string>
            {
                ["invoice_id"] = invoiceId.ToString(),
                ["source"] = "merchello"
            },
            operations
        };

        var payload = JsonSerializer.Serialize(callbackPayload, QuickpayJsonOptions.Default);
        var headers = new Dictionary<string, string>
        {
            ["Content-Type"] = "application/json",
            [ChecksumHeader] = !string.IsNullOrWhiteSpace(privateKey)
                ? ComputeChecksumHex(payload, privateKey)
                : "test_checksum_for_simulation"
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

    internal static string GenerateOrderId(Guid invoiceId)
    {
        var baseId = (invoiceId == Guid.Empty ? Guid.NewGuid() : invoiceId).ToString("N")[..16];
        var suffix = Guid.NewGuid().ToString("N")[..4];
        return $"{baseId}{suffix}";
    }

    private async Task<(QuickpayPaymentResponse? Payment, string? ErrorMessage, string? ErrorCode)> CreatePaymentResourceAsync(
        QuickpayCreatePaymentRequest createRequest,
        string basicAuthCredentials,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(createRequest, QuickpayJsonOptions.Default);
        using var httpRequest = CreateHttpRequest(HttpMethod.Post, "payments", basicAuthCredentials, json);
        using var response = await SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
            logger.LogWarning("Quickpay payment creation failed: {StatusCode} - {Error}", response.StatusCode, errorMessage);
            return (null, errorMessage, errorCode);
        }

        var payment = TryDeserializePayment(responseBody);
        if (payment is null || payment.Id <= 0)
        {
            logger.LogWarning("Quickpay payment creation returned an invalid response: {Response}", responseBody);
            return (null, "Quickpay did not return a valid payment ID.", null);
        }

        return (payment, null, null);
    }

    private async Task<(string? Url, string? ErrorMessage, string? ErrorCode)> CreatePaymentWindowLinkAsync(
        long paymentId,
        QuickpayCreateLinkRequest linkRequest,
        string basicAuthCredentials,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(linkRequest, QuickpayJsonOptions.Default);
        var relativeUri = $"payments/{paymentId.ToString(CultureInfo.InvariantCulture)}/link";
        using var httpRequest = CreateHttpRequest(HttpMethod.Put, relativeUri, basicAuthCredentials, json);
        using var response = await SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
            logger.LogWarning("Quickpay payment link creation failed for {PaymentId}: {StatusCode} - {Error}",
                paymentId, response.StatusCode, errorMessage);
            return (null, errorMessage, errorCode);
        }

        var linkResponse = JsonSerializer.Deserialize<QuickpayPaymentLinkResponse>(responseBody, QuickpayJsonOptions.Default);
        var linkUrl = linkResponse?.Url;
        if (string.IsNullOrWhiteSpace(linkUrl))
        {
            logger.LogWarning("Quickpay payment link creation returned no URL for {PaymentId}: {Response}", paymentId, responseBody);
            return (null, "Quickpay did not return a valid payment window URL.", null);
        }

        return (linkUrl, null, null);
    }

    private async Task<(QuickpayPaymentResponse? Payment, string? ErrorMessage, string? ErrorCode, bool IsUnconfirmed)> FetchPaymentAsync(
        string paymentId,
        string basicAuthCredentials,
        CancellationToken cancellationToken)
    {
        var relativeUri = $"payments/{Uri.EscapeDataString(paymentId)}";
        using var httpRequest = CreateHttpRequest(HttpMethod.Get, relativeUri, basicAuthCredentials);
        using var response = await SendAsync(httpRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var (errorMessage, errorCode) = ParseErrorResponse(responseBody, response.StatusCode);
            logger.LogWarning("Quickpay payment lookup failed for {PaymentId}: {StatusCode} - {Error}",
                paymentId, response.StatusCode, errorMessage);
            return (null, errorMessage, errorCode, IsUnconfirmedLookupStatus(response.StatusCode));
        }

        var payment = TryDeserializePayment(responseBody);
        if (payment is null)
        {
            return (null, "Quickpay returned an empty payment response.", null, true);
        }

        return (payment, null, null, false);
    }

    private static bool IsUnconfirmedLookupStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests ||
        (int)statusCode >= 500;

    private static QuickpayPaymentResponse? TryDeserializePayment(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<QuickpayPaymentResponse>(responseBody, QuickpayJsonOptions.Default);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private HttpClient GetHttpClient() =>
        httpClientFactory?.CreateClient(HttpClientName) ?? FallbackHttpClient.Value;

    private static HttpRequestMessage CreateHttpRequest(
        HttpMethod method,
        string relativeUri,
        string basicAuthCredentials,
        string? jsonBody = null)
    {
        var request = new HttpRequestMessage(method, new Uri(BaseUri, relativeUri));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicAuthCredentials);
        request.Headers.TryAddWithoutValidation("Accept-Version", ApiVersion);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        GetHttpClient().SendAsync(request, cancellationToken);

    private static long CalculateRemainingCapturableMinorUnits(QuickpayPaymentResponse payment)
    {
        var operations = payment.Operations;
        if (operations is { Count: > 0 })
        {
            var authorizedMinor = operations
                .Where(o => !o.Pending &&
                            string.Equals(o.Type, "authorize", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(o.QpStatusCode, ApprovedStatusCode, StringComparison.Ordinal))
                .Sum(o => o.Amount);

            if (authorizedMinor <= 0)
            {
                return 0L;
            }

            var capturedMinor = operations
                .Where(o => !o.Pending &&
                            string.Equals(o.Type, "capture", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(o.QpStatusCode, ApprovedStatusCode, StringComparison.Ordinal))
                .Sum(o => o.Amount);

            return Math.Max(0L, authorizedMinor - Math.Max(capturedMinor, payment.Balance));
        }

        return 0L;
    }

    /// <summary>
    /// Whether the operation was refused. The other codes, 50000 and 50300, say that Quickpay or the acquirer had a problem,
    /// so the money may have moved.
    /// </summary>
    private static bool IsClearRefusal(string? statusCode) =>
        statusCode is "40000" or "40001" or "40002" or "40003" or "40004" or "40300";

    private long CalculateRefundableMinorUnits(
        QuickpayPaymentResponse payment,
        decimal? originalAmount,
        string currency)
    {
        if (payment.Balance > 0)
        {
            return payment.Balance;
        }

        var operations = payment.Operations;
        if (operations is { Count: > 0 })
        {
            var capturedMinor = operations
                .Where(o => !o.Pending &&
                            string.Equals(o.Type, "capture", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(o.QpStatusCode, ApprovedStatusCode, StringComparison.Ordinal))
                .Sum(o => o.Amount);

            var refundedMinor = operations
                .Where(o => !o.Pending &&
                            string.Equals(o.Type, "refund", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(o.QpStatusCode, ApprovedStatusCode, StringComparison.Ordinal))
                .Sum(o => o.Amount);

            var netCaptured = capturedMinor - refundedMinor;
            if (netCaptured > 0)
            {
                return netCaptured;
            }
        }

        return originalAmount is > 0m
            ? currencyService.ToMinorUnits(originalAmount.Value, currency)
            : 0L;
    }

    /// <summary>
    /// Builds the basket Klarna requires. Its total must equal the payment amount, so part payments (no order lines),
    /// discounted baskets and any mismatch are sent as one line for the full amount.
    /// </summary>
    private List<QuickpayBasketItem> BuildBasket(PaymentRequest request, long amountMinorUnits, string currency)
    {
        var basket = (request.OrderLines ?? [])
            .Select((line, index) => new QuickpayBasketItem
            {
                Quantity = line.Quantity,
                ItemNumber = string.IsNullOrWhiteSpace(line.Sku)
                    ? (index + 1).ToString(CultureInfo.InvariantCulture)
                    : line.Sku.Trim(),
                ItemName = string.IsNullOrWhiteSpace(line.Name) ? "Item" : line.Name.Trim(),
                ItemPrice = currencyService.ToMinorUnits(line.UnitPrice, currency),
                VatRate = line.TaxRate / 100m
            })
            .ToList();

        if (basket.Count > 0 &&
            basket.All(item => item.ItemPrice >= 0) &&
            basket.Sum(item => item.ItemPrice * item.Quantity) == amountMinorUnits)
        {
            return basket;
        }

        var vatRate = request.TaxAmount is { } tax && tax > 0m && tax < request.Amount
            ? Math.Round(tax / (request.Amount - tax), 4, MidpointRounding.AwayFromZero)
            : 0m;

        return
        [
            new QuickpayBasketItem
            {
                Quantity = 1,
                ItemNumber = "order",
                ItemName = string.IsNullOrWhiteSpace(request.Description) ? "Order" : request.Description.Trim(),
                ItemPrice = amountMinorUnits,
                VatRate = vatRate
            }
        ];
    }

    private static string? ResolvePaymentMethods(string? methodAlias, string? configuredOverride)
    {
        if (!string.IsNullOrWhiteSpace(methodAlias))
        {
            var mapped = methodAlias.Trim().ToLowerInvariant() switch
            {
                "creditcard" => "creditcard",
                "mobilepay" => "mobilepay",
                "klarna" => "klarna-payments",
                "viabill" => "viabill",
                _ => null
            };

            if (mapped is not null)
            {
                return mapped;
            }
        }

        return string.IsNullOrWhiteSpace(configuredOverride) ? null : configuredOverride;
    }

    private static Dictionary<string, string> BuildVariables(
        Guid invoiceId,
        string source,
        string? methodAlias,
        Dictionary<string, string>? metadata)
    {
        var variables = new Dictionary<string, string>();

        if (metadata is not null)
        {
            foreach (var kvp in metadata)
            {
                variables[kvp.Key] = kvp.Value;
            }
        }

        // Enforce canonical correlation variables last so custom metadata cannot overwrite them
        variables["invoice_id"] = invoiceId.ToString();
        variables["source"] = source;

        if (!string.IsNullOrWhiteSpace(methodAlias))
        {
            variables["method_alias"] = methodAlias;
        }

        return variables;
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

    private static Guid? TryExtractInvoiceId(JsonElement? variables)
    {
        if (variables is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }

        foreach (var property in obj.EnumerateObject())
        {
            if ((string.Equals(property.Name, "invoice_id", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(property.Name, "invoiceId", StringComparison.OrdinalIgnoreCase)) &&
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
                var error = JsonSerializer.Deserialize<QuickpayErrorResponse>(responseBody, QuickpayJsonOptions.Default);
                if (error is not null && !string.IsNullOrWhiteSpace(error.Message))
                {
                    string? code = error.ErrorCode switch
                    {
                        { ValueKind: JsonValueKind.String } s => s.GetString(),
                        { ValueKind: JsonValueKind.Number } n => n.GetRawText(),
                        _ => ((int)statusCode).ToString(CultureInfo.InvariantCulture)
                    };

                    return (error.Message, code);
                }
            }
            catch (JsonException)
            {
                // Non-JSON error body; fall back to HTTP status error
            }
        }

        return ($"Quickpay API request failed with status {(int)statusCode} ({statusCode}).", ((int)statusCode).ToString(CultureInfo.InvariantCulture));
    }

    private static string ComputeChecksumHex(string payload, string privateKey)
    {
        var hash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(privateKey),
            Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool FixedTimeEqualsUtf8(string a, string b)
    {
        var aBytes = Encoding.UTF8.GetBytes(a);
        var bBytes = Encoding.UTF8.GetBytes(b);
        return aBytes.Length == bBytes.Length && CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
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

    private sealed record QuickpayConfiguration(
        string? ApiKey,
        string? BasicAuthCredentials,
        string? PrivateKey,
        bool AutoCapture,
        string Language,
        string? PaymentMethods,
        bool IsTestMode);
}
