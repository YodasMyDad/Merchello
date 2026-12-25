using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Providers.Opayo;

/// <summary>
/// Opayo (Elavon / SagePay) payment provider for UK &amp; Ireland using the Opayo Pi API v1.
/// Uses Hosted Fields card tokenization via Merchant Session Keys (MSK), synchronous Payment/Deferred transactions,
/// 3D Secure v2 challenges, release/abort/void instructions, and full/partial refunds.
/// </summary>
public partial class OpayoPaymentProvider(
    ILogger<OpayoPaymentProvider> logger,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, IDisposable
{
    private const string ProviderAlias = Constants.PaymentProviders.Aliases.Opayo;
    private const string HttpClientName = "Opayo";
    private const string LiveHost = "https://live.opayo.eu.elavon.com/";
    private const string TestHost = "https://sandbox.opayo.eu.elavon.com/";
    private const string LiveBaseUrl = "https://live.opayo.eu.elavon.com/api/v1/";
    private const string TestBaseUrl = "https://sandbox.opayo.eu.elavon.com/api/v1/";
    private const string OpayoDropInSdkUrl = "https://assets.opayo.cloud/assets/js/opayo-1.2.40.js";
    private const string OpayoAdapterUrl = "/App_Plugins/Merchello/js/checkout/adapters/opayo-payment-adapter.js";

    private static readonly Lazy<HttpClient> FallbackHttpClient = new(() => new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        UseProxy = false,
        Proxy = null,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    });

    private volatile OpayoConfig? _config;

    /// <summary>
    /// Opayo asks to wait this long before asking for a transaction again.
    /// </summary>
    internal TimeSpan LookupRetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    public bool IsTestMode => Configuration?.IsTestMode ?? true;

    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Opayo (Elavon / SagePay)",
        Icon = "icon-credit-card",
        IconHtml = ProviderBrandLogoCatalog.Opayo,
        Description = "Accept UK and Irish card payments via Opayo (Elavon / SagePay) Pi API v1 with Hosted Fields and 3D Secure v2.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = false,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## Opayo (Elavon / SagePay) Pi API v1 Setup Instructions

            1. Sign in to **MyOpayo** and create Pi API credentials (**Integration Key** & **Integration Password**).
            2. Enter your **Vendor Name** as registered with Opayo.
            3. Choose **Capture Mode**: **Payment** (immediate capture) or **Deferred** (authorize funds and release/abort later from Backoffice).
            4. Opayo Pi v1 uses a synchronous Hosted Fields card tokenization and 3D Secure v2 challenge flow — no inbound webhook configuration is required.
            5. Uncheck **Test Mode** to switch from `sandbox.opayo.eu.elavon.com` to `live.opayo.eu.elavon.com`.
            """
    };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "opayo",
            DisplayName = "Opayo Card Payment",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Opayo,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Opayo,
            Description = "Pay securely with Visa, Mastercard, or Maestro via Opayo.",
            IntegrationType = PaymentIntegrationType.HostedFields,
            ShowInCheckoutByDefault = true,
            DefaultSortOrder = 10,
            MethodType = PaymentMethodTypes.Cards,
            SupportedRegions =
            [
                new PaymentMethodRegion { Code = "GB", Name = "United Kingdom" },
                new PaymentMethodRegion { Code = "IE", Name = "Ireland" }
            ]
        }
    ];

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new()
            {
                Key = "vendorName",
                Label = "Vendor Name",
                Description = "Your Opayo / SagePay vendor account name",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "yourvendorname"
            },
            new()
            {
                Key = "integrationKey",
                Label = "Integration Key",
                Description = "Your Opayo Pi API Integration Key",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Your Integration Key"
            },
            new()
            {
                Key = "integrationPassword",
                Label = "Integration Password",
                Description = "Your Opayo Pi API Integration Password",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Your Integration Password"
            },
            new()
            {
                Key = "captureMode",
                Label = "Capture Mode",
                Description = "Choose whether transactions settle immediately (Payment) or authorize for manual release later (Deferred)",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "Payment",
                Options =
                [
                    new SelectOption { Value = "Payment", Label = "Immediate Capture (Payment)" },
                    new SelectOption { Value = "Deferred", Label = "Authorize Only (Deferred, Release Later)" }
                ]
            }
        ]);
    }

    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        var vendorName = configuration?.GetValue("vendorName")?.Trim();
        var integrationKey = configuration?.GetValue("integrationKey")?.Trim();
        var integrationPassword = configuration?.GetValue("integrationPassword")?.Trim();
        var captureMode = configuration?.GetValue("captureMode")?.Trim();

        if (string.IsNullOrWhiteSpace(vendorName) ||
            string.IsNullOrWhiteSpace(integrationKey) ||
            string.IsNullOrWhiteSpace(integrationPassword))
        {
            _config = null;
            return;
        }

        var basicAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{integrationKey}:{integrationPassword}"));
        var restHost = IsTestMode ? TestHost : LiveHost;
        var baseUrl = IsTestMode ? TestBaseUrl : LiveBaseUrl;

        _config = new OpayoConfig(
            VendorName: vendorName,
            BasicAuth: basicAuth,
            IsDeferred: string.Equals(captureMode, "Deferred", StringComparison.OrdinalIgnoreCase),
            RestHost: restHost,
            BaseUrl: baseUrl);
    }

    public override async Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentSessionResult.Failed("Opayo is not configured. Please enter Vendor Name, Integration Key, and Integration Password.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
        }

        try
        {
            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                "merchant-session-keys",
                new { vendorName = config.VendorName },
                cancellationToken);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Opayo merchant-session-keys failed ({StatusCode}) for invoice {InvoiceId}: {ResponseBody}",
                    (int)response.StatusCode,
                    request.InvoiceId,
                    TruncateForLog(body));
                return PaymentSessionResult.Failed(
                    $"Opayo session creation failed ({(int)response.StatusCode}).",
                    ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var sessionKey = root.TryGetProperty("merchantSessionKey", out var msk) ? msk.GetString() : null;

            if (string.IsNullOrWhiteSpace(sessionKey))
            {
                return PaymentSessionResult.Failed("Opayo did not return a merchantSessionKey.");
            }

            var currency = request.Currency.Trim().ToUpperInvariant();
            var quantizedAmount = currencyService.Round(request.Amount, currency);
            var restBaseUrl = config.BaseUrl.TrimEnd('/');

            return PaymentSessionResult.HostedFields(
                providerAlias: ProviderAlias,
                methodAlias: string.IsNullOrWhiteSpace(request.MethodAlias) ? "opayo" : request.MethodAlias,
                adapterUrl: OpayoAdapterUrl,
                jsSdkUrl: OpayoDropInSdkUrl,
                sdkConfig: new Dictionary<string, object>
                {
                    ["merchantSessionKey"] = sessionKey,
                    ["restHost"] = config.RestHost,
                    ["restBaseUrl"] = restBaseUrl,
                    ["isTestMode"] = IsTestMode,
                    ["amount"] = quantizedAmount,
                    ["currency"] = currency
                },
                clientToken: sessionKey,
                sessionId: sessionKey);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Opayo session for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed("An unexpected error occurred while creating the Opayo payment session.");
        }
    }

    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentResult.Failed("Opayo is not configured.");
        }

        // 1. 3D Secure v2 challenge completion: POST /api/v1/transactions/{transactionId}/3d-secure-challenge
        var cRes = GetFormOrMetadataValue(request, "cRes", "cres");
        var threeDsTxId = GetFormOrMetadataValue(request, "transactionId", "threeDsTransactionId");
        if (!string.IsNullOrWhiteSpace(cRes) && !string.IsNullOrWhiteSpace(threeDsTxId))
        {
            return await CompleteThreeDsChallengeAsync(config, request, threeDsTxId, cRes, cancellationToken);
        }

        // 2. Card tokenization payment: POST /api/v1/transactions
        if (!string.IsNullOrWhiteSpace(request.PaymentMethodToken))
        {
            return await CreateCardTransactionAsync(config, request, cancellationToken);
        }

        // 3. Existing transaction status lookup: GET /api/v1/transactions/{transactionId}
        var transactionId = request.SessionId;
        if (string.IsNullOrWhiteSpace(transactionId) && request.RedirectParams != null)
        {
            request.RedirectParams.TryGetValue("transactionId", out transactionId);
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentResult.Failed("Opayo payment token or transactionId is required.");
        }

        return await LookupTransactionAsync(
            config,
            request,
            new OpayoThreeDsReference(transactionId, IsBound: request.InvoiceId == Guid.Empty),
            cancellationToken);
    }

    public override Task<PaymentCaptureResult> CapturePaymentAsync(
        string transactionId,
        decimal? amount = null,
        CancellationToken cancellationToken = default) =>
        CapturePaymentAsync(transactionId, amount, currencyCode: null, cancellationToken);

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
        if (_config is not { } config)
        {
            return PaymentCaptureResult.Failure("Opayo is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentCaptureResult.Failure("Transaction ID is required.");
        }

        if (amount.HasValue && amount.Value <= 0m)
        {
            return PaymentCaptureResult.Failure("Capture amount must be greater than zero.");
        }

        try
        {
            string? resolvedCurrency = string.IsNullOrWhiteSpace(currencyCode)
                ? null
                : currencyCode.Trim().ToUpperInvariant();
            long? resolvedMinor = null;

            if (!amount.HasValue || string.IsNullOrWhiteSpace(resolvedCurrency))
            {
                var txInfo = await FetchTransactionSummaryAsync(config, transactionId, cancellationToken);
                if (!txInfo.Success)
                {
                    return PaymentCaptureResult.Failure(txInfo.ErrorMessage ?? "Unable to retrieve Opayo transaction details for release.");
                }

                resolvedCurrency ??= !string.IsNullOrWhiteSpace(txInfo.Currency)
                    ? txInfo.Currency.Trim().ToUpperInvariant()
                    : "GBP";

                if (!amount.HasValue)
                {
                    if (!txInfo.TotalMinorAmount.HasValue || txInfo.TotalMinorAmount.Value <= 0)
                    {
                        return PaymentCaptureResult.Failure("Opayo transaction did not report a valid authorized amount to release.");
                    }

                    resolvedMinor = txInfo.TotalMinorAmount.Value;
                }
            }

            object instructionPayload;
            decimal quantizedAmount;
            if (amount.HasValue)
            {
                var minor = currencyService.ToMinorUnits(amount.Value, resolvedCurrency!);
                if (minor <= 0)
                {
                    return PaymentCaptureResult.Failure("Capture amount must be greater than zero.");
                }

                instructionPayload = new { instructionType = "release", amount = minor };
                quantizedAmount = currencyService.FromMinorUnits(minor, resolvedCurrency!);
            }
            else
            {
                instructionPayload = new { instructionType = "release" };
                quantizedAmount = currencyService.FromMinorUnits(resolvedMinor!.Value, resolvedCurrency!);
            }

            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                $"transactions/{Uri.EscapeDataString(transactionId)}/instructions",
                instructionPayload,
                cancellationToken);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Opayo release instruction failed ({StatusCode}) for transaction {TransactionId}: {ResponseBody}",
                    (int)response.StatusCode,
                    transactionId,
                    TruncateForLog(body));
                return CaptureFailure.FromStatus((int)response.StatusCode, $"Opayo release instruction failed ({(int)response.StatusCode}).");
            }

            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("status", out var statusEl))
                {
                    var captureStatus = statusEl.GetString();
                    if (!string.IsNullOrWhiteSpace(captureStatus) &&
                        !string.Equals(captureStatus, "Ok", StringComparison.OrdinalIgnoreCase))
                    {
                        var message = $"Opayo release instruction was not accepted (status: {captureStatus}).";
                        return captureStatus.Trim().ToLowerInvariant() is "notauthed" or "rejected" or "malformed" or "invalid"
                            ? PaymentCaptureResult.Failure(message)
                            : CaptureFailure.Unclear(message);
                    }
                }
            }

            return PaymentCaptureResult.Successful(transactionId, quantizedAmount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error releasing Opayo deferred transaction {TransactionId}", transactionId);
            return CaptureFailure.FromException(ex, "An unexpected error occurred while releasing the Opayo payment.");
        }
    }

    public override async Task<PaymentVoidResult> VoidPaymentAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentVoidResult.Failure("Opayo is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentVoidResult.Failure("Transaction ID is required.");
        }

        try
        {
            var instructionPath = $"transactions/{Uri.EscapeDataString(transactionId)}/instructions";

            // Prefer "abort" for Deferred transactions, falling back to "void" if Opayo reports the transaction is not Deferred.
            using var abortResponse = await SendAsync(
                config,
                HttpMethod.Post,
                instructionPath,
                new { instructionType = "abort" },
                cancellationToken);

            var abortBody = await abortResponse.Content.ReadAsStringAsync(cancellationToken);
            if (abortResponse.IsSuccessStatusCode && IsInstructionStatusAccepted(abortBody))
            {
                return PaymentVoidResult.Successful(transactionId);
            }

            var statusInt = (int)abortResponse.StatusCode;
            if (statusInt is 400 or 422 or 404 or 409)
            {
                logger.LogInformation(
                    "Opayo abort instruction returned {StatusCode} for transaction {TransactionId}; retrying with void instruction.",
                    statusInt,
                    transactionId);

                using var voidResponse = await SendAsync(
                    config,
                    HttpMethod.Post,
                    instructionPath,
                    new { instructionType = "void" },
                    cancellationToken);

                var voidBody = await voidResponse.Content.ReadAsStringAsync(cancellationToken);
                if (voidResponse.IsSuccessStatusCode && IsInstructionStatusAccepted(voidBody))
                {
                    return PaymentVoidResult.Successful(transactionId);
                }

                logger.LogWarning(
                    "Opayo void fallback instruction failed ({StatusCode}) for transaction {TransactionId}: {ResponseBody}",
                    (int)voidResponse.StatusCode,
                    transactionId,
                    TruncateForLog(voidBody));
                return PaymentVoidResult.Failure($"Opayo void instruction failed ({(int)voidResponse.StatusCode}).");
            }

            logger.LogWarning(
                "Opayo abort instruction failed ({StatusCode}) for transaction {TransactionId}: {ResponseBody}",
                statusInt,
                transactionId,
                TruncateForLog(abortBody));
            return PaymentVoidResult.Failure($"Opayo abort instruction failed ({statusInt}).");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error voiding Opayo transaction {TransactionId}", transactionId);
            return PaymentVoidResult.Failure("An unexpected error occurred while voiding the Opayo authorization.");
        }
    }

    public override async Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return RefundResult.Refused("Opayo is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Refused("Transaction ID is required.");
        }

        if (request.Amount.HasValue && request.Amount.Value <= 0m)
        {
            return RefundResult.Refused("Refund amount must be greater than zero.");
        }

        string? sentVendorTxCode = null;
        try
        {
            string? resolvedCurrency = string.IsNullOrWhiteSpace(request.CurrencyCode)
                ? null
                : request.CurrencyCode.Trim().ToUpperInvariant();
            decimal? rawAmount = request.Amount ?? request.OriginalAmount;
            long? resolvedMinor = null;

            if (string.IsNullOrWhiteSpace(resolvedCurrency) || !rawAmount.HasValue || rawAmount.Value <= 0m)
            {
                var txInfo = await FetchTransactionSummaryAsync(config, request.TransactionId, cancellationToken);
                if (!txInfo.Success)
                {
                    return RefundResult.Refused(txInfo.ErrorMessage ?? "Unable to retrieve Opayo transaction details for refund.");
                }

                resolvedCurrency ??= !string.IsNullOrWhiteSpace(txInfo.Currency)
                    ? txInfo.Currency.Trim().ToUpperInvariant()
                    : "GBP";

                if (!rawAmount.HasValue || rawAmount.Value <= 0m)
                {
                    resolvedMinor = txInfo.TotalMinorAmount;
                }
            }

            var currency = resolvedCurrency ?? "GBP";
            var minor = resolvedMinor ?? currencyService.ToMinorUnits(rawAmount ?? 0m, currency);
            if (minor <= 0)
            {
                return RefundResult.Refused("Refund amount must be greater than zero.");
            }

            var quantizedAmount = currencyService.FromMinorUnits(minor, currency);
            var description = string.IsNullOrWhiteSpace(request.Reason) ? "Merchello refund" : request.Reason.Trim();
            if (description.Length > 100)
            {
                description = description[..100];
            }

            var vendorTxCode = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
                ? $"REF-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.IdempotencyKey.Trim())))[..32]}"
                : $"REF-{Guid.NewGuid():N}"[..32];
            sentVendorTxCode = vendorTxCode;

            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                "transactions",
                new
                {
                    transactionType = "Refund",
                    referenceTransactionId = request.TransactionId,
                    vendorTxCode,
                    amount = minor,
                    currency,
                    description
                },
                cancellationToken);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Opayo refund failed ({StatusCode}) for transaction {TransactionId}: {ResponseBody}",
                    (int)response.StatusCode,
                    request.TransactionId,
                    TruncateForLog(body));
                return !CaptureFailure.IsRefusal((int)response.StatusCode) || HasDuplicateReferenceError(body)
                    ? RefundResult.Failure(DescribeUnknownRefund(vendorTxCode))
                    : RefundResult.Refused($"Opayo refund failed ({(int)response.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(body);
            var refundStatus = doc.RootElement.TryGetProperty("status", out var statusEl) ? statusEl.GetString() : null;
            if (!string.Equals(refundStatus, "Ok", StringComparison.OrdinalIgnoreCase))
            {
                var refusal = $"Opayo refund was not accepted (status: {refundStatus ?? "unknown"}).";
                return refundStatus?.ToLowerInvariant() is "notauthed" or "rejected" or "malformed" or "invalid"
                    ? RefundResult.Refused(refusal)
                    : RefundResult.Failure(refusal);
            }

            var refundId = doc.RootElement.TryGetProperty("transactionId", out var tid) && !string.IsNullOrWhiteSpace(tid.GetString())
                ? tid.GetString()!
                : $"opayo_ref_{Guid.NewGuid():N}";
            return RefundResult.Successful(refundId, quantizedAmount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Opayo transaction {TransactionId}", request.TransactionId);
            return sentVendorTxCode is null
                ? RefundResult.Refused("An unexpected error occurred while refunding the Opayo payment.")
                : RefundFailure.FromException(ex, DescribeUnknownRefund(sentVendorTxCode), isSent: true);
        }
    }

    private static string DescribeUnknownRefund(string vendorTxCode) =>
        $"Opayo did not confirm the refund, but may have made it. Check MyOpayo for {vendorTxCode} before you try again.";

    public override Task<bool> ValidateWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        // Opayo Pi v1 uses synchronous transaction processing and 3DSv2 callbacks rather than inbound webhooks.
        return Task.FromResult(false);
    }

    public override Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(WebhookProcessingResult.Failure(
            "Opayo Pi v1 uses synchronous transaction processing and does not support inbound webhooks."));
    }

    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>([]);
    }

    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<(string, IDictionary<string, string>)>(
            ("{}", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));
    }

    public static string ComputeHmacSha256Hex(string payload, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private async Task<PaymentResult> CreateCardTransactionAsync(
        OpayoConfig config,
        ProcessPaymentRequest request,
        CancellationToken cancellationToken)
    {
        var merchantSessionKey = !string.IsNullOrWhiteSpace(request.SessionId)
            ? request.SessionId.Trim()
            : GetFormOrMetadataValue(request, "merchantSessionKey", "sessionId");

        if (string.IsNullOrWhiteSpace(merchantSessionKey))
        {
            return PaymentResult.Failed("Opayo merchantSessionKey is required to process a card payment.");
        }

        if (!request.Amount.HasValue || request.Amount.Value <= 0m)
        {
            return PaymentResult.Failed("Payment amount must be greater than zero.");
        }

        var currency = (request.CurrencyCode ?? "GBP").Trim().ToUpperInvariant();
        var minorAmount = currencyService.ToMinorUnits(request.Amount.Value, currency);
        if (minorAmount <= 0)
        {
            return PaymentResult.Failed("Payment amount must be greater than zero.");
        }

        var (firstName, lastName) = ResolveCustomerNames(request);
        var billingAddress = BuildBillingAddress(request);
        var description = string.IsNullOrWhiteSpace(request.Description)
            ? $"Invoice {request.InvoiceId:N}"
            : request.Description.Trim();
        if (description.Length > 100)
        {
            description = description[..100];
        }

        var vendorTxCode = BuildVendorTxCode(request);

        var payload = new Dictionary<string, object?>
        {
            ["transactionType"] = config.IsDeferred ? "Deferred" : "Payment",
            ["paymentMethod"] = new
            {
                card = new
                {
                    merchantSessionKey,
                    cardIdentifier = request.PaymentMethodToken!.Trim()
                }
            },
            ["vendorTxCode"] = vendorTxCode,
            ["amount"] = minorAmount,
            ["currency"] = currency,
            ["description"] = description,
            ["customerFirstName"] = firstName,
            ["customerLastName"] = lastName,
            ["billingAddress"] = billingAddress
        };

        // Opayo made customerEmail and customerPhone mandatory for 3D Secure and fraud screening on 2023-10-30
        var customerEmail = request.CustomerEmail?.Trim();
        if (!string.IsNullOrEmpty(customerEmail) && customerEmail.Length <= 80)
        {
            payload["customerEmail"] = customerEmail;
        }

        var customerPhone = NormalizeInternationalPhone(
            GetFormOrMetadataValue(request, "customerPhone", "billingPhone", "phone"),
            billingAddress["country"] as string);
        if (customerPhone != null)
        {
            payload["customerPhone"] = customerPhone;
        }

        var sca = BuildStrongCustomerAuthentication(request);
        if (sca != null)
        {
            payload["apply3DSecure"] = "UseMSPSetting";
            payload["strongCustomerAuthentication"] = sca;
        }

        try
        {
            using var response = await SendAsync(config, HttpMethod.Post, "transactions", payload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Opayo POST transactions failed ({StatusCode}) for invoice {InvoiceId}, vendorTxCode {VendorTxCode}: {ResponseBody}",
                    (int)response.StatusCode,
                    request.InvoiceId,
                    vendorTxCode,
                    TruncateForLog(body));
                var message = $"Opayo payment request failed ({(int)response.StatusCode}).";
                var errorCode = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
                return (int)response.StatusCode is 408 or >= 500 || HasDuplicateReferenceError(body)
                    ? CreateUnknownOutcome(message, vendorTxCode, errorCode)
                    : PaymentResult.Failed(message, errorCode);
            }

            using var doc = JsonDocument.Parse(body);
            var result = MapTransactionResponse(
                config,
                request.InvoiceId,
                doc.RootElement,
                fallbackTransactionId: vendorTxCode,
                expectedCurrency: currency,
                knownAmount: currencyService.FromMinorUnits(minorAmount, currency));
            if (!result.IsTransientFailure)
            {
                return result;
            }

            logger.LogError(
                "Opayo answered transaction {VendorTxCode} for invoice {InvoiceId} without a clear outcome: {ResponseBody}",
                vendorTxCode,
                request.InvoiceId,
                TruncateForLog(body));
            return CreateUnknownOutcome(result.ErrorMessage!, vendorTxCode, result.ErrorCode);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error creating Opayo transaction {VendorTxCode} for invoice {InvoiceId}",
                vendorTxCode,
                request.InvoiceId);
            return CreateUnknownOutcome("An unexpected error occurred while processing the Opayo payment.", vendorTxCode);
        }
    }

    /// <summary>
    /// Opayo has no webhooks and no lookup by vendorTxCode, so staff must be able to find the payment in MyOpayo.
    /// </summary>
    private static PaymentResult CreateUnknownOutcome(string message, string gatewayReference, string? errorCode = null) => new()
    {
        Success = false,
        Status = PaymentResultStatus.Failed,
        IsTransientFailure = true,
        ErrorMessage = message,
        ErrorCode = errorCode,
        GatewayReference = gatewayReference
    };

    /// <summary>
    /// The same attempt always gets the same code, so Opayo refuses to charge it twice. A card identifier works once,
    /// which makes it the attempt when the caller has no idempotency key. At most 40 characters.
    /// </summary>
    private static string BuildVendorTxCode(ProcessPaymentRequest request)
    {
        var attempt = string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? request.PaymentMethodToken!.Trim()
            : request.IdempotencyKey.Trim();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(attempt)));
        return request.InvoiceId != Guid.Empty
            ? $"{request.InvoiceId:N}-{hash[..7]}"
            : $"OPY-{hash[..28]}";
    }

    /// <summary>
    /// Whether Opayo refused the request because it already has a transaction with this vendorTxCode. The earlier one
    /// may have been paid.
    /// </summary>
    private static bool HasDuplicateReferenceError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   (IsDuplicateReference(root, "code") ||
                    IsDuplicateReference(root, "statusCode") ||
                    (root.TryGetProperty("errors", out var errors) &&
                     errors.ValueKind == JsonValueKind.Array &&
                     errors.EnumerateArray().Any(error => error.ValueKind == JsonValueKind.Object && IsDuplicateReference(error, "code"))));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // 4001 and 4042: the vendorTxCode was used before. 4002: it is in use by an active transaction.
    private static bool IsDuplicateReference(JsonElement element, string property) =>
        element.TryGetProperty(property, out var code) && code.ToString() is "4001" or "4002" or "4042";

    private async Task<PaymentResult> CompleteThreeDsChallengeAsync(
        OpayoConfig config,
        ProcessPaymentRequest request,
        string threeDsReference,
        string cRes,
        CancellationToken cancellationToken)
    {
        if (ReadThreeDsReference(config, request.InvoiceId, threeDsReference) is not { } reference)
        {
            return PaymentResult.Failed("Opayo 3DS transaction does not match the requested invoice.");
        }

        var transactionId = reference.TransactionId;

        try
        {
            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                $"transactions/{Uri.EscapeDataString(transactionId)}/3d-secure-challenge",
                new { cRes },
                cancellationToken);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(body);
                var result = VerifyAndMapTransaction(config, request, doc.RootElement, reference);
                if (!result.IsTransientFailure)
                {
                    return result;
                }
            }
            else
            {
                logger.LogWarning(
                    "Opayo 3DS challenge completion failed ({StatusCode}) for transaction {TransactionId}: {ResponseBody}",
                    (int)response.StatusCode,
                    transactionId,
                    TruncateForLog(body));
                if ((int)response.StatusCode is 400 or 404 or 422)
                {
                    return PaymentResult.Failed($"Opayo 3D Secure verification failed ({(int)response.StatusCode}).");
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error completing Opayo 3DS challenge for transaction {TransactionId}", transactionId);
        }

        // The card may have been authorised without us seeing the answer, and Opayo has no webhook to tell us later.
        // A repeated completion is also refused with 403.
        var outcome = await LookupTransactionAsync(config, request, reference, cancellationToken);
        if (IsInconclusive(outcome))
        {
            await Task.Delay(LookupRetryDelay, cancellationToken);
            outcome = await LookupTransactionAsync(config, request, reference, cancellationToken);
        }

        return IsInconclusive(outcome)
            ? CreateUnknownOutcome("The outcome of the Opayo 3D Secure payment could not be confirmed.", transactionId)
            : outcome;

        static bool IsInconclusive(PaymentResult lookup) =>
            lookup.IsTransientFailure || lookup.Status == PaymentResultStatus.RequiresAction || lookup.ErrorCode is "400" or "404";
    }

    private async Task<PaymentResult> LookupTransactionAsync(
        OpayoConfig config,
        ProcessPaymentRequest request,
        OpayoThreeDsReference reference,
        CancellationToken cancellationToken)
    {
        var transactionId = reference.TransactionId;
        try
        {
            using var response = await SendAsync(
                config,
                HttpMethod.Get,
                $"transactions/{Uri.EscapeDataString(transactionId)}",
                payload: null,
                cancellationToken);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Opayo transaction lookup failed ({StatusCode}) for transaction {TransactionId}: {ResponseBody}",
                    (int)response.StatusCode,
                    transactionId,
                    TruncateForLog(body));
                var message = $"Opayo transaction lookup failed ({(int)response.StatusCode}).";
                var errorCode = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
                return (int)response.StatusCode is 400 or 404
                    ? PaymentResult.Failed(message, errorCode)
                    : PaymentResult.TransientFailure(message, errorCode);
            }

            using var doc = JsonDocument.Parse(body);
            return VerifyAndMapTransaction(config, request, doc.RootElement, reference);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error verifying Opayo transaction {TransactionId}", transactionId);
            return PaymentResult.TransientFailure("An unexpected error occurred while verifying the Opayo payment.");
        }
    }

    private PaymentResult VerifyAndMapTransaction(
        OpayoConfig config,
        ProcessPaymentRequest request,
        JsonElement root,
        OpayoThreeDsReference reference)
    {
        if (!IsDeclined(root))
        {
            // Opayo does not document vendorTxCode in any response, so its absence says nothing about the payment
            var returnedRef = root.TryGetProperty("vendorTxCode", out var vtxEl) ? vtxEl.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(returnedRef))
            {
                if (!reference.IsBound)
                {
                    return PaymentResult.TransientFailure("Opayo transaction could not be matched to the requested invoice.");
                }
            }
            else if (request.InvoiceId != Guid.Empty && !MatchesInvoiceVendorTxCode(returnedRef, request.InvoiceId))
            {
                return PaymentResult.Failed("Opayo transaction vendorTxCode does not match the requested invoice.");
            }

            if (!string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                var returnedCurrency = root.TryGetProperty("currency", out var curEl) ? curEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(returnedCurrency))
                {
                    // We signed the reference ourselves, for a payment in the currency of this invoice
                    if (!reference.IsBound)
                    {
                        return PaymentResult.TransientFailure("Opayo transaction did not report a currency.");
                    }
                }
                else if (!string.Equals(returnedCurrency, request.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentMismatch.Create(
                        isMoneyTaken: true, // A declined transaction does not come here
                        $"Opayo transaction currency ({returnedCurrency}) does not match expected currency ({request.CurrencyCode}).",
                        "currency_mismatch",
                        reference.TransactionId);
                }
            }
        }

        return MapTransactionResponse(
            config,
            request.InvoiceId,
            root,
            fallbackTransactionId: reference.TransactionId,
            expectedCurrency: request.CurrencyCode,
            knownAmount: reference.Amount);
    }

    /// <summary>
    /// Whether Opayo reported a final outcome that took no money. A repeated vendorTxCode is not one.
    /// </summary>
    private static bool IsDeclined(JsonElement root)
    {
        if (IsDuplicateReference(root, "statusCode"))
        {
            return false;
        }

        var status = root.TryGetProperty("status", out var statusEl) ? statusEl.GetString()?.Trim().ToUpperInvariant() : null;
        if (status == "ERROR")
        {
            // 2015 is Opayo's "check MyOpayo for the status of the transaction"
            return !root.TryGetProperty("statusCode", out var codeEl) || codeEl.ToString() != "2015";
        }

        return status is "NOTAUTHED" or "REJECTED" or "MALFORMED" or "INVALID";
    }

    /// <param name="config">The configuration in use.</param>
    /// <param name="invoiceId">The invoice being paid.</param>
    /// <param name="root">The transaction as Opayo returned it.</param>
    /// <param name="fallbackTransactionId">The ID to keep when Opayo returns none.</param>
    /// <param name="expectedCurrency">The currency we asked for.</param>
    /// <param name="knownAmount">The amount we asked for. Opayo only returns it when a transaction is looked up.</param>
    private PaymentResult MapTransactionResponse(
        OpayoConfig config,
        Guid invoiceId,
        JsonElement root,
        string fallbackTransactionId,
        string? expectedCurrency,
        decimal? knownAmount)
    {
        var transactionId = root.TryGetProperty("transactionId", out var tidEl) && !string.IsNullOrWhiteSpace(tidEl.GetString())
            ? tidEl.GetString()!
            : fallbackTransactionId;
        var status = root.TryGetProperty("status", out var sEl) ? sEl.GetString() ?? string.Empty : string.Empty;
        var txType = root.TryGetProperty("transactionType", out var ttEl) ? ttEl.GetString() ?? string.Empty : string.Empty;
        var currency = root.TryGetProperty("currency", out var curEl) && !string.IsNullOrWhiteSpace(curEl.GetString())
            ? curEl.GetString()!.Trim().ToUpperInvariant()
            : (string.IsNullOrWhiteSpace(expectedCurrency) ? "GBP" : expectedCurrency.Trim().ToUpperInvariant());

        var hasGatewayAmount = TryExtractTotalMinorAmount(root, out var minor);
        var resolvedAmount = hasGatewayAmount
            ? currencyService.FromMinorUnits(minor, currency)
            : currencyService.Round(knownAmount ?? 0m, currency);

        var normalizedStatus = status.Trim().ToUpperInvariant();
        var isDeferred = string.Equals(txType.Trim(), "Deferred", StringComparison.OrdinalIgnoreCase);

        if (normalizedStatus == "OK")
        {
            if (resolvedAmount <= 0m)
            {
                return PaymentResult.TransientFailure("Opayo completed transaction did not report a valid amount.");
            }

            return isDeferred
                ? PaymentResult.Authorized(transactionId, resolvedAmount)
                : PaymentResult.Completed(transactionId, resolvedAmount);
        }

        if (normalizedStatus is "DEFERRED" or "AUTHENTICATED")
        {
            if (resolvedAmount <= 0m)
            {
                return PaymentResult.TransientFailure("Opayo authorized transaction did not report a valid amount.");
            }

            return PaymentResult.Authorized(transactionId, resolvedAmount);
        }

        if (normalizedStatus == "3DAUTH")
        {
            var acsUrl = root.TryGetProperty("acsUrl", out var acsEl) ? acsEl.GetString() : null;
            var cReq = root.TryGetProperty("cReq", out var creqEl)
                ? creqEl.GetString()
                : (root.TryGetProperty("creq", out var creqLowerEl) ? creqLowerEl.GetString() : null);
            var threeDsReference = CreateThreeDsReference(config, invoiceId, transactionId, resolvedAmount);

            return new PaymentResult
            {
                Success = false,
                TransactionId = transactionId,
                Status = PaymentResultStatus.RequiresAction,
                ErrorMessage = "3D Secure verification is required.",
                ActionRequired = new PaymentActionRequired
                {
                    Type = "3ds_challenge",
                    ChallengeUrl = acsUrl,
                    ChallengeData = new Dictionary<string, string?>
                    {
                        ["acsUrl"] = acsUrl,
                        ["creq"] = cReq,
                        ["threeDsTransactionId"] = threeDsReference,
                        ["transactionId"] = threeDsReference
                    }
                }
            };
        }

        if (normalizedStatus == "PENDING")
        {
            return PaymentResult.Pending(transactionId, resolvedAmount);
        }

        if (normalizedStatus is "ABORT" or "CANCELLED")
        {
            return PaymentResult.Cancelled("Opayo payment was cancelled.");
        }

        var message = $"Opayo transaction status: {status}";
        // Opayo refuses a second transaction with the same vendorTxCode, so this is about the one attempt that has it
        return IsDeclined(root)
            ? PaymentResult.Declined(normalizedStatus is "NOTAUTHED" or "REJECTED" ? "Your card was declined." : message, status)
            : PaymentResult.TransientFailure(message, status);
    }

    /// <summary>
    /// Signs the transaction id and amount for the browser round trip, so the challenge can only be completed against the
    /// invoice it was raised for, and we still know the amount when Opayo does not return it.
    /// </summary>
    private static string CreateThreeDsReference(OpayoConfig config, Guid invoiceId, string transactionId, decimal amount) =>
        SignThreeDsReference(config, invoiceId, amount > 0m
            ? string.Create(CultureInfo.InvariantCulture, $"{transactionId}|{amount}")
            : transactionId);

    private static string SignThreeDsReference(OpayoConfig config, Guid invoiceId, string content) =>
        $"{content}.{ComputeHmacSha256Hex($"{invoiceId:N}|{content}", config.BasicAuth)}";

    /// <returns>Null when the reference belongs to another invoice.</returns>
    private static OpayoThreeDsReference? ReadThreeDsReference(OpayoConfig config, Guid invoiceId, string reference)
    {
        var separator = reference.LastIndexOf('.');
        if (separator <= 0)
        {
            return new OpayoThreeDsReference(reference, IsBound: invoiceId == Guid.Empty);
        }

        var content = reference[..separator];
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(reference),
                Encoding.UTF8.GetBytes(SignThreeDsReference(config, invoiceId, content))))
        {
            return null;
        }

        // A challenge started before an update has no amount
        var parts = content.Split('|', 2);
        return new OpayoThreeDsReference(
            parts[0],
            IsBound: true,
            parts.Length == 2 && decimal.TryParse(parts[1], NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) ? amount : null);
    }

    private async Task<OpayoTransactionSummary> FetchTransactionSummaryAsync(
        OpayoConfig config,
        string transactionId,
        CancellationToken ct)
    {
        using var response = await SendAsync(
            config,
            HttpMethod.Get,
            $"transactions/{Uri.EscapeDataString(transactionId)}",
            payload: null,
            ct);

        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Opayo GET transaction failed ({StatusCode}) for transaction {TransactionId}: {ResponseBody}",
                (int)response.StatusCode,
                transactionId,
                TruncateForLog(body));
            return new OpayoTransactionSummary(
                Success: false,
                Currency: null,
                TotalMinorAmount: null,
                ErrorMessage: $"Opayo transaction lookup failed ({(int)response.StatusCode}).");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var currency = root.TryGetProperty("currency", out var curEl) ? curEl.GetString()?.Trim() : null;
        long? minor = TryExtractTotalMinorAmount(root, out var parsedMinor) ? parsedMinor : null;

        return new OpayoTransactionSummary(
            Success: true,
            Currency: currency,
            TotalMinorAmount: minor,
            ErrorMessage: null);
    }

    private static (string FirstName, string LastName) ResolveCustomerNames(ProcessPaymentRequest request)
    {
        var first = GetFormOrMetadataValue(request, "customerFirstName", "firstName");
        var last = GetFormOrMetadataValue(request, "customerLastName", "lastName");

        if (string.IsNullOrWhiteSpace(first) && string.IsNullOrWhiteSpace(last) && !string.IsNullOrWhiteSpace(request.CustomerName))
        {
            var parts = request.CustomerName.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            first = parts.Length > 0 ? parts[0] : null;
            last = parts.Length > 1 ? parts[1] : parts.FirstOrDefault();
        }

        first = string.IsNullOrWhiteSpace(first) ? "Customer" : first.Trim();
        last = string.IsNullOrWhiteSpace(last) ? "Customer" : last.Trim();

        if (first.Length > 20)
        {
            first = first[..20];
        }

        if (last.Length > 20)
        {
            last = last[..20];
        }

        return (first, last);
    }

    private static Dictionary<string, object?> BuildBillingAddress(ProcessPaymentRequest request)
    {
        var address1 = GetFormOrMetadataValue(request, "billingAddress1", "address1", "billingAddressOne") ?? "Not Provided";
        var address2 = GetFormOrMetadataValue(request, "billingAddress2", "address2", "billingAddressTwo");
        var city = GetFormOrMetadataValue(request, "billingCity", "city", "billingTownCity") ?? "London";
        var postalCode = GetFormOrMetadataValue(request, "billingPostalCode", "postalCode");
        var country = (GetFormOrMetadataValue(request, "billingCountryCode", "country", "countryCode") ?? "GB").Trim().ToUpperInvariant();
        if (country.Length != 2)
        {
            country = "GB";
        }

        var address = new Dictionary<string, object?>
        {
            ["address1"] = TruncateField(address1, 50),
            ["city"] = TruncateField(city, 40),
            ["country"] = country
        };

        if (!string.IsNullOrWhiteSpace(address2))
        {
            address["address2"] = TruncateField(address2, 50);
        }

        if (!string.IsNullOrWhiteSpace(postalCode))
        {
            address["postalCode"] = TruncateField(postalCode, 10);
        }

        if (string.Equals(country, "US", StringComparison.Ordinal))
        {
            var state = GetFormOrMetadataValue(request, "billingState", "state", "billingRegionCode");
            if (!string.IsNullOrWhiteSpace(state) && state.Trim().Length == 2)
            {
                address["state"] = state.Trim().ToUpperInvariant();
            }
        }

        return address;
    }

    private static Dictionary<string, object?>? BuildStrongCustomerAuthentication(ProcessPaymentRequest request)
    {
        var colorDepth = GetFormOrMetadataValue(request, "browserColorDepth", "colorDepth");
        var screenHeight = GetFormOrMetadataValue(request, "browserScreenHeight", "screenHeight");
        var screenWidth = GetFormOrMetadataValue(request, "browserScreenWidth", "screenWidth");
        var browserTz = GetFormOrMetadataValue(request, "browserTZ", "timeZone");
        var browserLanguage = GetFormOrMetadataValue(request, "browserLanguage");
        var userAgent = GetFormOrMetadataValue(request, "browserUserAgent", "userAgent");
        string? metaNotifUrl = null;
        if (request.Metadata != null)
        {
            foreach (var kvp in request.Metadata)
            {
                if (string.Equals(kvp.Key, "notificationURL", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    metaNotifUrl = kvp.Value;
                    break;
                }
            }
        }

        var notificationUrl = SanitizeNotificationUrl(metaNotifUrl ?? request.ReturnUrl);

        if (string.IsNullOrWhiteSpace(colorDepth) &&
            string.IsNullOrWhiteSpace(screenHeight) &&
            string.IsNullOrWhiteSpace(screenWidth) &&
            string.IsNullOrWhiteSpace(browserLanguage))
        {
            return null;
        }

        // Read browserIP strictly from server-stamped Metadata["ipAddress"] (never untrusted FormData["browserIP"]).
        string? rawIp = null;
        if (request.Metadata != null)
        {
            foreach (var kvp in request.Metadata)
            {
                if (string.Equals(kvp.Key, "ipAddress", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    rawIp = kvp.Value;
                    break;
                }
            }
        }

        var browserIp = NormalizeIpv4Address(rawIp);

        var sca = new Dictionary<string, object?>
        {
            ["browserIP"] = browserIp,
            ["browserAcceptHeader"] = GetFormOrMetadataValue(request, "browserAcceptHeader", "acceptHeader")
                ?? "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
            ["browserJavascriptEnabled"] = true,
            ["browserJavaEnabled"] = false,
            ["browserLanguage"] = TruncateField(string.IsNullOrWhiteSpace(browserLanguage) ? "en-GB" : browserLanguage, 8),
            ["browserColorDepth"] = ClampColorDepth(colorDepth),
            ["browserScreenHeight"] = NormalizePositiveIntegerString(screenHeight, "1080"),
            ["browserScreenWidth"] = NormalizePositiveIntegerString(screenWidth, "1920"),
            ["browserTZ"] = NormalizeIntegerString(browserTz, "0"),
            ["browserUserAgent"] = TruncateField(string.IsNullOrWhiteSpace(userAgent) ? "Mozilla/5.0" : userAgent, 2048),
            ["challengeWindowSize"] = "Medium",
            ["transType"] = "GoodsAndServicePurchase"
        };

        if (!string.IsNullOrWhiteSpace(notificationUrl))
        {
            sca["notificationURL"] = notificationUrl;
        }

        return sca;
    }

    private static string? SanitizeNotificationUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return null;
        }

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
        {
            return uri.AbsoluteUri;
        }

        return null;
    }

    private static string ClampColorDepth(string? rawDepth)
    {
        if (!int.TryParse(rawDepth?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var depth))
        {
            return "24";
        }

        return depth switch
        {
            >= 48 => "48",
            >= 32 => "32",
            >= 24 => "24",
            >= 16 => "16",
            >= 15 => "15",
            >= 8 => "8",
            >= 4 => "4",
            _ => "1"
        };
    }

    private static string NormalizePositiveIntegerString(string? value, string fallback) =>
        int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed.ToString(CultureInfo.InvariantCulture)
            : fallback;

    private static string NormalizeIntegerString(string? value, string fallback) =>
        int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed.ToString(CultureInfo.InvariantCulture)
            : fallback;

    private static string NormalizeIpv4Address(string? rawIp)
    {
        if (!string.IsNullOrWhiteSpace(rawIp) && IPAddress.TryParse(rawIp.Trim(), out var ip))
        {
            if (ip.IsIPv4MappedToIPv6)
            {
                return ip.MapToIPv4().ToString();
            }

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                return ip.ToString();
            }
        }

        return "127.0.0.1";
    }

    /// <summary>
    /// Opayo only accepts "+", country code and number, so a number we cannot express that way is left out.
    /// </summary>
    private static string? NormalizeInternationalPhone(string? rawPhone, string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(rawPhone))
        {
            return null;
        }

        var trimmed = rawPhone.Trim().Replace("(0)", string.Empty, StringComparison.Ordinal);
        var digits = string.Concat(trimmed.Where(char.IsAsciiDigit));
        string? international = null;
        if (trimmed.StartsWith('+'))
        {
            international = digits;
        }
        else if (digits.StartsWith("00", StringComparison.Ordinal))
        {
            international = digits[2..];
        }
        else if (digits.StartsWith('0') && countryCode is "GB" or "IE")
        {
            international = (countryCode == "GB" ? "44" : "353") + digits[1..];
        }

        return international is { Length: >= 7 and <= 18 } ? $"+{international}" : null;
    }

    private static string TruncateField(string value, int maxLength)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static string? GetFormOrMetadataValue(ProcessPaymentRequest request, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (request.FormData != null)
            {
                foreach (var kvp in request.FormData)
                {
                    if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kvp.Value))
                    {
                        return kvp.Value.Trim();
                    }
                }
            }

            if (request.Metadata != null)
            {
                foreach (var kvp in request.Metadata)
                {
                    if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kvp.Value))
                    {
                        return kvp.Value.Trim();
                    }
                }
            }
        }

        return null;
    }

    private static bool TryExtractTotalMinorAmount(JsonElement root, out long minor)
    {
        if (root.TryGetProperty("amount", out var amtEl))
        {
            if (amtEl.ValueKind == JsonValueKind.Object &&
                amtEl.TryGetProperty("totalAmount", out var totalEl) &&
                totalEl.TryGetInt64(out minor))
            {
                return true;
            }

            if (amtEl.ValueKind == JsonValueKind.Number && amtEl.TryGetInt64(out minor))
            {
                return true;
            }
        }

        minor = 0;
        return false;
    }

    private static bool IsInstructionStatusAccepted(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return true;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("status", out var statusEl))
            {
                var status = statusEl.GetString();
                return string.IsNullOrWhiteSpace(status) ||
                       string.Equals(status, "Ok", StringComparison.OrdinalIgnoreCase);
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool MatchesInvoiceVendorTxCode(string? returnedVendorTxCode, Guid invoiceId)
    {
        if (string.IsNullOrWhiteSpace(returnedVendorTxCode))
        {
            return false;
        }

        var trimmed = returnedVendorTxCode.Trim();
        var compactId = invoiceId.ToString("N");
        return string.Equals(trimmed, compactId, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, invoiceId.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith($"{compactId}-", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HttpResponseMessage> SendAsync(
        OpayoConfig config,
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken ct)
    {
        var client = httpClientFactory?.CreateClient(HttpClientName) ?? FallbackHttpClient.Value;
        using var request = new HttpRequestMessage(method, new Uri(new Uri(config.BaseUrl), relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", config.BasicAuth);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (payload != null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request, ct);
    }

    private static string TruncateForLog(string? content, int maxLength = 500)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var normalized = content.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        return normalized.Length <= maxLength ? normalized : normalized[..maxLength] + "...";
    }

    public void Dispose()
    {
        // Shared static FallbackHttpClient is managed for the lifetime of the process to avoid use-after-dispose races.
    }

    private sealed record OpayoConfig(
        string VendorName,
        string BasicAuth,
        bool IsDeferred,
        string RestHost,
        string BaseUrl);

    /// <param name="TransactionId">Opayo's transaction ID.</param>
    /// <param name="IsBound">Whether our signature proves that the transaction belongs to the invoice.</param>
    /// <param name="Amount">The amount the transaction was created with, when known.</param>
    private sealed record OpayoThreeDsReference(string TransactionId, bool IsBound, decimal? Amount = null);

    private sealed record OpayoTransactionSummary(
        bool Success,
        string? Currency,
        long? TotalMinorAmount,
        string? ErrorMessage);
}
