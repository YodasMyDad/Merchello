using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Providers.Buckaroo;

/// <summary>
/// Buckaroo payment provider (Netherlands &amp; Belgium) using the Buckaroo JSON REST API.
/// Supports iDEAL, Bancontact, SEPA Direct Debit, AfterPay/Riverty, and Credit Cards
/// with HMAC-SHA256 request signing and constant-time push webhook validation.
/// </summary>
public partial class BuckarooPaymentProvider(
    ILogger<BuckarooPaymentProvider> logger,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, IDisposable
{
    private const string ProviderAlias = Constants.PaymentProviders.Aliases.Buckaroo;
    private const string HttpClientName = "Buckaroo";
    private const string LiveBaseUrl = "https://checkout.buckaroo.nl/json/";
    private const string TestBaseUrl = "https://testcheckout.buckaroo.nl/json/";
    private const string SkipValidationHeader = "X-Merchello-Skip-Validation";
    private const string SelectableCardBrands = "visa,mastercard,amex,maestro";
    private const string DefaultWebhookTestHost = "localhost";
    private const string RivertyServiceCode = "afterpay";
    private const string SepaDirectDebitServiceCode = "sepadirectdebit";
    private const string InvoiceIdParameterName = "merchello_invoice_id";
    private const string VatPercentageParameterName = "merchello_vat_percentage";
    private const int InformationalMutationType = 3;

    // Riverty rejects invoice numbers longer than 19 characters.
    private const int RivertyInvoiceMaxLength = 19;
    private const int RivertyRefundInvoiceBaseLength = 13;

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

    private volatile BuckarooConfig? _config;

    public bool IsTestMode => Configuration?.IsTestMode ?? true;

    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Buckaroo",
        Icon = "icon-credit-card",
        IconHtml = ProviderBrandLogoCatalog.Buckaroo,
        Description = "Accept Dutch, Belgian, and European payments via Buckaroo (iDEAL, Bancontact, SEPA Direct Debit, Riverty/AfterPay, and Cards).",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## Buckaroo Setup Instructions

            1. Sign in to the [Buckaroo Plaza](https://plaza.buckaroo.nl) portal.
            2. Navigate to **Configuration → Websites** and copy your **Website Key**.
            3. Navigate to **Configuration → Security → Secret Key** and copy your **Secret Key**.
            4. Configure your JSON push URL to `https://your-site.com/umbraco/merchello/webhooks/payments/buckaroo` (or `/umbraco/merchello/webhooks/payments/buckaroo/{storeKey}` for multi-store) with HMAC `Authorization` header enabled.
            5. Uncheck **Test Mode** when ready for live transactions.
            """
    };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "buckaroo",
            DisplayName = "Buckaroo",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Buckaroo,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Buckaroo,
            Description = "Pay securely via Buckaroo Checkout.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = true,
            DefaultSortOrder = 10
        },
        new PaymentMethodDefinition
        {
            Alias = "ideal",
            DisplayName = "iDEAL",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.Ideal,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Ideal,
            Description = "Pay directly with your Dutch bank via iDEAL (Buckaroo).",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 11,
            SupportedRegions = [new PaymentMethodRegion { Code = "NL", Name = "Netherlands" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "bancontact",
            DisplayName = "Bancontact",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Bancontact,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Bancontact,
            Description = "Pay with Bancontact via Buckaroo.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 12,
            SupportedRegions = [new PaymentMethodRegion { Code = "BE", Name = "Belgium" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "sepadirectdebit",
            DisplayName = "SEPA Direct Debit",
            Icon = "icon-bank",
            IconHtml = ProviderBrandLogoCatalog.Sepa,
            CheckoutIconHtml = ProviderBrandLogoCatalog.Sepa,
            Description = "Pay via SEPA Direct Debit (Buckaroo).",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 13
        },
        new PaymentMethodDefinition
        {
            Alias = "afterpay",
            DisplayName = "Riverty / AfterPay",
            Icon = "icon-wallet",
            IconHtml = ProviderBrandLogoCatalog.Buckaroo,
            Description = "Buy now, pay later with Riverty / AfterPay via Buckaroo.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 14,
            MethodType = PaymentMethodTypes.BuyNowPayLater,
            SupportedRegions =
            [
                new PaymentMethodRegion { Code = "NL", Name = "Netherlands" },
                new PaymentMethodRegion { Code = "BE", Name = "Belgium" },
                new PaymentMethodRegion { Code = "DE", Name = "Germany" }
            ]
        },
        new PaymentMethodDefinition
        {
            Alias = "creditcard",
            DisplayName = "Credit/Debit Card (Buckaroo)",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Buckaroo,
            Description = "Pay with Visa, Mastercard, American Express, or Maestro via Buckaroo.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 15,
            MethodType = PaymentMethodTypes.Cards
        },
        new PaymentMethodDefinition
        {
            Alias = "visa",
            DisplayName = "Visa (Buckaroo)",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Buckaroo,
            Description = "Pay with Visa via Buckaroo (supports Manual Authorize/Capture).",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 16,
            MethodType = PaymentMethodTypes.Cards
        },
        new PaymentMethodDefinition
        {
            Alias = "mastercard",
            DisplayName = "Mastercard (Buckaroo)",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Buckaroo,
            Description = "Pay with Mastercard via Buckaroo (supports Manual Authorize/Capture).",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 17,
            MethodType = PaymentMethodTypes.Cards
        },
        new PaymentMethodDefinition
        {
            Alias = "amex",
            DisplayName = "American Express (Buckaroo)",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.Buckaroo,
            Description = "Pay with American Express via Buckaroo (supports Manual Authorize/Capture).",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 18,
            MethodType = PaymentMethodTypes.Cards
        }
    ];

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new()
            {
                Key = "websiteKey",
                Label = "Website Key",
                Description = "Buckaroo Website Key from Buckaroo Plaza (Configuration → Websites)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "Your Buckaroo website key"
            },
            new()
            {
                Key = "secretKey",
                Label = "Secret Key",
                Description = "Buckaroo Secret Key used for HMAC-SHA256 request authentication and push webhook signatures",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "Your Buckaroo secret key"
            },
            new()
            {
                Key = "culture",
                Label = "Culture",
                Description = "Default Buckaroo checkout culture (e.g., nl-NL, nl-BE, en-US)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "nl-NL",
                Placeholder = "nl-NL"
            },
            new()
            {
                Key = "captureMode",
                Label = "Capture Mode",
                Description = "Choose whether supported methods (Visa, Mastercard, American Express, Riverty/AfterPay) charge immediately (Pay) or reserve funds for later capture (Authorize). Multi-brand Credit/Debit Card hosted selection uses immediate Pay per Buckaroo's API; enable individual Visa/Mastercard/Amex methods for manual card capture.",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "automatic",
                Options =
                [
                    new SelectOption { Value = "automatic", Label = "Automatic (Pay / Immediate Capture)" },
                    new SelectOption { Value = "manual", Label = "Manual (Authorize, Capture Later)" }
                ]
            }
        ]);
    }

    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        var websiteKey = configuration?.GetValue("websiteKey")?.Trim();
        var secretKey = configuration?.GetValue("secretKey")?.Trim();
        var culture = configuration?.GetValue("culture")?.Trim();
        var captureMode = configuration?.GetValue("captureMode")?.Trim();

        if (string.IsNullOrWhiteSpace(websiteKey) || string.IsNullOrWhiteSpace(secretKey))
        {
            _config = null;
            return;
        }

        _config = new BuckarooConfig(
            WebsiteKey: websiteKey,
            SecretKey: secretKey,
            Culture: string.IsNullOrWhiteSpace(culture) ? "nl-NL" : culture,
            IsManualCapture: string.Equals(captureMode, "manual", StringComparison.OrdinalIgnoreCase),
            BaseUrl: IsTestMode ? TestBaseUrl : LiveBaseUrl);
    }

    public override async Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentSessionResult.Failed("Buckaroo is not configured. Please add your Website Key and Secret Key.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            return PaymentSessionResult.Failed("Return URL is required for Buckaroo payments.");
        }

        try
        {
            var currency = request.Currency.Trim().ToUpperInvariant();
            var amount = currencyService.Round(request.Amount, currency);
            var normalizedMethod = request.MethodAlias?.Trim().ToLowerInvariant();
            var isRiverty = IsRiverty(normalizedMethod);

            var returnUrl = BuildReturnUrl(request.ReturnUrl, request.InvoiceId);
            var rawCancelUrl = string.IsNullOrWhiteSpace(request.CancelUrl) ? request.ReturnUrl : request.CancelUrl;
            var cancelUrl = BuildReturnUrl(rawCancelUrl, request.InvoiceId);

            var payload = new Dictionary<string, object?>
            {
                ["Currency"] = currency,
                ["AmountDebit"] = amount,
                ["Invoice"] = isRiverty ? BuildRivertyInvoiceNumber(request.InvoiceId) : request.InvoiceId.ToString("N"),
                ["Description"] = request.Description ?? $"Invoice {request.InvoiceId:N}",
                ["ReturnURL"] = returnUrl,
                ["ReturnURLCancel"] = cancelUrl,
                ["ContinueOnIncomplete"] = 1
            };

            if (!string.IsNullOrWhiteSpace(request.WebhookUrl))
            {
                payload["PushURL"] = request.WebhookUrl;
            }

            if (string.Equals(normalizedMethod, "creditcard", StringComparison.Ordinal))
            {
                // Let Buckaroo hosted checkout present selectable card brands rather than sending
                // multiple conflicting primary card services in Services.ServiceList.
                payload["ServicesSelectableByClient"] = SelectableCardBrands;
            }
            else
            {
                var serviceName = MapServiceName(normalizedMethod);
                if (!string.IsNullOrWhiteSpace(serviceName))
                {
                    var supportsAuthorize = normalizedMethod is "afterpay" or "visa" or "mastercard" or "amex";
                    var action = config.IsManualCapture && supportsAuthorize
                        ? "Authorize"
                        : "Pay";

                    if (isRiverty)
                    {
                        var vatPercentage = GetEffectiveVatPercentage(request.TaxAmount, amount);
                        payload["AdditionalParameters"] = BuildAdditionalParameters(request.InvoiceId, vatPercentage);
                        payload["Services"] = new
                        {
                            ServiceList = new[]
                            {
                                new
                                {
                                    Name = serviceName,
                                    Action = action,
                                    Parameters = BuildRivertyParameters(request, amount, vatPercentage)
                                }
                            }
                        };
                    }
                    else
                    {
                        payload["Services"] = new
                        {
                            ServiceList = new[]
                            {
                                new { Name = serviceName, Action = action }
                            }
                        };
                    }
                }
            }

            using var response = await SendSignedJsonAsync(config, HttpMethod.Post, "Transaction", payload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Buckaroo CreatePaymentSession API error ({StatusCode}) for invoice {InvoiceId}: {ResponseBody}",
                    (int)response.StatusCode,
                    request.InvoiceId,
                    TruncateForLog(body));
                return PaymentSessionResult.Failed(
                    $"Buckaroo API error ({(int)response.StatusCode}).",
                    ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var transactionKey = root.TryGetProperty("Key", out var keyEl) ? keyEl.GetString() : null;
            string? redirectUrl = null;
            if (root.TryGetProperty("RequiredAction", out var actionEl) &&
                actionEl.ValueKind == JsonValueKind.Object &&
                actionEl.TryGetProperty("RedirectURL", out var urlEl))
            {
                redirectUrl = urlEl.GetString();
            }

            if (string.IsNullOrWhiteSpace(redirectUrl))
            {
                return PaymentSessionResult.Failed("Buckaroo did not return a RedirectURL.");
            }

            return PaymentSessionResult.Redirect(redirectUrl, transactionKey ?? request.InvoiceId.ToString("N"));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Buckaroo payment session for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed("An unexpected error occurred while creating the Buckaroo payment session.");
        }
    }

    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentResult.Failed("Buckaroo is not configured.");
        }

        var transactionKey = request.SessionId;
        if (string.IsNullOrWhiteSpace(transactionKey) && request.RedirectParams != null)
        {
            request.RedirectParams.TryGetValue("brq_transactions", out transactionKey);
            transactionKey ??= request.RedirectParams.GetValueOrDefault("transactionKey");
        }

        if (string.IsNullOrWhiteSpace(transactionKey))
        {
            return PaymentResult.Failed("Buckaroo transaction key is required.");
        }

        try
        {
            using var response = await SendSignedJsonAsync(
                config,
                HttpMethod.Get,
                $"Transaction/Status/{Uri.EscapeDataString(transactionKey)}",
                payload: null,
                cancellationToken);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Buckaroo status check failed ({StatusCode}) for transaction {TransactionKey}: {ResponseBody}",
                    (int)response.StatusCode,
                    transactionKey,
                    TruncateForLog(body));
                var statusCheckError = $"Buckaroo status check failed ({(int)response.StatusCode}).";
                var statusCheckCode = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
                return IsUnconfirmedLookupStatus(response.StatusCode)
                    ? PaymentResult.TransientFailure(statusCheckError, statusCheckCode)
                    : PaymentResult.Failed(statusCheckError, "payment_not_found");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!IsTestMode && root.TryGetProperty("IsTest", out var isTestEl) && isTestEl.ValueKind == JsonValueKind.True)
            {
                logger.LogWarning("Rejected Buckaroo test-mode transaction {TransactionKey} in live mode.", transactionKey);
                return PaymentResult.Failed("Test-mode Buckaroo transactions cannot be accepted in live mode.");
            }
            if (request.InvoiceId != Guid.Empty)
            {
                var returnedInv = root.TryGetProperty("Invoice", out var invEl) ? invEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(returnedInv) && ResolveInvoiceId(root) == null)
                {
                    return PaymentMismatch.CreateWithoutReference(ExtractStatusCode(root) is 490 or 491 or 492 or 690 or 890 or 891, transactionKey);
                }

                if (ResolveInvoiceId(root) != request.InvoiceId &&
                    !string.Equals(returnedInv, BuildRivertyInvoiceNumber(request.InvoiceId), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Failed("Buckaroo transaction invoice reference does not match the requested invoice.", "invoice_mismatch");
                }
            }

            var returnedCurrency = root.TryGetProperty("Currency", out var curEl) ? curEl.GetString()?.Trim() : null;
            if (!string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                if (string.IsNullOrWhiteSpace(returnedCurrency) ||
                    !string.Equals(returnedCurrency, request.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentMismatch.Create(
                        ExtractStatusCode(root) is 190 or (>= 790 and <= 794),
                        $"Buckaroo transaction currency ({returnedCurrency ?? "missing"}) does not match expected currency ({request.CurrencyCode}).",
                        "currency_mismatch",
                        transactionKey);
                }
            }

            var currency = !string.IsNullOrWhiteSpace(returnedCurrency)
                ? returnedCurrency.ToUpperInvariant()
                : (request.CurrencyCode ?? "EUR").Trim().ToUpperInvariant();

            var statusCode = ExtractStatusCode(root);
            decimal gatewayAmount = 0m;
            var hasGatewayAmount = root.TryGetProperty("AmountDebit", out var amtEl) && amtEl.TryGetDecimal(out gatewayAmount);
            var quantizedAmount = hasGatewayAmount ? currencyService.Round(gatewayAmount, currency) : 0m;
            var isAuthorize = IsAuthorizeTransaction(root);

            return statusCode switch
            {
                190 when !hasGatewayAmount || quantizedAmount <= 0m => PaymentResult.TransientFailure("Buckaroo completed transaction did not report a valid amount."),
                190 when isAuthorize => PaymentResult.Authorized(transactionKey, quantizedAmount),
                190 => PaymentResult.Completed(transactionKey, quantizedAmount),
                790 or 791 or 792 or 793 or 794 => PaymentResult.Pending(transactionKey, hasGatewayAmount ? quantizedAmount : currencyService.Round(request.Amount ?? 0m, currency)),
                890 or 891 => PaymentResult.Cancelled("Buckaroo payment was cancelled."),
                490 or 491 or 492 or 690 => PaymentResult.Declined($"Buckaroo payment not completed (status code {statusCode}).", statusCode.ToString(CultureInfo.InvariantCulture)),
                _ => PaymentResult.TransientFailure($"Buckaroo returned an unrecognised status code ({statusCode}).", statusCode.ToString(CultureInfo.InvariantCulture))
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error checking Buckaroo transaction {TransactionKey}", transactionKey);
            return PaymentResult.TransientFailure("The Buckaroo payment status could not be confirmed.");
        }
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
            return PaymentCaptureResult.Failure("Buckaroo is not configured.");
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
            var original = await FetchTransactionInfoAsync(config, transactionId, cancellationToken);
            if (!original.Success)
            {
                return PaymentCaptureResult.Failure(original.ErrorMessage ?? "Unable to retrieve original Buckaroo transaction details.");
            }

            if (string.IsNullOrWhiteSpace(original.ServiceCode) || string.IsNullOrWhiteSpace(original.Invoice))
            {
                return PaymentCaptureResult.Failure("Original Buckaroo transaction did not report required ServiceCode and Invoice for capture.");
            }

            var currency = !string.IsNullOrWhiteSpace(currencyCode)
                ? currencyCode.Trim().ToUpperInvariant()
                : (!string.IsNullOrWhiteSpace(original.Currency) ? original.Currency.Trim().ToUpperInvariant() : "EUR");

            var rawAmount = amount ?? original.AmountDebit ?? 0m;
            var captureAmount = currencyService.Round(rawAmount, currency);
            if (captureAmount <= 0m)
            {
                return PaymentCaptureResult.Failure("Capture amount must be greater than zero.");
            }

            var payload = new Dictionary<string, object?>
            {
                ["Currency"] = currency,
                ["Invoice"] = original.Invoice,
                ["OriginalTransactionKey"] = transactionId,
                ["AmountDebit"] = captureAmount,
                ["Services"] = new
                {
                    ServiceList = new[]
                    {
                        new { Name = original.ServiceCode, Action = "Capture" }
                    }
                }
            };

            if (IsRiverty(original.ServiceCode) && original.InvoiceId is { } invoiceId)
            {
                payload["AdditionalParameters"] = BuildAdditionalParameters(invoiceId, original.VatPercentage);
            }

            using var response = await SendSignedJsonAsync(config, HttpMethod.Post, "Transaction", payload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Buckaroo capture failed ({StatusCode}) for transaction {TransactionId}: {ResponseBody}",
                    (int)response.StatusCode,
                    transactionId,
                    TruncateForLog(body));
                return CaptureFailure.FromStatus((int)response.StatusCode, $"Buckaroo capture failed ({(int)response.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(body);
            var captureStatusCode = ExtractStatusCode(doc.RootElement);
            if (captureStatusCode != 190)
            {
                logger.LogWarning(
                    "Buckaroo capture not accepted (status code {StatusCode}) for transaction {TransactionId}: {ResponseBody}",
                    captureStatusCode,
                    transactionId,
                    TruncateForLog(body));
                var message = $"Buckaroo capture was not accepted (status code {captureStatusCode}).";
                return IsRefusedCapture(captureStatusCode) ? PaymentCaptureResult.Failure(message) : CaptureFailure.Unclear(message);
            }

            var key = doc.RootElement.TryGetProperty("Key", out var k) && !string.IsNullOrWhiteSpace(k.GetString())
                ? k.GetString()!
                : transactionId;
            return PaymentCaptureResult.Successful(key, captureAmount, replacePaymentTransactionId: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing Buckaroo transaction {TransactionId}", transactionId);
            return CaptureFailure.FromException(ex, "An unexpected error occurred while capturing the Buckaroo payment.");
        }
    }

    public override async Task<PaymentVoidResult> VoidPaymentAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentVoidResult.Failure("Buckaroo is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentVoidResult.Failure("Transaction ID is required.");
        }

        try
        {
            var original = await FetchTransactionInfoAsync(config, transactionId, cancellationToken);
            if (!original.Success)
            {
                return PaymentVoidResult.Failure(original.ErrorMessage ?? "Unable to retrieve original Buckaroo transaction details.");
            }

            if (string.IsNullOrWhiteSpace(original.ServiceCode) || string.IsNullOrWhiteSpace(original.Invoice))
            {
                return PaymentVoidResult.Failure("Original Buckaroo transaction did not report required ServiceCode and Invoice for void.");
            }

            var currency = !string.IsNullOrWhiteSpace(original.Currency)
                ? original.Currency.Trim().ToUpperInvariant()
                : "EUR";
            var voidAmount = currencyService.Round(original.AmountDebit ?? 0m, currency);
            if (voidAmount <= 0m)
            {
                return PaymentVoidResult.Failure("Original Buckaroo transaction did not report a valid authorized amount to void.");
            }

            var payload = new Dictionary<string, object?>
            {
                ["Currency"] = currency,
                ["Invoice"] = original.Invoice,
                ["OriginalTransactionKey"] = transactionId,
                ["AmountCredit"] = voidAmount,
                ["Services"] = new
                {
                    ServiceList = new[]
                    {
                        new { Name = original.ServiceCode, Action = "CancelAuthorize" }
                    }
                }
            };

            if (IsRiverty(original.ServiceCode) && original.InvoiceId is { } invoiceId)
            {
                payload["AdditionalParameters"] = BuildAdditionalParameters(invoiceId, original.VatPercentage);
            }

            using var response = await SendSignedJsonAsync(config, HttpMethod.Post, "Transaction", payload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Buckaroo CancelAuthorize failed ({StatusCode}) for transaction {TransactionId}: {ResponseBody}",
                    (int)response.StatusCode,
                    transactionId,
                    TruncateForLog(body));
                return PaymentVoidResult.Failure($"Buckaroo void failed ({(int)response.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(body);
            var statusCode = ExtractStatusCode(doc.RootElement);
            if (statusCode != 190)
            {
                logger.LogWarning(
                    "Buckaroo CancelAuthorize not accepted (status code {StatusCode}) for transaction {TransactionId}: {ResponseBody}",
                    statusCode,
                    transactionId,
                    TruncateForLog(body));
                return PaymentVoidResult.Failure($"Buckaroo void was not accepted (status code {statusCode}).");
            }

            return PaymentVoidResult.Successful(transactionId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error voiding Buckaroo transaction {TransactionId}", transactionId);
            return PaymentVoidResult.Failure("An unexpected error occurred while voiding the Buckaroo authorization.");
        }
    }

    public override async Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return RefundResult.Refused("Buckaroo is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Refused("Transaction ID is required.");
        }

        if (request.Amount.HasValue && request.Amount.Value <= 0m)
        {
            return RefundResult.Refused("Refund amount must be greater than zero.");
        }

        var isSent = false;
        try
        {
            var original = await FetchTransactionInfoAsync(config, request.TransactionId, cancellationToken);
            if (!original.Success)
            {
                return RefundResult.Refused(original.ErrorMessage ?? "Unable to retrieve original Buckaroo transaction details.");
            }

            if (string.IsNullOrWhiteSpace(original.ServiceCode) || string.IsNullOrWhiteSpace(original.Invoice))
            {
                return RefundResult.Refused("Original Buckaroo transaction did not report required ServiceCode and Invoice for refund.");
            }

            var currency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
                ? request.CurrencyCode.Trim().ToUpperInvariant()
                : (!string.IsNullOrWhiteSpace(original.Currency) ? original.Currency.Trim().ToUpperInvariant() : "EUR");

            var rawRefundAmount = request.Amount ?? original.AmountDebit ?? request.OriginalAmount ?? 0m;
            var refundAmount = currencyService.Round(rawRefundAmount, currency);
            if (refundAmount <= 0m)
            {
                return RefundResult.Refused("Refund amount must be greater than zero.");
            }

            var payload = new Dictionary<string, object?>
            {
                ["Currency"] = currency,
                ["Invoice"] = original.Invoice,
                ["AmountCredit"] = refundAmount,
                ["OriginalTransactionKey"] = request.TransactionId,
                ["Description"] = request.Reason ?? "Merchello refund",
                ["Services"] = new
                {
                    ServiceList = new[]
                    {
                        new { Name = original.ServiceCode, Action = "Refund" }
                    }
                }
            };

            if (IsRiverty(original.ServiceCode))
            {
                // Riverty requires a unique invoice number for every refund.
                payload["Invoice"] = BuildRivertyRefundInvoiceNumber(original.Invoice);
                if (original.InvoiceId is { } invoiceId)
                {
                    payload["AdditionalParameters"] = BuildAdditionalParameters(invoiceId, original.VatPercentage);
                }

                if (original.VatPercentage is { } vatPercentage && refundAmount < original.AmountDebit)
                {
                    payload["Services"] = new
                    {
                        ServiceList = new[]
                        {
                            new
                            {
                                Name = original.ServiceCode,
                                Action = "Refund",
                                Parameters = BuildRivertyPartialRefundParameters(request.Reason, refundAmount, vatPercentage)
                            }
                        }
                    };
                }
            }

            // Buckaroo rejects SEPA Direct Debit refunds sent on the default "Web" channel (status 491).
            var channel = string.Equals(original.ServiceCode, SepaDirectDebitServiceCode, StringComparison.OrdinalIgnoreCase)
                ? "Backoffice"
                : null;

            isSent = true;
            using var response = await SendSignedJsonAsync(config, HttpMethod.Post, "Transaction", payload, cancellationToken, channel);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Buckaroo refund failed ({StatusCode}) for transaction {TransactionId}: {ResponseBody}",
                    (int)response.StatusCode,
                    request.TransactionId,
                    TruncateForLog(body));
                return RefundFailure.FromStatus((int)response.StatusCode, $"Buckaroo refund failed ({(int)response.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(body);
            var refundStatusCode = ExtractStatusCode(doc.RootElement);
            var refundKey = doc.RootElement.TryGetProperty("Key", out var k) && !string.IsNullOrWhiteSpace(k.GetString()) ? k.GetString() : null;
            // 790 to 793: accepted, and still being worked on or waiting for enough balance. A push reports how it ends.
            if (refundStatusCode is not (190 or >= 790 and <= 793))
            {
                logger.LogWarning(
                    "Buckaroo refund not accepted (status code {StatusCode}) for transaction {TransactionId}: {ResponseBody}",
                    refundStatusCode,
                    request.TransactionId,
                    TruncateForLog(body));
                var refusal = $"Buckaroo refund was not accepted (status code {refundStatusCode}).";
                return new RefundResult
                {
                    IsRefused = refundStatusCode is 490 or 491 or 690 or 890 or 891,
                    RefundTransactionId = refundKey,
                    ErrorMessage = refusal
                };
            }

            return RefundResult.Successful(refundKey ?? $"buckaroo_ref_{Guid.NewGuid():N}", refundAmount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Buckaroo transaction {TransactionId}", request.TransactionId);
            return RefundFailure.FromException(ex, "An unexpected error occurred while refunding the Buckaroo payment.", isSent);
        }
    }

    public override Task<bool> ValidateWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        if (IsTestMode &&
            TryGetHeader(headers, SkipValidationHeader, out var skip) &&
            string.Equals(skip, "true", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(true);
        }

        if (_config is not { } config || string.IsNullOrWhiteSpace(payload))
        {
            return Task.FromResult(false);
        }

        // Enforce genuine Buckaroo JSON push Authorization header:
        // "hmac {websiteKey}:{base64(HMAC-SHA256(websiteKey + "POST" + encodedUri + timestamp + nonce + base64(MD5(body))))}:{nonce}:{timestamp}"
        if (!TryGetHeader(headers, "Authorization", out var authHeader) ||
            !authHeader.Trim().StartsWith("hmac ", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(false);
        }

        var token = authHeader.Trim()[5..].Trim();
        var parts = token.Split(':');
        if (parts.Length != 4 ||
            !string.Equals(parts[0], config.WebsiteKey, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(false);
        }

        var providedBase64 = parts[1];
        var nonce = parts[2];
        var timestamp = parts[3];

        if (string.IsNullOrWhiteSpace(providedBase64) ||
            string.IsNullOrWhiteSpace(nonce) ||
            !long.TryParse(timestamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds) ||
            !IsPlausiblePushTime(unixSeconds))
        {
            return Task.FromResult(false);
        }

        var requestUri = TryGetHeader(headers, "X-Merchello-Internal-Request-Uri", out var serverUri)
            ? serverUri.Trim()
            : (TryGetHeader(headers, "Host", out var host)
                ? $"{host.Trim()}/umbraco/merchello/webhooks/payments/{ProviderAlias}"
                : string.Empty);

        if (string.IsNullOrWhiteSpace(requestUri))
        {
            return Task.FromResult(false);
        }

        var expectedBase64 = ComputePushHmacSignature(
            config.WebsiteKey,
            config.SecretKey,
            "POST",
            requestUri,
            timestamp,
            nonce,
            payload);

        return Task.FromResult(FixedTimeEqualsExact(expectedBase64, providedBase64));
    }

    public override Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var txNode = root.TryGetProperty("Transaction", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;

            var txKey = txNode.TryGetProperty("Key", out var keyEl) ? keyEl.GetString() ?? string.Empty : string.Empty;
            if (!IsTestMode && txNode.TryGetProperty("IsTest", out var isTestEl) && isTestEl.ValueKind == JsonValueKind.True)
            {
                logger.LogWarning("Rejected Buckaroo test-mode webhook for transaction {TransactionKey} in live mode.", txKey);
                return Task.FromResult(WebhookProcessingResult.Failure("Test-mode Buckaroo webhooks cannot be accepted in live mode."));
            }

            var statusCode = ExtractStatusCode(txNode);
            var currency = txNode.TryGetProperty("Currency", out var curEl) ? curEl.GetString()?.Trim().ToUpperInvariant() : null;

            decimal credit = 0m;
            var isRefund = txNode.TryGetProperty("AmountCredit", out var creditEl) &&
                           creditEl.TryGetDecimal(out credit) &&
                           credit > 0m;

            decimal? amount = null;
            if (isRefund)
            {
                amount = currencyService.Round(credit, currency ?? "EUR");
            }
            else if (txNode.TryGetProperty("AmountDebit", out var debitEl) && debitEl.TryGetDecimal(out var debit))
            {
                amount = currencyService.Round(debit, currency ?? "EUR");
            }

            var invoiceId = ResolveInvoiceId(txNode);

            var isCancelAuthorize = IsCancelAuthorizeTransaction(txNode);
            var isSepaReversal = !isCancelAuthorize && IsSepaReversalOrChargebackTransaction(txNode);
            WebhookEventType eventType;
            string? disputeOutcome = null;
            string? reason = null;
            DateTime? occurredAtUtc = null;
            if (isCancelAuthorize)
            {
                eventType = statusCode == 190 ? WebhookEventType.PaymentCancelled : WebhookEventType.Unknown;
                if (statusCode != 190)
                {
                    logger.LogWarning(
                        "Ignoring non-190 Buckaroo CancelAuthorize webhook (TransactionKey={TransactionKey}, StatusCode={StatusCode}).",
                        txKey,
                        statusCode);
                }
            }
            else if (isSepaReversal)
            {
                eventType = statusCode == 190 ? WebhookEventType.DisputeResolved : WebhookEventType.Unknown;
                disputeOutcome = statusCode == 190 ? "lost" : null;
                reason = ExtractStatusSubCodeReason(txNode);
                occurredAtUtc = ExtractStatusDateTimeUtc(txNode);
                if (statusCode != 190)
                {
                    logger.LogWarning(
                        "Ignoring non-190 Buckaroo SEPA reversal/chargeback webhook (TransactionKey={TransactionKey}, StatusCode={StatusCode}).",
                        txKey,
                        statusCode);
                }
            }
            else if (isRefund)
            {
                eventType = statusCode switch
                {
                    190 => WebhookEventType.RefundCompleted,
                    490 or 491 or 492 or 690 or 890 or 891 => WebhookEventType.RefundFailed,
                    // Pending or on hold: another event follows. The same when there is no status at all.
                    0 or (>= 790 and < 800) => WebhookEventType.Unknown,
                    _ => WebhookEventType.RefundUnclear
                };
                if (eventType == WebhookEventType.Unknown)
                {
                    logger.LogWarning(
                        "Ignoring non-190 Buckaroo Refund webhook (TransactionKey={TransactionKey}, StatusCode={StatusCode}).",
                        txKey,
                        statusCode);
                }
            }
            else
            {
                eventType = statusCode switch
                {
                    190 => WebhookEventType.PaymentCompleted,
                    890 or 891 => WebhookEventType.PaymentCancelled,
                    490 or 491 or 492 or 690 => WebhookEventType.PaymentFailed,
                    _ => WebhookEventType.Unknown
                };
            }

            var isAuthorizedOnly = eventType == WebhookEventType.PaymentCompleted && IsAuthorizeTransaction(txNode);

            string? originalTxKey = null;
            if (txNode.TryGetProperty("OriginalTransactionKey", out var origEl) &&
                !string.IsNullOrWhiteSpace(origEl.GetString()))
            {
                originalTxKey = origEl.GetString();
            }

            if (string.IsNullOrWhiteSpace(originalTxKey) &&
                txNode.TryGetProperty("RelatedTransactions", out var relEl) &&
                relEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var rel in relEl.EnumerateArray())
                {
                    if (rel.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var relationType = rel.TryGetProperty("RelationType", out var rtEl) ? rtEl.GetString() : null;
                    var isMatchingRelation =
                        (isCancelAuthorize &&
                         (string.Equals(relationType, "cancel_authorize", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(relationType, "cancelauthorize", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(relationType, "authorization", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(relationType, "authorize", StringComparison.OrdinalIgnoreCase))) ||
                        (isSepaReversal && IsReversalRelationType(relationType)) ||
                        (!isCancelAuthorize && !isSepaReversal && isRefund &&
                         string.Equals(relationType, "refund", StringComparison.OrdinalIgnoreCase)) ||
                        (eventType == WebhookEventType.PaymentCompleted && !isAuthorizedOnly &&
                         (string.Equals(relationType, "capture", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(relationType, "authorization", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(relationType, "authorize", StringComparison.OrdinalIgnoreCase)));

                    if (isMatchingRelation &&
                        rel.TryGetProperty("RelatedTransactionKey", out var rkEl) &&
                        !string.IsNullOrWhiteSpace(rkEl.GetString()))
                    {
                        originalTxKey = rkEl.GetString();
                        break;
                    }
                }
            }

            return Task.FromResult(new WebhookProcessingResult
            {
                Success = true,
                EventType = eventType,
                EventId = $"{txKey}:{statusCode}",
                TransactionId = txKey,
                OriginalTransactionId = originalTxKey,
                InvoiceId = invoiceId,
                Amount = amount,
                CurrencyCode = currency,
                Reason = reason,
                DisputeOutcome = disputeOutcome,
                OccurredAtUtc = occurredAtUtc,
                IsAuthorizedOnly = isAuthorizedOnly
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Invalid Buckaroo webhook payload.");
            return Task.FromResult(WebhookProcessingResult.Failure("Invalid Buckaroo webhook payload."));
        }
    }

    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(
        [
            new WebhookEventTemplate
            {
                EventType = "buckaroo.transaction.190",
                DisplayName = "Transaction Succeeded (190)",
                Description = "Buckaroo transaction completed successfully.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new WebhookEventTemplate
            {
                EventType = "buckaroo.transaction.490",
                DisplayName = "Transaction Failed (490)",
                Description = "Buckaroo transaction failed.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            }
        ]);
    }

    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var statusCode = parameters.EventType.EndsWith("490", StringComparison.Ordinal) ? 490 : 190;
        var payload = !string.IsNullOrWhiteSpace(parameters.CustomPayload)
            ? parameters.CustomPayload
            : JsonSerializer.Serialize(new
            {
                Transaction = new
                {
                    Key = parameters.TransactionId ?? $"BRQ{Guid.NewGuid():N}",
                    Invoice = (parameters.InvoiceId ?? Guid.NewGuid()).ToString("N"),
                    Currency = string.IsNullOrWhiteSpace(parameters.Currency) ? "EUR" : parameters.Currency.Trim().ToUpperInvariant(),
                    AmountDebit = parameters.Amount,
                    Status = new { Code = new { Code = statusCode } }
                }
            });

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_config is { } config)
        {
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var nonce = Guid.NewGuid().ToString("N");
            var requestUri = $"{DefaultWebhookTestHost}/umbraco/merchello/webhooks/payments/{ProviderAlias}";
            var signature = ComputePushHmacSignature(
                config.WebsiteKey,
                config.SecretKey,
                "POST",
                requestUri,
                timestamp,
                nonce,
                payload);

            headers["Host"] = DefaultWebhookTestHost;
            headers["Authorization"] = $"hmac {config.WebsiteKey}:{signature}:{nonce}:{timestamp}";
        }

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
    }

    public static string ComputeHmacSha256Hex(string payload, string secretKey)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secretKey));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ComputePushHmacSignature(
        string websiteKey,
        string secretKey,
        string httpMethod,
        string requestUri,
        string timestamp,
        string nonce,
        string payload)
    {
        var strippedUri = requestUri
            .Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase);
        var encodedUri = Uri.EscapeDataString(strippedUri).ToLowerInvariant();
        var contentHash = string.IsNullOrEmpty(payload)
            ? string.Empty
            : Convert.ToBase64String(MD5.HashData(Encoding.UTF8.GetBytes(payload)));

        var rawData = $"{websiteKey}{httpMethod.ToUpperInvariant()}{encodedUri}{timestamp}{nonce}{contentHash}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secretKey));
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawData)));
    }

    private async Task<BuckarooTransactionInfo> FetchTransactionInfoAsync(
        BuckarooConfig config,
        string transactionKey,
        CancellationToken ct)
    {
        using var response = await SendSignedJsonAsync(
            config,
            HttpMethod.Get,
            $"Transaction/Status/{Uri.EscapeDataString(transactionKey)}",
            payload: null,
            ct);

        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Buckaroo Transaction/Status lookup failed ({StatusCode}) for transaction {TransactionKey}: {ResponseBody}",
                (int)response.StatusCode,
                transactionKey,
                TruncateForLog(body));
            return new BuckarooTransactionInfo(
                Success: false,
                ServiceCode: null,
                Invoice: null,
                Currency: null,
                AmountDebit: null,
                InvoiceId: null,
                VatPercentage: null,
                ErrorMessage: $"Buckaroo transaction lookup failed ({(int)response.StatusCode}).");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        var serviceCode = root.TryGetProperty("ServiceCode", out var scEl) ? scEl.GetString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(serviceCode) &&
            root.TryGetProperty("Services", out var servicesEl) &&
            servicesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var svc in servicesEl.EnumerateArray())
            {
                if (svc.ValueKind == JsonValueKind.Object &&
                    svc.TryGetProperty("Name", out var nameEl) &&
                    !string.IsNullOrWhiteSpace(nameEl.GetString()))
                {
                    serviceCode = nameEl.GetString()!.Trim();
                    break;
                }
            }
        }

        var invoice = root.TryGetProperty("Invoice", out var invEl) ? invEl.GetString()?.Trim() : null;
        var currency = root.TryGetProperty("Currency", out var curEl) ? curEl.GetString()?.Trim() : null;
        decimal? amountDebit = root.TryGetProperty("AmountDebit", out var amtEl) && amtEl.TryGetDecimal(out var amt)
            ? amt
            : null;

        return new BuckarooTransactionInfo(
            Success: true,
            ServiceCode: serviceCode,
            Invoice: invoice,
            Currency: currency,
            AmountDebit: amountDebit,
            InvoiceId: ResolveInvoiceId(root),
            VatPercentage: decimal.TryParse(
                GetAdditionalParameter(root, VatPercentageParameterName),
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var vatPercentage)
                ? vatPercentage
                : null,
            ErrorMessage: null);
    }

    private async Task<HttpResponseMessage> SendSignedJsonAsync(
        BuckarooConfig config,
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken ct,
        string? channel = null)
    {
        var client = httpClientFactory?.CreateClient(HttpClientName) ?? FallbackHttpClient.Value;
        var fullUri = new Uri(new Uri(config.BaseUrl), relativePath);
        var json = payload != null ? JsonSerializer.Serialize(payload) : string.Empty;

        using var request = new HttpRequestMessage(method, fullUri);
        if (payload != null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Guid.NewGuid().ToString("N");
        var signature = ComputePushHmacSignature(
            config.WebsiteKey,
            config.SecretKey,
            method.Method,
            $"{fullUri.Host}{fullUri.PathAndQuery}",
            timestamp,
            nonce,
            json);

        request.Headers.Authorization = new AuthenticationHeaderValue(
            "hmac",
            $"{config.WebsiteKey}:{signature}:{nonce}:{timestamp}");
        request.Headers.Add("Culture", config.Culture);
        if (channel != null)
        {
            request.Headers.Add("Channel", channel);
        }

        return await client.SendAsync(request, ct);
    }

    private static string? MapServiceName(string? methodAlias) => methodAlias switch
    {
        "ideal" => "ideal",
        "bancontact" => "bancontactmrcash",
        "sepadirectdebit" => "sepadirectdebit",
        "afterpay" => "afterpay",
        "visa" => "visa",
        "mastercard" => "mastercard",
        "amex" => "amex",
        "maestro" => "maestro",
        _ => null
    };

    private string BuildReturnUrl(string url, Guid invoiceId)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        var fragment = string.Empty;
        var basePart = url;
        var hashIndex = url.IndexOf('#');
        if (hashIndex >= 0 && url.IndexOf('?', hashIndex) < 0)
        {
            basePart = url[..hashIndex];
            fragment = url[hashIndex..];
        }

        var queryParts = new List<string>(2);
        if (!basePart.Contains("invoiceId=", StringComparison.OrdinalIgnoreCase))
        {
            queryParts.Add($"invoiceId={invoiceId}");
        }

        if (!basePart.Contains("provider=", StringComparison.OrdinalIgnoreCase))
        {
            queryParts.Add($"provider={Uri.EscapeDataString(Metadata.Alias)}");
        }

        if (queryParts.Count == 0)
        {
            return url;
        }

        var separator = basePart.Contains('?') ? "&" : "?";
        return $"{basePart}{separator}{string.Join("&", queryParts)}{fragment}";
    }

    private static bool IsAuthorizeTransaction(JsonElement txNode)
    {
        var sawAuthorize = false;
        if (txNode.TryGetProperty("Services", out var servicesEl) && servicesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var svc in servicesEl.EnumerateArray())
            {
                if (svc.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var action = svc.TryGetProperty("Action", out var actEl) ? actEl.GetString() : null;
                if (string.Equals(action, "Capture", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(action, "Pay", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (string.Equals(action, "Authorize", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(action, "PreAuthorize", StringComparison.OrdinalIgnoreCase))
                {
                    sawAuthorize = true;
                }
            }
        }

        if (sawAuthorize)
        {
            return true;
        }

        if (txNode.TryGetProperty("TransactionType", out var ttEl))
        {
            var txType = ttEl.GetString();
            if (!string.IsNullOrWhiteSpace(txType) &&
                txType.Contains("Authorize", StringComparison.OrdinalIgnoreCase) &&
                !txType.Contains("Cancel", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Real Buckaroo responses and pushes leave Action null and use coded transaction types (V088, I038...).
        // An authorization is recognisable because it is informational: it reserves funds without moving money.
        return IsInformationalTransaction(txNode);
    }

    private static bool IsInformationalTransaction(JsonElement txNode) =>
        txNode.TryGetProperty("MutationType", out var mutationEl) &&
        mutationEl.ValueKind == JsonValueKind.Number &&
        mutationEl.TryGetInt32(out var mutationType) &&
        mutationType == InformationalMutationType;

    private static bool IsCancelAuthorizeTransaction(JsonElement txNode)
    {
        if (txNode.TryGetProperty("Services", out var servicesEl) && servicesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var svc in servicesEl.EnumerateArray())
            {
                if (svc.ValueKind == JsonValueKind.Object &&
                    svc.TryGetProperty("Action", out var actEl) &&
                    string.Equals(actEl.GetString(), "CancelAuthorize", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        // A refund moves money, so an informational credit can only be a released authorization.
        return IsInformationalTransaction(txNode) &&
               txNode.TryGetProperty("AmountCredit", out var creditEl) &&
               creditEl.ValueKind == JsonValueKind.Number &&
               creditEl.TryGetDecimal(out var credit) &&
               credit > 0m;
    }

    private static bool IsUnconfirmedLookupStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests ||
        (int)statusCode >= 500;

    private static bool IsRiverty(string? serviceCode) =>
        string.Equals(serviceCode, RivertyServiceCode, StringComparison.OrdinalIgnoreCase);

    private static string BuildRivertyInvoiceNumber(Guid invoiceId) =>
        invoiceId.ToString("N")[..RivertyInvoiceMaxLength];

    private static string BuildRivertyRefundInvoiceNumber(string originalInvoice)
    {
        var baseNumber = originalInvoice.Length > RivertyRefundInvoiceBaseLength
            ? originalInvoice[..RivertyRefundInvoiceBaseLength]
            : originalInvoice;
        return $"{baseNumber}-R{Guid.NewGuid().ToString("N")[..4]}";
    }

    private static Guid? ResolveInvoiceId(JsonElement txNode)
    {
        if (Guid.TryParse(GetAdditionalParameter(txNode, InvoiceIdParameterName), out var additionalId))
        {
            return additionalId;
        }

        return txNode.TryGetProperty("Invoice", out var invoiceEl) &&
               Guid.TryParse(invoiceEl.GetString()?.Trim(), out var invoiceId)
            ? invoiceId
            : null;
    }

    private static string? GetAdditionalParameter(JsonElement txNode, string name)
    {
        if (!txNode.TryGetProperty("AdditionalParameters", out var container) ||
            container.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // Requests use "AdditionalParameter"; Buckaroo echoes the values back under "List".
        foreach (var listName in (string[])["List", "AdditionalParameter"])
        {
            if (!container.TryGetProperty(listName, out var list) || list.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("Name", out var nameEl) &&
                    string.Equals(nameEl.GetString(), name, StringComparison.OrdinalIgnoreCase) &&
                    item.TryGetProperty("Value", out var valueEl))
                {
                    return valueEl.ValueKind == JsonValueKind.String ? valueEl.GetString() : valueEl.ToString();
                }
            }
        }

        return null;
    }

    private static object BuildAdditionalParameters(Guid invoiceId, decimal? vatPercentage)
    {
        var parameters = new List<object>
        {
            new { Name = InvoiceIdParameterName, Value = invoiceId.ToString("N") }
        };

        if (vatPercentage.HasValue)
        {
            parameters.Add(new { Name = VatPercentageParameterName, Value = FormatDecimal(vatPercentage.Value) });
        }

        return new { AdditionalParameter = parameters };
    }

    private static decimal GetEffectiveVatPercentage(decimal? taxAmount, decimal amount) =>
        taxAmount is > 0m && taxAmount < amount
            ? Math.Round(taxAmount.Value / (amount - taxAmount.Value) * 100m, 2, MidpointRounding.AwayFromZero)
            : 0m;

    private static List<object> BuildRivertyParameters(PaymentRequest request, decimal amount, decimal vatPercentage)
    {
        var parameters = new List<object>();

        // Order lines are absent for part payments (deposits, gift card remainders), and Riverty needs the
        // articles to add up to the amount, so those are sent as a single article.
        var lines = request.OrderLines;
        if (lines is not { Count: > 0 } || lines.Sum(l => l.TotalAmount) != amount)
        {
            lines =
            [
                new PaymentRequestLineItem
                {
                    Name = string.IsNullOrWhiteSpace(request.Description) ? "Order" : request.Description,
                    Sku = "order",
                    UnitPrice = amount,
                    TotalAmount = amount,
                    TaxRate = vatPercentage
                }
            ];
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var groupId = (i + 1).ToString(CultureInfo.InvariantCulture);
            AddParameter(parameters, "Article", groupId, "Description", line.Name);
            AddParameter(parameters, "Article", groupId, "GrossUnitPrice", FormatDecimal(line.UnitPrice));
            AddParameter(parameters, "Article", groupId, "VatPercentage", FormatDecimal(line.TaxRate));
            AddParameter(parameters, "Article", groupId, "Quantity", line.Quantity.ToString(CultureInfo.InvariantCulture));
            AddParameter(parameters, "Article", groupId, "Identifier", string.IsNullOrWhiteSpace(line.Sku) ? groupId : line.Sku);
            AddParameter(parameters, "Article", groupId, "Type", line.Type switch
            {
                "digital" => "DigitalArticle",
                "shipping_fee" => "ShippingFee",
                "discount" => "Discount",
                "surcharge" => "Surcharge",
                _ => "PhysicalArticle"
            });
        }

        // Anything still missing (birth date, salutation) is asked for on Buckaroo's page via ContinueOnIncomplete.
        var (firstName, lastName) = SplitCustomerName(request.CustomerName);
        var (street, streetNumber, streetNumberAdditional) = SplitStreet(request.BillingAddressOne, request.BillingAddressTwo);
        AddParameter(parameters, "BillingCustomer", string.Empty, "Category", "Person");
        AddParameter(parameters, "BillingCustomer", string.Empty, "FirstName", firstName);
        AddParameter(parameters, "BillingCustomer", string.Empty, "LastName", lastName);
        AddParameter(parameters, "BillingCustomer", string.Empty, "Street", street);
        AddParameter(parameters, "BillingCustomer", string.Empty, "StreetNumber", streetNumber);
        AddParameter(parameters, "BillingCustomer", string.Empty, "StreetNumberAdditional", streetNumberAdditional);
        AddParameter(parameters, "BillingCustomer", string.Empty, "PostalCode", request.BillingPostalCode);
        AddParameter(parameters, "BillingCustomer", string.Empty, "City", request.BillingTownCity);
        AddParameter(parameters, "BillingCustomer", string.Empty, "Country", request.BillingCountryCode?.ToUpperInvariant());
        AddParameter(parameters, "BillingCustomer", string.Empty, "MobilePhone", request.BillingPhone);
        AddParameter(parameters, "BillingCustomer", string.Empty, "Email", request.CustomerEmail);

        return parameters;
    }

    private static List<object> BuildRivertyPartialRefundParameters(string? reason, decimal amount, decimal vatPercentage)
    {
        var parameters = new List<object>();
        AddParameter(parameters, "Article", "1", "RefundType", "Refund");
        AddParameter(parameters, "Article", "1", "Description", string.IsNullOrWhiteSpace(reason) ? "Refund" : reason);
        AddParameter(parameters, "Article", "1", "GrossUnitPrice", FormatDecimal(amount));
        AddParameter(parameters, "Article", "1", "VatPercentage", FormatDecimal(vatPercentage));
        AddParameter(parameters, "Article", "1", "Quantity", "1");
        AddParameter(parameters, "Article", "1", "Identifier", "refund");
        return parameters;
    }

    private static void AddParameter(List<object> parameters, string groupType, string groupId, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            parameters.Add(new { Name = name, GroupType = groupType, GroupID = groupId, Value = value.Trim() });
        }
    }

    private static string FormatDecimal(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private static (string? FirstName, string? LastName) SplitCustomerName(string? customerName)
    {
        var name = customerName?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return (null, null);
        }

        var separator = name.IndexOf(' ');
        return separator < 0 ? (null, name) : (name[..separator], name[(separator + 1)..].Trim());
    }

    private static (string? Street, string? Number, string? Additional) SplitStreet(string? addressOne, string? addressTwo)
    {
        var address = addressOne?.Trim();
        if (string.IsNullOrEmpty(address))
        {
            return (null, null, null);
        }

        var match = StreetPattern().Match(address);
        if (!match.Success && addressTwo?.Trim() is { Length: > 0 } second && char.IsAsciiDigit(second[0]))
        {
            match = StreetPattern().Match($"{address} {second}");
        }

        return match.Success
            ? (match.Groups["street"].Value, match.Groups["number"].Value, match.Groups["additional"].Value.TrimStart('-', '/', ' '))
            : (address, null, null);
    }

    [GeneratedRegex(@"^(?<street>.+?)\s+(?<number>[0-9]+)\s*(?<additional>[\p{L}/-].*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex StreetPattern();

    private static bool TryGetHeader(IDictionary<string, string> headers, string name, out string value)
    {
        foreach (var kvp in headers)
        {
            if (string.Equals(kvp.Key, name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kvp.Value))
            {
                value = kvp.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static int ExtractStatusCode(JsonElement root) =>
        root.TryGetProperty("Status", out var st) &&
        st.ValueKind == JsonValueKind.Object &&
        st.TryGetProperty("Code", out var codeEl) &&
        codeEl.ValueKind == JsonValueKind.Object &&
        codeEl.TryGetProperty("Code", out var numEl) &&
        numEl.TryGetInt32(out var code)
            ? code
            : 0;

    private static bool IsSepaReversalOrChargebackTransaction(JsonElement txNode)
    {
        if (txNode.TryGetProperty("TransactionType", out var ttEl) &&
            ttEl.ValueKind == JsonValueKind.String)
        {
            var txType = ttEl.GetString()?.Trim();
            if (string.Equals(txType, "C501", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(txType, "C502", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (txNode.TryGetProperty("Services", out var servicesEl) && servicesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var svc in servicesEl.EnumerateArray())
            {
                if (svc.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var action = svc.TryGetProperty("Action", out var actEl) ? actEl.GetString()?.Trim() : null;
                if (string.Equals(action, "Reversal", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(action, "Storno", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(action, "Chargeback", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (txNode.TryGetProperty("RelatedTransactions", out var relEl) && relEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var rel in relEl.EnumerateArray())
            {
                if (rel.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var relationType = rel.TryGetProperty("RelationType", out var rtEl) ? rtEl.GetString() : null;
                if (IsReversalRelationType(relationType))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsReversalRelationType(string? relationType)
    {
        if (string.IsNullOrWhiteSpace(relationType))
        {
            return false;
        }

        var normalized = relationType.Trim();
        return normalized.Contains("reversal", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("storno", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("chargeback", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("reject", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractStatusSubCodeReason(JsonElement root)
    {
        if (!root.TryGetProperty("Status", out var st) || st.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (st.TryGetProperty("SubCode", out var subEl) && subEl.ValueKind == JsonValueKind.Object)
        {
            var code = subEl.TryGetProperty("Code", out var codeEl) ? codeEl.GetString()?.Trim() : null;
            var description = subEl.TryGetProperty("Description", out var descEl) ? descEl.GetString()?.Trim() : null;
            if (!string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(description))
            {
                return $"{code}: {description}";
            }

            if (!string.IsNullOrWhiteSpace(code) || !string.IsNullOrWhiteSpace(description))
            {
                return code ?? description;
            }
        }

        if (st.TryGetProperty("Code", out var mainEl) &&
            mainEl.ValueKind == JsonValueKind.Object &&
            mainEl.TryGetProperty("Description", out var mainDescEl))
        {
            return mainDescEl.GetString()?.Trim();
        }

        return null;
    }

    private static DateTime? ExtractStatusDateTimeUtc(JsonElement root)
    {
        if (root.TryGetProperty("Status", out var st) &&
            st.ValueKind == JsonValueKind.Object &&
            st.TryGetProperty("DateTime", out var dtEl) &&
            dtEl.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(dtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed.UtcDateTime;
        }

        return null;
    }

    private static bool FixedTimeEqualsExact(string expected, string provided)
    {
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(provided);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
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

    private sealed record BuckarooConfig(
        string WebsiteKey,
        string SecretKey,
        string Culture,
        bool IsManualCapture,
        string BaseUrl);

    private sealed record BuckarooTransactionInfo(
        bool Success,
        string? ServiceCode,
        string? Invoice,
        string? Currency,
        decimal? AmountDebit,
        Guid? InvoiceId,
        decimal? VatPercentage,
        string? ErrorMessage);
}
