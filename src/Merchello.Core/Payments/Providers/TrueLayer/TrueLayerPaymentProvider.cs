using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.TrueLayer.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Providers.TrueLayer;

/// <summary>
/// TrueLayer Open Banking payment provider using TrueLayer Payments API v3 (Hosted Payment Page).
/// Supports Pay by Bank (UK Faster Payments &amp; EU SEPA Instant) into a TrueLayer Merchant Account,
/// full and partial closed-loop refunds, ES512 detached JWS request signing, and JWKS webhook verification.
/// </summary>
public partial class TrueLayerPaymentProvider(
    ILogger<TrueLayerPaymentProvider> logger,
    ICurrencyService? currencyService = null,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase
{
    private const string ProviderAlias = Constants.PaymentProviders.Aliases.TrueLayer;
    private const string MethodAlias = Constants.PaymentProviders.MethodAliases.TrueLayerPayByBank;
    private const string HttpClientName = "TrueLayer";
    private const string SkipValidationHeader = "X-Merchello-Skip-Validation";
    private const string InternalRequestPathHeader = "X-Merchello-Internal-Request-Path";

    private const string ProductionAuthBaseUrl = "https://auth.truelayer.com";
    private const string SandboxAuthBaseUrl = "https://auth.truelayer-sandbox.com";
    private const string ProductionApiBaseUrl = "https://api.truelayer.com";
    private const string SandboxApiBaseUrl = "https://api.truelayer-sandbox.com";
    private const string ProductionHppBaseUrl = "https://payment.truelayer.com/payments";
    private const string SandboxHppBaseUrl = "https://payment.truelayer-sandbox.com/payments";

    private const string SettlementTriggerSettled = "settled";
    private const string SettlementTriggerExecuted = "executed";
    private const int MaxStatementReferenceLength = 18;
    private const int MaxAccountHolderNameLength = 40;
    private const int MaxAddressFieldLength = 50;
    private const int MaxPostalCodeLength = 20;
    private const int MaxMetadataEntries = 10;
    private const int MaxMetadataKeyLength = 40;
    private const int MaxMetadataValueLength = 500;

    private static readonly TimeSpan TokenRefreshBuffer = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan JwksCacheDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan JwksForcedRefreshCooldown = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> SupportedCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "GBP", "EUR", "PLN", "NOK"
    };

    private static readonly HashSet<string> EuroCountryCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "IE", "FR", "DE", "ES", "NL", "BE", "AT", "FI", "IT", "PT", "LT"
    };

    private static readonly Lazy<HttpClient> FallbackHttpClient = new(() =>
        new HttpClient(UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli))
        {
            Timeout = TimeSpan.FromSeconds(30)
        });

    [GeneratedRegex(@"[^A-Za-z0-9 \-]", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeReferenceCharsRegex();

    [GeneratedRegex(@"^\+[1-9][0-9]{6,14}$", RegexOptions.CultureInvariant)]
    private static partial Regex E164PhoneRegex();

    private sealed record TrueLayerConfig(
        string? ClientId,
        string? ClientSecret,
        string? SigningKeyId,
        string? PrivateKeyPem,
        string? MerchantAccountId,
        string? AccountHolderName,
        string? ReturnUri,
        string SettlementTrigger,
        string AuthBaseUrl,
        string ApiBaseUrl,
        string HppBaseUrl,
        bool IsTestMode)
    {
        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(ClientId) &&
            !string.IsNullOrWhiteSpace(ClientSecret) &&
            !string.IsNullOrWhiteSpace(SigningKeyId) &&
            !string.IsNullOrWhiteSpace(PrivateKeyPem);

        public bool CompleteOnExecuted =>
            string.Equals(SettlementTrigger, SettlementTriggerExecuted, StringComparison.OrdinalIgnoreCase);
    }

    // Bound to the configuration that obtained it so a call in flight during reconfiguration can't leak old credentials
    private sealed record CachedToken(TrueLayerConfig Config, string AccessToken, DateTimeOffset ExpiresAtUtc);
    private sealed record CachedJwks(string Url, IReadOnlyList<TrueLayerJwkKey> Keys, DateTimeOffset FetchedAtUtc);

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _jwksLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _merchantAccountIdCache = new(StringComparer.OrdinalIgnoreCase);

    private volatile TrueLayerConfig? _config;
    private CachedToken? _cachedToken;
    private CachedJwks? _cachedJwks;
    private DateTimeOffset _lastForcedJwksRefreshUtc = DateTimeOffset.MinValue;

    /// <summary>
    /// Optional time provider seam for deterministic unit testing of webhook replay protection and caching.
    /// </summary>
    internal Func<DateTimeOffset> UtcNowProvider { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>
    /// Whether the provider is configured in sandbox/test mode.
    /// </summary>
    public bool IsTestMode => _config?.IsTestMode ?? Configuration?.IsTestMode ?? true;

    /// <inheritdoc />
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "TrueLayer",
        Icon = "icon-bank",
        IconHtml = ProviderBrandLogoCatalog.TrueLayer,
        Description = "Accept instant Pay by Bank (Open Banking) payments across the UK and Europe via TrueLayer Payments API v3, with instant closed-loop refunds.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsRefundIdempotency = true,
        SupportsAuthAndCapture = false,
        RequiresWebhook = true,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## TrueLayer Setup Instructions

            ### 1. Create a TrueLayer Application

            1. Sign in to the [TrueLayer Console](https://console.truelayer.com) (toggle **Sandbox** for testing or **Live** for production)
            2. Create an application with the **Payments** API enabled
            3. Copy your **Client ID** (`sandbox-...` in Sandbox) and **Client Secret**

            ### 2. Generate & Upload an ES512 Signing Key Pair

            TrueLayer Payments API v3 requires all mutating requests to be signed with an EC P-521 (ES512) private key:

            ```bash
            openssl ecparam -name secp521r1 -genkey -noout -out ec512-private-key.pem
            openssl ec -in ec512-private-key.pem -pubout -out ec512-public-key.pem
            ```

            1. Upload `ec512-public-key.pem` under **Payments → Settings → Signing Keys** in the TrueLayer Console
            2. Copy the generated **Key ID (`kid`)** into **Signing Key ID**
            3. Paste the contents of `ec512-private-key.pem` into **Private Key (PEM)**

            ### 3. Configure Merchant Account & Redirect URI

            - **Merchant Account ID**: Optional. Leave blank to auto-resolve your GBP/EUR TrueLayer Merchant Account by currency via `GET /v3/merchant-accounts`, or enter a specific Merchant Account UUID.
            - **Allowed Redirect URI (Important)**: TrueLayer enforces exact matching on Redirect URIs. Register your storefront return URL under **Settings → Redirect URIs** in the TrueLayer Console:
              ```
              https://your-site.com/checkout/return
              ```
              If you run a custom checkout path or multi-store prefix, register that exact URL and optionally enter it in **Return URI**.

            ### 4. Configure Webhooks

            Set your **Webhook URI** in **Payments → Settings** to:
            ```
            https://your-site.com/umbraco/merchello/webhooks/payments/truelayer
            ```
            For **Multi-Store** setups with per-store TrueLayer credentials, use the store-scoped webhook URL:
            ```
            https://your-site.com/umbraco/merchello/webhooks/payments/truelayer/{storeKey}
            ```
            Merchello verifies incoming `Tl-Signature` ES512 headers automatically against TrueLayer's official JWKS endpoint (`webhooks.truelayer.com` / `webhooks.truelayer-sandbox.com`).

            ### 5. Going Live

            1. Switch to **Live** in the TrueLayer Console, upload a production signing key, and register your production Redirect URI and Webhook URI
            2. Replace your `sandbox-...` Client ID, Client Secret, Signing Key ID, and Private Key with live credentials
            3. Uncheck **Test Mode** in provider settings
            """
    };

    /// <inheritdoc />
    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = MethodAlias,
            DisplayName = "Pay by Bank",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.TrueLayer,
            CheckoutIconHtml = ProviderBrandLogoCatalog.PayByBank,
            Description = "Pay directly and securely from your bank account via Open Banking.",
            IntegrationType = PaymentIntegrationType.Redirect,
            IsExpressCheckout = false,
            ShowInCheckoutByDefault = true,
            DefaultSortOrder = 25,
            MethodType = PaymentMethodTypes.BankTransfer,
            SupportsSubscriptions = false,
            SupportedRegions =
            [
                new PaymentMethodRegion { Code = "GB", Name = "United Kingdom" },
                new PaymentMethodRegion { Code = "IE", Name = "Ireland" },
                new PaymentMethodRegion { Code = "FR", Name = "France" },
                new PaymentMethodRegion { Code = "DE", Name = "Germany" },
                new PaymentMethodRegion { Code = "ES", Name = "Spain" },
                new PaymentMethodRegion { Code = "NL", Name = "Netherlands" },
                new PaymentMethodRegion { Code = "BE", Name = "Belgium" },
                new PaymentMethodRegion { Code = "AT", Name = "Austria" },
                new PaymentMethodRegion { Code = "FI", Name = "Finland" },
                new PaymentMethodRegion { Code = "IT", Name = "Italy" },
                new PaymentMethodRegion { Code = "PT", Name = "Portugal" },
                new PaymentMethodRegion { Code = "LT", Name = "Lithuania" },
                new PaymentMethodRegion { Code = "PL", Name = "Poland" },
                new PaymentMethodRegion { Code = "NO", Name = "Norway" }
            ]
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
                Key = Constants.PaymentProviders.ConfigKeys.ClientId,
                Label = "Client ID",
                Description = "TrueLayer application Client ID (sandbox-... in Test Mode)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "sandbox-yourapp-123456"
            },
            new()
            {
                Key = Constants.PaymentProviders.ConfigKeys.ClientSecret,
                Label = "Client Secret",
                Description = "TrueLayer application Client Secret",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Enter your TrueLayer client secret"
            },
            new()
            {
                Key = Constants.PaymentProviders.ConfigKeys.SigningKeyId,
                Label = "Signing Key ID (kid)",
                Description = "Key ID (UUID) of the EC P-521 public key uploaded to TrueLayer Console",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx"
            },
            new()
            {
                Key = Constants.PaymentProviders.ConfigKeys.PrivateKey,
                Label = "Private Key (PEM)",
                Description = "EC P-521 (ES512) private key in PEM format used to sign Payments API v3 requests",
                FieldType = ConfigurationFieldType.Textarea,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "-----BEGIN PRIVATE KEY-----"
            },
            new()
            {
                Key = Constants.PaymentProviders.ConfigKeys.MerchantAccountId,
                Label = "Merchant Account ID",
                Description = "Optional TrueLayer Merchant Account UUID. Leave blank to auto-detect by currency (GBP/EUR).",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "Optional - auto-resolved by currency"
            },
            new()
            {
                Key = "accountHolderName",
                Label = "Account Holder Name",
                Description = "Optional business name shown on the customer's bank authorization screen",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "Your Store Name"
            },
            new()
            {
                Key = "returnUri",
                Label = "Return URI Override",
                Description = "Optional exact Redirect URI registered in TrueLayer Console (defaults to storefront /checkout/return)",
                FieldType = ConfigurationFieldType.Url,
                IsRequired = false,
                Placeholder = "https://your-site.com/checkout/return"
            },
            new()
            {
                Key = "settlementTrigger",
                Label = "Payment Completion Trigger",
                Description = "Choose whether to mark orders paid when funds settle in your Merchant Account (recommended) or when executed by the bank",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = SettlementTriggerSettled,
                Options =
                [
                    new SelectOption { Value = SettlementTriggerSettled, Label = "Settled in Merchant Account (Recommended)" },
                    new SelectOption { Value = SettlementTriggerExecuted, Label = "Executed by Bank / Creditable" }
                ]
            }
        ]);
    }

    /// <inheritdoc />
    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        _cachedToken = null;
        _cachedJwks = null;
        _merchantAccountIdCache.Clear();

        if (configuration is null)
        {
            _config = null;
            return;
        }

        var isTestMode = configuration.IsTestMode;
        var settlementTrigger = NormalizeSettlementTrigger(configuration.GetValue("settlementTrigger"));

        _config = new TrueLayerConfig(
            ClientId: configuration.GetValue(Constants.PaymentProviders.ConfigKeys.ClientId)?.Trim(),
            ClientSecret: configuration.GetValue(Constants.PaymentProviders.ConfigKeys.ClientSecret)?.Trim(),
            SigningKeyId: configuration.GetValue(Constants.PaymentProviders.ConfigKeys.SigningKeyId)?.Trim(),
            PrivateKeyPem: configuration.GetValue(Constants.PaymentProviders.ConfigKeys.PrivateKey)?.Trim(),
            MerchantAccountId: configuration.GetValue(Constants.PaymentProviders.ConfigKeys.MerchantAccountId)?.Trim(),
            AccountHolderName: configuration.GetValue("accountHolderName")?.Trim(),
            ReturnUri: configuration.GetValue("returnUri")?.Trim(),
            SettlementTrigger: settlementTrigger,
            AuthBaseUrl: isTestMode ? SandboxAuthBaseUrl : ProductionAuthBaseUrl,
            ApiBaseUrl: isTestMode ? SandboxApiBaseUrl : ProductionApiBaseUrl,
            HppBaseUrl: isTestMode ? SandboxHppBaseUrl : ProductionHppBaseUrl,
            IsTestMode: isTestMode);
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
                "TrueLayer is not configured. Please add your Client ID, Client Secret, Signing Key ID, and EC P-521 Private Key.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return PaymentSessionResult.Failed("Currency code is required for TrueLayer Pay by Bank.");
        }

        var currency = request.Currency.Trim().ToUpperInvariant();
        if (!SupportedCurrencies.Contains(currency))
        {
            return PaymentSessionResult.Failed(
                $"TrueLayer Pay by Bank does not support currency '{currency}'. Supported currencies: {string.Join(", ", SupportedCurrencies)}.",
                "unsupported_currency");
        }

        var email = request.CustomerEmail?.Trim();
        var phone = NormalizePhone(request.BillingPhone);
        if (string.IsNullOrWhiteSpace(email) && phone is null)
        {
            return PaymentSessionResult.Failed(
                "An email address, or a phone number in international format, is required for TrueLayer Pay by Bank.",
                "customer_contact_required");
        }

        var returnUri = ResolveCleanReturnUri(config, request.ReturnUrl);
        if (string.IsNullOrWhiteSpace(returnUri))
        {
            return PaymentSessionResult.Failed("A valid return URL is required for TrueLayer Pay by Bank.");
        }

        try
        {
            var accessToken = await GetAccessTokenAsync(config, cancellationToken);
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return PaymentSessionResult.Failed("Failed to authenticate with TrueLayer.");
            }

            var merchantAccountId = await ResolveMerchantAccountIdAsync(config, accessToken, currency, cancellationToken);
            if (string.IsNullOrWhiteSpace(merchantAccountId))
            {
                return PaymentSessionResult.Failed(
                    $"No TrueLayer Merchant Account was found for currency '{currency}'. Configure a Merchant Account ID or enable a {currency} merchant account in TrueLayer Console.",
                    "merchant_account_not_found");
            }

            var amountInMinor = ToMinorUnits(request.Amount, currency);
            var statementRef = SanitizeReference(
                request.Metadata?.GetValueOrDefault("invoiceNumber") ?? request.Description,
                request.InvoiceId);

            var bankCountry = ResolveBankCountry(currency, request.BillingCountryCode);
            var providerFilter = bankCountry is null && config.IsTestMode
                ? null
                : new TrueLayerProviderFilterRequest
                {
                    Countries = bankCountry is null ? null : [bankCountry],
                    ReleaseChannel = config.IsTestMode ? null : "general_availability"
                };

            var userAddress = BuildUserAddress(request);
            var createRequest = new TrueLayerCreatePaymentRequest
            {
                AmountInMinor = amountInMinor,
                Currency = currency,
                PaymentMethod = new TrueLayerPaymentMethodRequest
                {
                    Type = "bank_transfer",
                    ProviderSelection = new TrueLayerProviderSelectionRequest
                    {
                        Type = "user_selected",
                        Filter = providerFilter
                    },
                    Beneficiary = new TrueLayerBeneficiaryRequest
                    {
                        Type = "merchant_account",
                        MerchantAccountId = merchantAccountId,
                        AccountHolderName = CleanName(config.AccountHolderName) is { } accountHolderName
                            ? Truncate(accountHolderName, MaxAccountHolderNameLength)
                            : null,
                        Reference = statementRef,
                        StatementReference = statementRef
                    }
                },
                User = new TrueLayerUserRequest
                {
                    Id = request.CustomerId.HasValue && request.CustomerId.Value != Guid.Empty
                        ? request.CustomerId.Value.ToString()
                        : null,
                    Name = CleanName(request.CustomerName) ?? "Customer",
                    Email = string.IsNullOrWhiteSpace(email) ? null : email,
                    Phone = phone,
                    Address = userAddress
                },
                Metadata = BuildBoundedMetadata(request)
            };

            var requestBody = JsonSerializer.Serialize(createRequest, TrueLayerJsonOptions.Default);
            var idempotencyKey = Guid.NewGuid().ToString();
            const string path = "/v3/payments";

            using var httpRequest = CreateSignedPostRequest(config, accessToken, path, idempotencyKey, requestBody);
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseError(
                    responseBody,
                    $"TrueLayer payment creation failed with status {(int)response.StatusCode}.");
                logger.LogWarning(
                    "TrueLayer payment creation failed: {StatusCode} ({ErrorCode}) - {Error}",
                    response.StatusCode,
                    errorCode,
                    errorMessage);
                return PaymentSessionResult.Failed(errorMessage, errorCode);
            }

            var created = JsonSerializer.Deserialize<TrueLayerCreatePaymentResponse>(
                responseBody,
                TrueLayerJsonOptions.Default);
            if (created is null || string.IsNullOrWhiteSpace(created.Id))
            {
                return PaymentSessionResult.Failed("TrueLayer did not return a valid payment ID.");
            }

            var redirectUrl = ResolveHostedPageUrl(config, created, returnUri);
            if (string.IsNullOrWhiteSpace(redirectUrl))
            {
                return PaymentSessionResult.Failed("TrueLayer did not return a Hosted Payment Page URL or resource token.");
            }

            return PaymentSessionResult.Redirect(redirectUrl, created.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "TrueLayer signing/configuration error for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed(ex.Message, "configuration_error");
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Network error creating TrueLayer payment for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed($"Network error communicating with TrueLayer: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error creating TrueLayer payment for invoice {InvoiceId}", request.InvoiceId);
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
            return PaymentResult.TransientFailure("TrueLayer is not configured.");
        }

        var paymentId = request.SessionId;
        if (string.IsNullOrWhiteSpace(paymentId))
        {
            paymentId = request.RedirectParams?.GetValueOrDefault("payment_id")
                ?? request.RedirectParams?.GetValueOrDefault("sessionId")
                ?? request.PaymentMethodToken;
        }

        if (string.IsNullOrWhiteSpace(paymentId))
        {
            return PaymentResult.Failed("TrueLayer payment ID is required.");
        }

        try
        {
            var accessToken = await GetAccessTokenAsync(config, cancellationToken);
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return PaymentResult.TransientFailure("Failed to authenticate with TrueLayer.");
            }

            var (payment, errorMessage, errorCode, statusCode) = await GetPaymentAsync(config, accessToken, paymentId.Trim(), cancellationToken);
            if (payment is null)
            {
                errorMessage ??= "Unable to retrieve TrueLayer payment.";
                return statusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest
                    ? PaymentResult.Failed(errorMessage, "payment_not_found")
                    : PaymentResult.TransientFailure(errorMessage, errorCode);
            }

            if (request.InvoiceId != Guid.Empty)
            {
                var metaInvoiceId = payment.Metadata?.GetValueOrDefault("invoiceId");
                if (string.IsNullOrWhiteSpace(metaInvoiceId))
                {
                    logger.LogWarning("TrueLayer payment {PaymentId} does not say which invoice it is for.", payment.Id);
                    return PaymentMismatch.CreateWithoutReference(
                        payment.Status?.Trim().ToLowerInvariant() is "authorization_required" or "failed" or "attempt_failed",
                        payment.Id ?? paymentId.Trim());
                }

                if (!Guid.TryParse(metaInvoiceId, out var parsedInvoiceId) || parsedInvoiceId != request.InvoiceId)
                {
                    logger.LogWarning(
                        "TrueLayer payment {PaymentId} metadata invoiceId does not match requested invoice {InvoiceId}.",
                        payment.Id,
                        request.InvoiceId);
                    return PaymentResult.Failed("TrueLayer payment does not match the requested invoice.", "invoice_mismatch");
                }
            }

            var resolvedCurrency = !string.IsNullOrWhiteSpace(payment.Currency)
                ? payment.Currency.Trim().ToUpperInvariant()
                : request.CurrencyCode?.Trim().ToUpperInvariant();
            var isMoneyTaken = payment.Status?.Trim().ToLowerInvariant() is "settled" or "executed" or "authorized" or "authorizing";

            if (!string.IsNullOrWhiteSpace(request.CurrencyCode) &&
                !string.IsNullOrWhiteSpace(resolvedCurrency) &&
                !string.Equals(request.CurrencyCode.Trim(), resolvedCurrency, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "TrueLayer payment {PaymentId} currency '{ActualCurrency}' does not match expected '{ExpectedCurrency}'.",
                    payment.Id,
                    resolvedCurrency,
                    request.CurrencyCode);
                return PaymentMismatch.Create(isMoneyTaken, "TrueLayer payment currency does not match the invoice currency.", "currency_mismatch", payment.Id);
            }

            if (request.Amount.HasValue && payment.AmountInMinor.HasValue && !string.IsNullOrWhiteSpace(resolvedCurrency))
            {
                var expectedMinor = ToMinorUnits(request.Amount.Value, resolvedCurrency);
                if (payment.AmountInMinor.Value != expectedMinor)
                {
                    logger.LogWarning(
                        "TrueLayer payment {PaymentId} amount {ActualMinor} does not match expected {ExpectedMinor}.",
                        payment.Id,
                        payment.AmountInMinor.Value,
                        expectedMinor);
                    return PaymentMismatch.Create(isMoneyTaken, "TrueLayer payment amount does not match the invoice amount.", "amount_mismatch", payment.Id);
                }
            }

            var transactionId = !string.IsNullOrWhiteSpace(payment.Id) ? payment.Id : paymentId.Trim();
            var resolvedAmount = payment.AmountInMinor.HasValue && !string.IsNullOrWhiteSpace(resolvedCurrency)
                ? FromMinorUnits(payment.AmountInMinor.Value, resolvedCurrency)
                : request.Amount ?? 0m;

            var status = payment.Status?.Trim().ToLowerInvariant();
            return status switch
            {
                "settled" => PaymentResult.Completed(transactionId, resolvedAmount),
                "executed" when config.CompleteOnExecuted => PaymentResult.Completed(transactionId, resolvedAmount),
                "executed" or "authorized" or "authorizing" => new PaymentResult
                {
                    Success = true,
                    TransactionId = transactionId,
                    Amount = resolvedAmount,
                    Status = PaymentResultStatus.Pending,
                    ProviderData = new Dictionary<string, object> { ["status"] = status }
                },
                // The shopper left TrueLayer's page before approving anything at their bank
                "authorization_required" => new PaymentResult
                {
                    Success = false,
                    TransactionId = transactionId,
                    Status = PaymentResultStatus.RequiresAction,
                    ErrorCode = status,
                    ErrorMessage = "Payment was not authorised at your bank."
                },
                "failed" or "attempt_failed" => PaymentResult.Declined(
                    !string.IsNullOrWhiteSpace(payment.FailureReason)
                        ? $"TrueLayer payment failed: {payment.FailureReason}"
                        : "TrueLayer payment failed.",
                    payment.FailureReason ?? "payment_failed"),
                _ => PaymentResult.TransientFailure($"Unexpected TrueLayer payment status: {payment.Status ?? "unknown"}")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Network error retrieving TrueLayer payment {PaymentId}", paymentId);
            return PaymentResult.TransientFailure($"Network error communicating with TrueLayer: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error verifying TrueLayer payment {PaymentId}", paymentId);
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
            return RefundResult.Refused("TrueLayer is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Refused("Transaction ID is required for a TrueLayer refund.");
        }

        if (request.Amount is <= 0m)
        {
            return RefundResult.Refused("Refund amount must be greater than zero.");
        }

        var paymentId = request.TransactionId.Trim();

        var isSent = false;
        try
        {
            var accessToken = await GetAccessTokenAsync(config, cancellationToken);
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return RefundResult.Refused("Failed to authenticate with TrueLayer.");
            }

            var currency = request.CurrencyCode?.Trim().ToUpperInvariant();
            decimal? fullPaymentAmount = null;
            if (string.IsNullOrWhiteSpace(currency) || !request.Amount.HasValue)
            {
                var (existingPayment, _, _, _) = await GetPaymentAsync(config, accessToken, paymentId, cancellationToken);
                if (existingPayment is not null)
                {
                    currency ??= existingPayment.Currency?.Trim().ToUpperInvariant();
                    if (existingPayment.AmountInMinor.HasValue && !string.IsNullOrWhiteSpace(currency))
                    {
                        fullPaymentAmount = FromMinorUnits(existingPayment.AmountInMinor.Value, currency);
                    }
                }
            }

            if (!request.Amount.HasValue && fullPaymentAmount is null)
            {
                return RefundResult.Refused("Unable to determine the TrueLayer payment amount to refund.", "refund_amount_unknown");
            }

            long? amountInMinor = null;
            if (request.Amount.HasValue)
            {
                var effectiveCurrency = string.IsNullOrWhiteSpace(currency) ? "GBP" : currency;
                amountInMinor = ToMinorUnits(request.Amount.Value, effectiveCurrency);
            }

            var refundRef = SanitizeReference(request.Reason, fallback: "Refund");
            Dictionary<string, string>? metadata = null;
            if (request.Metadata is { Count: > 0 })
            {
                metadata = [];
                foreach (var kvp in request.Metadata.Take(MaxMetadataEntries))
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value is not null)
                    {
                        metadata[Truncate(kvp.Key.Trim(), MaxMetadataKeyLength)] = Truncate(kvp.Value, MaxMetadataValueLength);
                    }
                }
            }

            var refundPayload = new TrueLayerCreateRefundRequest
            {
                AmountInMinor = amountInMinor,
                Reference = refundRef,
                Metadata = metadata
            };

            var body = JsonSerializer.Serialize(refundPayload, TrueLayerJsonOptions.Default);
            var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
                ? request.IdempotencyKey.Trim()
                : Guid.NewGuid().ToString();
            var path = $"/v3/payments/{Uri.EscapeDataString(paymentId)}/refunds";

            using var httpRequest = CreateSignedPostRequest(config, accessToken, path, idempotencyKey, body);
            isSent = true;
            using var response = await SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseError(
                    responseBody,
                    $"TrueLayer refund failed with status {(int)response.StatusCode}.");
                logger.LogWarning(
                    "TrueLayer refund failed for payment {PaymentId}: {StatusCode} ({ErrorCode}) - {Error}",
                    paymentId,
                    response.StatusCode,
                    errorCode,
                    errorMessage);
                return RefundFailure.FromStatus((int)response.StatusCode, errorMessage, errorCode);
            }

            var createdRefund = JsonSerializer.Deserialize<TrueLayerCreateRefundResponse>(
                responseBody,
                TrueLayerJsonOptions.Default);
            if (createdRefund is null || string.IsNullOrWhiteSpace(createdRefund.Id))
            {
                return RefundResult.Failure("TrueLayer did not return a refund ID.");
            }

            return RefundResult.Successful(createdRefund.Id, request.Amount ?? fullPaymentAmount!.Value);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            return isSent
                ? RefundResult.Failure(ex.Message)
                : RefundResult.Refused(ex.Message, "configuration_error");
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Network error refunding TrueLayer payment {PaymentId}", paymentId);
            return RefundFailure.FromException(ex, $"Network error communicating with TrueLayer: {ex.Message}", isSent);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error refunding TrueLayer payment {PaymentId}", paymentId);
            return RefundFailure.FromException(ex, ex.Message, isSent);
        }
    }

    // =====================================================
    // Webhooks
    // =====================================================

    /// <inheritdoc />
    public override async Task<bool> ValidateWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config is null || string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        if (!TrueLayerWebhookVerifier.TryExtractSignatureHeader(headers, out var signatureHeader))
        {
            logger.LogWarning("TrueLayer webhook validation failed: missing Tl-Signature header.");
            return false;
        }

        if (!TrueLayerWebhookVerifier.TryParseAndValidateHeader(signatureHeader, config.IsTestMode, out var parsed) ||
            parsed is null)
        {
            logger.LogWarning("TrueLayer webhook validation failed: invalid Tl-Signature header or untrusted jku.");
            return false;
        }

        if (!TrueLayerWebhookVerifier.ValidateWebhookTimestamp(parsed, headers, UtcNowProvider()))
        {
            logger.LogWarning("TrueLayer webhook validation failed: invalid or expired X-TL-Webhook-Timestamp.");
            return false;
        }

        var jwk = await ResolveSigningJwkAsync(parsed.JwksUrl, parsed.KeyId, cancellationToken);
        if (jwk is null)
        {
            logger.LogWarning("TrueLayer webhook validation failed: key ID '{KeyId}' not found in JWKS.", parsed.KeyId);
            return false;
        }

        var requestPath = TrueLayerWebhookVerifier.TryGetHeaderIgnoreCase(headers, InternalRequestPathHeader, out var observedPath) &&
                          !string.IsNullOrWhiteSpace(observedPath)
            ? observedPath
            : Metadata.WebhookPath;

        var valid = TrueLayerWebhookVerifier.VerifySignature(parsed, jwk, requestPath, headers, payload);
        if (!valid)
        {
            logger.LogWarning("TrueLayer webhook ES512 signature verification failed for path '{Path}'.", requestPath);
        }

        return valid;
    }

    /// <inheritdoc />
    public override async Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        var skipValidation = IsTestMode &&
            TrueLayerWebhookVerifier.TryGetHeaderIgnoreCase(headers, SkipValidationHeader, out var skipVal) &&
            string.Equals(skipVal, "true", StringComparison.OrdinalIgnoreCase);

        if (!skipValidation && !await ValidateWebhookAsync(payload, headers, cancellationToken))
        {
            return WebhookProcessingResult.Failure("Invalid TrueLayer webhook signature.");
        }

        TrueLayerWebhookEvent? webhookEvent;
        try
        {
            webhookEvent = JsonSerializer.Deserialize<TrueLayerWebhookEvent>(payload, TrueLayerJsonOptions.Default);
        }
        catch (JsonException ex)
        {
            return WebhookProcessingResult.Failure($"Invalid TrueLayer webhook JSON payload: {ex.Message}");
        }

        if (webhookEvent is null || string.IsNullOrWhiteSpace(webhookEvent.Type))
        {
            return WebhookProcessingResult.Failure("Missing TrueLayer webhook event type.");
        }

        var eventType = webhookEvent.Type.Trim().ToLowerInvariant();
        var eventId = webhookEvent.EventId;
        var paymentId = webhookEvent.PaymentId?.Trim();
        Guid? invoiceId = ExtractInvoiceId(webhookEvent.Metadata);

        var config = _config;
        var completeOnExecuted = config?.CompleteOnExecuted ?? false;
        var isCompleted = eventType == "payment_settled" ||
            (completeOnExecuted && eventType is "payment_executed" or "payment_creditable");

        // TrueLayer signs the webhooks of all its customers with the same keys, so a valid signature does not say whose
        // payment this is. Only our own payments can be read with our credentials.
        TrueLayerPaymentResponse? payment = null;
        if (!skipValidation &&
            config is { IsConfigured: true } &&
            !string.IsNullOrWhiteSpace(paymentId) &&
            (isCompleted || eventType is "payment_failed" or "payment_reversed" or "refund_failed"))
        {
            var accessToken = await GetAccessTokenAsync(config, cancellationToken);
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return WebhookProcessingResult.Failure("Failed to authenticate with TrueLayer.");
            }

            (payment, var lookupError, _, var statusCode) = await GetPaymentAsync(config, accessToken, paymentId, cancellationToken);
            if (payment is null && statusCode == HttpStatusCode.NotFound && !isCompleted)
            {
                logger.LogWarning(
                    "Ignoring TrueLayer event {EventType} for payment {PaymentId}: it is not a payment of this TrueLayer account.",
                    eventType,
                    paymentId);
                return WebhookProcessingResult.Successful(WebhookEventType.Unknown, transactionId: paymentId, eventId: eventId);
            }

            if (payment is null)
            {
                return WebhookProcessingResult.Failure(lookupError ?? $"Unable to read TrueLayer payment '{paymentId}'.");
            }

            invoiceId = ExtractInvoiceId(payment.Metadata) ?? invoiceId;
        }

        switch (eventType)
        {
            case "payment_settled":
            case "payment_executed" when completeOnExecuted:
            case "payment_creditable" when completeOnExecuted:
                return HandlePaymentCompletedWebhook(webhookEvent, payment, paymentId, invoiceId, eventId);

            case "payment_executed":
            case "payment_creditable":
            case "payment_authorized":
                // Payment is progressing toward settlement; acknowledge without marking paid yet.
                return WebhookProcessingResult.Successful(
                    WebhookEventType.Unknown,
                    transactionId: paymentId ?? eventId ?? string.Empty,
                    invoiceId: invoiceId,
                    eventId: eventId);

            case "payment_failed":
                return WebhookProcessingResult.Successful(
                    WebhookEventType.PaymentFailed,
                    transactionId: paymentId ?? eventId ?? string.Empty,
                    invoiceId: invoiceId,
                    amount: webhookEvent.AmountInMinor.HasValue && !string.IsNullOrWhiteSpace(webhookEvent.Currency)
                        ? FromMinorUnits(webhookEvent.AmountInMinor.Value, webhookEvent.Currency)
                        : null,
                    eventId: eventId,
                    currencyCode: webhookEvent.Currency?.Trim().ToUpperInvariant(),
                    reason: webhookEvent.FailureReason ?? webhookEvent.FailureStage ?? "TrueLayer payment failed");

            case "refund_executed":
                return await HandleRefundExecutedWebhookAsync(
                    config,
                    webhookEvent,
                    paymentId,
                    invoiceId,
                    eventId,
                    skipValidation,
                    cancellationToken);

            case "refund_failed":
                logger.LogWarning(
                    "TrueLayer refund {RefundId} for payment {PaymentId} failed: {Reason}",
                    webhookEvent.RefundId,
                    paymentId,
                    webhookEvent.FailureReason);
                return WebhookProcessingResult.Successful(
                    WebhookEventType.RefundFailed,
                    transactionId: !string.IsNullOrWhiteSpace(webhookEvent.RefundId) ? webhookEvent.RefundId.Trim() : eventId ?? paymentId ?? string.Empty,
                    invoiceId: invoiceId,
                    eventId: eventId,
                    originalTransactionId: paymentId,
                    reason: webhookEvent.FailureReason);

            case "payment_reversed" when !string.IsNullOrWhiteSpace(paymentId):
                // After the money had arrived, TrueLayer sent it back to the customer:
                // https://docs.truelayer.com/docs/payment-webhooks
                return new WebhookProcessingResult
                {
                    Success = true,
                    EventType = WebhookEventType.RefundCompleted,
                    TransactionId = $"{paymentId}:reversed",
                    OriginalTransactionId = paymentId,
                    InvoiceId = invoiceId,
                    IsFullRefund = true,
                    EventId = eventId,
                    Reason = "TrueLayer reversed the payment and sent the money back to the customer"
                };

            default:
                return WebhookProcessingResult.Successful(
                    WebhookEventType.Unknown,
                    transactionId: paymentId ?? eventId ?? string.Empty,
                    invoiceId: invoiceId,
                    eventId: eventId);
        }
    }

    private WebhookProcessingResult HandlePaymentCompletedWebhook(
        TrueLayerWebhookEvent webhookEvent,
        TrueLayerPaymentResponse? payment,
        string? paymentId,
        Guid? invoiceId,
        string? eventId)
    {
        if (string.IsNullOrWhiteSpace(paymentId))
        {
            return WebhookProcessingResult.Failure("TrueLayer payment webhook is missing payment_id.");
        }

        // TrueLayer v3 webhook payloads typically omit amount_in_minor and currency.
        var currency = (payment?.Currency ?? webhookEvent.Currency)?.Trim().ToUpperInvariant();
        var amountInMinor = payment?.AmountInMinor ?? webhookEvent.AmountInMinor;
        decimal? amount = amountInMinor.HasValue && !string.IsNullOrWhiteSpace(currency)
            ? FromMinorUnits(amountInMinor.Value, currency)
            : null;

        if (!amount.HasValue)
        {
            return WebhookProcessingResult.Failure(
                $"TrueLayer payment webhook for '{paymentId}' did not provide a verifiable payment amount.");
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.PaymentCompleted,
            transactionId: paymentId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: eventId,
            currencyCode: currency,
            isAuthorizedOnly: false);
    }

    private async Task<WebhookProcessingResult> HandleRefundExecutedWebhookAsync(
        TrueLayerConfig? config,
        TrueLayerWebhookEvent webhookEvent,
        string? paymentId,
        Guid? invoiceId,
        string? eventId,
        bool skipValidation,
        CancellationToken cancellationToken)
    {
        var refundId = webhookEvent.RefundId?.Trim();
        if (string.IsNullOrWhiteSpace(refundId) || string.IsNullOrWhiteSpace(paymentId))
        {
            return WebhookProcessingResult.Failure("TrueLayer refund_executed webhook is missing payment_id or refund_id.");
        }

        var currency = webhookEvent.Currency?.Trim().ToUpperInvariant();
        decimal? amount = webhookEvent.AmountInMinor.HasValue && !string.IsNullOrWhiteSpace(currency)
            ? FromMinorUnits(webhookEvent.AmountInMinor.Value, currency)
            : null;

        if ((!amount.HasValue || string.IsNullOrWhiteSpace(currency)) &&
            !skipValidation &&
            config is { IsConfigured: true })
        {
            var accessToken = await GetAccessTokenAsync(config, cancellationToken);
            if (!string.IsNullOrWhiteSpace(accessToken))
            {
                var refund = await GetRefundAsync(config, accessToken, paymentId, refundId, cancellationToken);
                if (refund is not null)
                {
                    currency ??= refund.Currency?.Trim().ToUpperInvariant();
                    if (!amount.HasValue && refund.AmountInMinor.HasValue && !string.IsNullOrWhiteSpace(currency))
                    {
                        amount = FromMinorUnits(refund.AmountInMinor.Value, currency);
                    }

                    invoiceId ??= ExtractInvoiceId(refund.Metadata);
                }
            }
        }

        if (!amount.HasValue)
        {
            return WebhookProcessingResult.Failure(
                $"TrueLayer refund webhook for '{refundId}' did not provide a verifiable refund amount.");
        }

        return WebhookProcessingResult.Successful(
            eventType: WebhookEventType.RefundCompleted,
            transactionId: refundId,
            invoiceId: invoiceId,
            amount: amount,
            eventId: eventId,
            currencyCode: currency,
            originalTransactionId: paymentId,
            isCumulativeRefundAmount: false);
    }

    // =====================================================
    // Webhook Testing (Simulation)
    // =====================================================

    /// <inheritdoc />
    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<WebhookEventTemplate> templates =
        [
            new()
            {
                EventType = "payment_settled",
                DisplayName = "Payment Settled",
                Description = "Fired when funds settle into your TrueLayer Merchant Account.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "payment_executed",
                DisplayName = "Payment Executed",
                Description = "Fired when the customer's bank confirms execution of the Open Banking payment.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new()
            {
                EventType = "payment_failed",
                DisplayName = "Payment Failed",
                Description = "Fired when the customer cancels or the bank rejects the payment.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new()
            {
                EventType = "payment_reversed",
                DisplayName = "Payment Reversed",
                Description = "Fired when TrueLayer sends the money of a settled payment back to the customer.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            },
            new()
            {
                EventType = "refund_executed",
                DisplayName = "Refund Executed",
                Description = "Fired when a closed-loop refund back to the customer's bank account completes.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            },
            new()
            {
                EventType = "refund_failed",
                DisplayName = "Refund Failed",
                Description = "Fired when a refund could not be paid to the customer's bank account. The refund must be reissued.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundFailed
            }
        ];

        return ValueTask.FromResult(templates);
    }

    /// <inheritdoc />
    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var timestamp = UtcNowProvider().ToString("O");
        if (!string.IsNullOrWhiteSpace(parameters.CustomPayload))
        {
            return ValueTask.FromResult<(string, IDictionary<string, string>)>((
                parameters.CustomPayload,
                new Dictionary<string, string>
                {
                    [TrueLayerWebhookVerifier.SignatureHeaderName] = "test_truelayer_signature",
                    [TrueLayerWebhookVerifier.TimestampHeaderName] = timestamp
                }));
        }

        var currency = string.IsNullOrWhiteSpace(parameters.Currency)
            ? "GBP"
            : parameters.Currency.Trim().ToUpperInvariant();
        var amountMinor = ToMinorUnits(parameters.Amount, currency);
        var paymentId = parameters.TransactionId ?? Guid.NewGuid().ToString();
        var invoiceId = parameters.InvoiceId ?? Guid.NewGuid();
        var eventId = Guid.NewGuid().ToString();
        var eventType = string.IsNullOrWhiteSpace(parameters.EventType) ? "payment_settled" : parameters.EventType.Trim();

        string payload;
        if (string.Equals(eventType, "refund_executed", StringComparison.OrdinalIgnoreCase))
        {
            var refundId = Guid.NewGuid().ToString();
            payload = $$"""
                {
                    "type": "refund_executed",
                    "event_version": 1,
                    "event_id": "{{eventId}}",
                    "payment_id": "{{paymentId}}",
                    "refund_id": "{{refundId}}",
                    "amount_in_minor": {{amountMinor}},
                    "currency": "{{currency}}",
                    "executed_at": "{{timestamp}}",
                    "metadata": {
                        "invoiceId": "{{invoiceId}}",
                        "source": "merchello"
                    }
                }
                """;
        }
        else if (string.Equals(eventType, "payment_reversed", StringComparison.OrdinalIgnoreCase))
        {
            payload = $$"""
                {
                    "type": "payment_reversed",
                    "event_version": 1,
                    "event_id": "{{eventId}}",
                    "payment_id": "{{paymentId}}",
                    "reversed_at": "{{timestamp}}",
                    "metadata": {
                        "invoiceId": "{{invoiceId}}",
                        "source": "merchello"
                    }
                }
                """;
        }
        else if (string.Equals(eventType, "refund_failed", StringComparison.OrdinalIgnoreCase))
        {
            payload = $$"""
                {
                    "type": "refund_failed",
                    "event_version": 1,
                    "event_id": "{{eventId}}",
                    "payment_id": "{{paymentId}}",
                    "refund_id": "{{Guid.NewGuid()}}",
                    "failed_at": "{{timestamp}}",
                    "failure_reason": "insufficient_funds",
                    "metadata": {
                        "invoiceId": "{{invoiceId}}",
                        "source": "merchello"
                    }
                }
                """;
        }
        else if (string.Equals(eventType, "payment_failed", StringComparison.OrdinalIgnoreCase))
        {
            payload = $$"""
                {
                    "type": "payment_failed",
                    "event_version": 1,
                    "event_id": "{{eventId}}",
                    "payment_id": "{{paymentId}}",
                    "amount_in_minor": {{amountMinor}},
                    "currency": "{{currency}}",
                    "failed_at": "{{timestamp}}",
                    "failure_reason": "insufficient_funds",
                    "metadata": {
                        "invoiceId": "{{invoiceId}}",
                        "source": "merchello"
                    }
                }
                """;
        }
        else
        {
            var timestampProp = string.Equals(eventType, "payment_executed", StringComparison.OrdinalIgnoreCase)
                ? "executed_at"
                : "settled_at";
            payload = $$"""
                {
                    "type": "{{eventType}}",
                    "event_version": 1,
                    "event_id": "{{eventId}}",
                    "payment_id": "{{paymentId}}",
                    "amount_in_minor": {{amountMinor}},
                    "currency": "{{currency}}",
                    "{{timestampProp}}": "{{timestamp}}",
                    "payment_method": {
                        "type": "bank_transfer"
                    },
                    "metadata": {
                        "invoiceId": "{{invoiceId}}",
                        "source": "merchello"
                    }
                }
                """;
        }

        var headers = new Dictionary<string, string>
        {
            [TrueLayerWebhookVerifier.SignatureHeaderName] = "test_truelayer_signature",
            [TrueLayerWebhookVerifier.TimestampHeaderName] = timestamp,
            ["Content-Type"] = "application/json"
        };

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
    }

    // =====================================================
    // API Helpers
    // =====================================================

    private async Task<string?> GetAccessTokenAsync(TrueLayerConfig config, CancellationToken cancellationToken)
    {
        var now = UtcNowProvider();
        var cached = _cachedToken;
        if (cached is not null && ReferenceEquals(cached.Config, config) && cached.ExpiresAtUtc > now + TokenRefreshBuffer)
        {
            return cached.AccessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            now = UtcNowProvider();
            cached = _cachedToken;
            if (cached is not null && ReferenceEquals(cached.Config, config) && cached.ExpiresAtUtc > now + TokenRefreshBuffer)
            {
                return cached.AccessToken;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{config.AuthBaseUrl}/connect/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = config.ClientId!,
                    ["client_secret"] = config.ClientSecret!,
                    ["scope"] = "payments"
                })
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var (errorMessage, errorCode) = ParseError(body, $"TrueLayer auth failed with status {(int)response.StatusCode}.");
                logger.LogWarning("TrueLayer OAuth token request failed: {StatusCode} ({ErrorCode}) - {Error}",
                    response.StatusCode, errorCode, errorMessage);
                return null;
            }

            var tokenResponse = JsonSerializer.Deserialize<TrueLayerTokenResponse>(body, TrueLayerJsonOptions.Default);
            if (tokenResponse is null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
            {
                return null;
            }

            var expiresIn = tokenResponse.ExpiresIn > 0 ? tokenResponse.ExpiresIn : 3600;
            _cachedToken = new CachedToken(config, tokenResponse.AccessToken, now.AddSeconds(expiresIn));
            return tokenResponse.AccessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<string?> ResolveMerchantAccountIdAsync(
        TrueLayerConfig config,
        string accessToken,
        string currency,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(config.MerchantAccountId))
        {
            return config.MerchantAccountId;
        }

        string CacheKey(string accountCurrency) => $"{config.ApiBaseUrl}|{config.ClientId}|{accountCurrency.Trim().ToUpperInvariant()}";
        if (_merchantAccountIdCache.TryGetValue(CacheKey(currency), out var cachedAccountId))
        {
            return cachedAccountId;
        }

        using var request = CreateAuthenticatedGetRequest(config, accessToken, "/v3/merchant-accounts");
        using var response = await SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var (errorMessage, errorCode) = ParseError(body, $"Failed to list TrueLayer merchant accounts ({(int)response.StatusCode}).");
            logger.LogWarning("TrueLayer merchant account lookup failed: {StatusCode} ({ErrorCode}) - {Error}",
                response.StatusCode, errorCode, errorMessage);
            return null;
        }

        var accounts = JsonSerializer.Deserialize<TrueLayerMerchantAccountsResponse>(body, TrueLayerJsonOptions.Default);
        if (accounts?.Items is null)
        {
            return null;
        }

        foreach (var account in accounts.Items)
        {
            if (!string.IsNullOrWhiteSpace(account.Id) && !string.IsNullOrWhiteSpace(account.Currency))
            {
                _merchantAccountIdCache[CacheKey(account.Currency)] = account.Id.Trim();
            }
        }

        return _merchantAccountIdCache.TryGetValue(CacheKey(currency), out var resolved) ? resolved : null;
    }

    private async Task<(TrueLayerPaymentResponse? Payment, string? ErrorMessage, string? ErrorCode, HttpStatusCode StatusCode)> GetPaymentAsync(
        TrueLayerConfig config,
        string accessToken,
        string paymentId,
        CancellationToken cancellationToken)
    {
        using var request = CreateAuthenticatedGetRequest(
            config,
            accessToken,
            $"/v3/payments/{Uri.EscapeDataString(paymentId)}");
        using var response = await SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var (errorMessage, errorCode) = ParseError(
                body,
                $"Failed to retrieve TrueLayer payment with status {(int)response.StatusCode}.");
            return (null, errorMessage, errorCode, response.StatusCode);
        }

        var payment = JsonSerializer.Deserialize<TrueLayerPaymentResponse>(body, TrueLayerJsonOptions.Default);
        return payment is not null
            ? (payment, null, null, response.StatusCode)
            : (null, "Invalid TrueLayer payment response.", "invalid_response", response.StatusCode);
    }

    private async Task<TrueLayerRefundResponse?> GetRefundAsync(
        TrueLayerConfig config,
        string accessToken,
        string paymentId,
        string refundId,
        CancellationToken cancellationToken)
    {
        using var request = CreateAuthenticatedGetRequest(
            config,
            accessToken,
            $"/v3/payments/{Uri.EscapeDataString(paymentId)}/refunds/{Uri.EscapeDataString(refundId)}");
        using var response = await SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return JsonSerializer.Deserialize<TrueLayerRefundResponse>(body, TrueLayerJsonOptions.Default);
    }

    private async Task<TrueLayerJwkKey?> ResolveSigningJwkAsync(
        string jwksUrl,
        string keyId,
        CancellationToken cancellationToken)
    {
        var now = UtcNowProvider();
        var cached = _cachedJwks;
        if (cached is not null &&
            string.Equals(cached.Url, jwksUrl, StringComparison.OrdinalIgnoreCase) &&
            now - cached.FetchedAtUtc < JwksCacheDuration)
        {
            var hit = cached.Keys.FirstOrDefault(k => string.Equals(k.Kid, keyId, StringComparison.Ordinal));
            if (hit is not null)
            {
                return hit;
            }
        }

        await _jwksLock.WaitAsync(cancellationToken);
        try
        {
            now = UtcNowProvider();
            cached = _cachedJwks;
            var cacheMatchesUrl = cached is not null &&
                                  string.Equals(cached.Url, jwksUrl, StringComparison.OrdinalIgnoreCase);
            if (cacheMatchesUrl && now - cached!.FetchedAtUtc < JwksCacheDuration)
            {
                var hit = cached.Keys.FirstOrDefault(k => string.Equals(k.Kid, keyId, StringComparison.Ordinal));
                if (hit is not null)
                {
                    return hit;
                }

                // Unknown key ID: allow forced refresh for key rotation subject to cooldown.
                if (now - _lastForcedJwksRefreshUtc < JwksForcedRefreshCooldown)
                {
                    return null;
                }

                _lastForcedJwksRefreshUtc = now;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, jwksUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Failed to fetch TrueLayer JWKS from {JwksUrl}: HTTP {StatusCode}",
                    jwksUrl, (int)response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var jwks = JsonSerializer.Deserialize<TrueLayerJwksResponse>(body, TrueLayerJsonOptions.Default);
            var keys = jwks?.Keys ?? [];
            _cachedJwks = new CachedJwks(jwksUrl, keys, now);

            return keys.FirstOrDefault(k => string.Equals(k.Kid, keyId, StringComparison.Ordinal));
        }
        finally
        {
            _jwksLock.Release();
        }
    }

    private HttpRequestMessage CreateAuthenticatedGetRequest(
        TrueLayerConfig config,
        string accessToken,
        string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"{config.ApiBaseUrl}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private HttpRequestMessage CreateSignedPostRequest(
        TrueLayerConfig config,
        string accessToken,
        string path,
        string idempotencyKey,
        string jsonBody)
    {
        var signature = TrueLayerRequestSigner.SignRequest(
            config.PrivateKeyPem!,
            config.SigningKeyId!,
            "POST",
            path,
            idempotencyKey,
            jsonBody);

        var request = new HttpRequestMessage(HttpMethod.Post, $"{config.ApiBaseUrl}{path}")
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation(TrueLayerRequestSigner.IdempotencyKeyHeader, idempotencyKey);
        request.Headers.TryAddWithoutValidation(TrueLayerWebhookVerifier.SignatureHeaderName, signature);
        return request;
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var client = httpClientFactory?.CreateClient(HttpClientName) ?? FallbackHttpClient.Value;
        return client.SendAsync(request, cancellationToken);
    }

    // =====================================================
    // Utility Helpers
    // =====================================================

    private static string NormalizeSettlementTrigger(string? raw)
        => string.Equals(raw?.Trim(), SettlementTriggerExecuted, StringComparison.OrdinalIgnoreCase)
            ? SettlementTriggerExecuted
            : SettlementTriggerSettled;

    private static string? ResolveCleanReturnUri(TrueLayerConfig config, string? requestReturnUrl)
    {
        var candidate = !string.IsNullOrWhiteSpace(config.ReturnUri)
            ? config.ReturnUri
            : requestReturnUrl;

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        if (!Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // TrueLayer Console matches Redirect URIs verbatim, so send an override exactly as entered (Uri would append a
        // slash to a bare host). Strip dynamic query/fragment parameters when deriving from the checkout ReturnUrl so
        // the registered base URI matches every order.
        if (!string.IsNullOrWhiteSpace(config.ReturnUri))
        {
            return config.ReturnUri;
        }

        var builder = new UriBuilder(uri)
        {
            Query = string.Empty,
            Fragment = string.Empty
        };
        return builder.Uri.AbsoluteUri;
    }

    private static string? ResolveHostedPageUrl(
        TrueLayerConfig config,
        TrueLayerCreatePaymentResponse created,
        string returnUri)
    {
        if (!string.IsNullOrWhiteSpace(created.HostedPage?.Uri))
        {
            return created.HostedPage.Uri;
        }

        if (string.IsNullOrWhiteSpace(created.Id) || string.IsNullOrWhiteSpace(created.ResourceToken))
        {
            return null;
        }

        return $"{config.HppBaseUrl}#payment_id={Uri.EscapeDataString(created.Id)}&resource_token={Uri.EscapeDataString(created.ResourceToken)}&return_uri={Uri.EscapeDataString(returnUri)}";
    }

    private static TrueLayerAddressRequest? BuildUserAddress(PaymentRequest request)
    {
        // The address is optional, but TrueLayer rejects the whole payment if any of these four are missing from it
        if (string.IsNullOrWhiteSpace(request.BillingAddressOne) ||
            string.IsNullOrWhiteSpace(request.BillingTownCity) ||
            string.IsNullOrWhiteSpace(request.BillingPostalCode) ||
            string.IsNullOrWhiteSpace(request.BillingCountryCode))
        {
            return null;
        }

        return new TrueLayerAddressRequest
        {
            AddressLine1 = Truncate(request.BillingAddressOne.Trim(), MaxAddressFieldLength),
            AddressLine2 = string.IsNullOrWhiteSpace(request.BillingAddressTwo)
                ? null
                : Truncate(request.BillingAddressTwo.Trim(), MaxAddressFieldLength),
            City = Truncate(request.BillingTownCity.Trim(), MaxAddressFieldLength),
            State = string.IsNullOrWhiteSpace(request.BillingRegionCode)
                ? null
                : Truncate(request.BillingRegionCode.Trim(), MaxAddressFieldLength),
            Zip = Truncate(request.BillingPostalCode.Trim(), MaxPostalCodeLength),
            CountryCode = request.BillingCountryCode.Trim().ToUpperInvariant()
        };
    }

    /// <summary>
    /// Resolves the country whose banks can pay in the currency, or null to let the shopper choose. A shopper billing
    /// outside the currency's area still pays from a bank within it.
    /// </summary>
    private static string? ResolveBankCountry(string currency, string? billingCountryCode)
    {
        var billingCountry = billingCountryCode?.Trim().ToUpperInvariant();
        return currency switch
        {
            "GBP" => "GB",
            "PLN" => "PL",
            "NOK" => "NO",
            _ => billingCountry is not null && EuroCountryCodes.Contains(billingCountry) ? billingCountry : null
        };
    }

    // TrueLayer rejects names containing parentheses
    private static string? CleanName(string? raw)
    {
        var name = raw?.Replace("(", string.Empty).Replace(")", string.Empty).Trim();
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    // TrueLayer only accepts E.164; national formats are dropped rather than guessing a dialling code
    private static string? NormalizePhone(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var phone = string.Concat(raw.Where(c => c == '+' || char.IsAsciiDigit(c)));
        return E164PhoneRegex().IsMatch(phone) ? phone : null;
    }

    private static Dictionary<string, string> BuildBoundedMetadata(PaymentRequest request)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["invoiceId"] = request.InvoiceId.ToString(),
            ["source"] = "merchello"
        };

        if (request.Metadata is not null)
        {
            foreach (var kvp in request.Metadata)
            {
                if (metadata.Count >= MaxMetadataEntries)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(kvp.Key) || kvp.Value is null)
                {
                    continue;
                }

                var key = Truncate(kvp.Key.Trim(), MaxMetadataKeyLength);
                if (!metadata.ContainsKey(key))
                {
                    metadata[key] = Truncate(kvp.Value, MaxMetadataValueLength);
                }
            }
        }

        return metadata;
    }

    private static string SanitizeReference(string? raw, Guid? invoiceId = null, string fallback = "Order")
    {
        var candidate = !string.IsNullOrWhiteSpace(raw)
            ? UnsafeReferenceCharsRegex().Replace(raw.Trim(), string.Empty).Trim()
            : string.Empty;

        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = invoiceId.HasValue && invoiceId.Value != Guid.Empty
                ? $"INV-{invoiceId.Value:N}"[..16]
                : fallback;
        }

        return Truncate(candidate, MaxStatementReferenceLength);
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength].TrimEnd();

    private static Guid? ExtractInvoiceId(Dictionary<string, string>? metadata)
    {
        if (metadata is not null &&
            metadata.TryGetValue("invoiceId", out var raw) &&
            Guid.TryParse(raw, out var parsed) &&
            parsed != Guid.Empty)
        {
            return parsed;
        }

        return null;
    }

    private long ToMinorUnits(decimal amount, string currency)
        => currencyService?.ToMinorUnits(amount, currency)
           ?? (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);

    private decimal FromMinorUnits(long minorUnits, string currency)
        => currencyService?.FromMinorUnits(minorUnits, currency)
           ?? minorUnits / 100m;

    private static (string Message, string? ErrorCode) ParseError(string responseBody, string fallbackMessage)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return (fallbackMessage, null);
        }

        try
        {
            var error = JsonSerializer.Deserialize<TrueLayerErrorResponse>(responseBody, TrueLayerJsonOptions.Default);
            if (error is not null)
            {
                var message = !string.IsNullOrWhiteSpace(error.Detail)
                    ? error.Detail
                    : !string.IsNullOrWhiteSpace(error.ErrorDescription)
                        ? error.ErrorDescription
                        : !string.IsNullOrWhiteSpace(error.Title)
                            ? error.Title
                            : !string.IsNullOrWhiteSpace(error.Error)
                                ? error.Error
                                : fallbackMessage;
                var code = error.Error ?? error.Title;
                return (message, code);
            }
        }
        catch (JsonException)
        {
            // Fall through to generic message
        }

        return (fallbackMessage, null);
    }
}
