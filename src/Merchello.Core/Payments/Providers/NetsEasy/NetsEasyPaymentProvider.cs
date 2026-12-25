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

namespace Merchello.Core.Payments.Providers.NetsEasy;

/// <summary>
/// Nets Easy (Nexi Checkout) payment provider for Nordic markets (DK, NO, SE, FI).
/// Uses Nets Easy REST API v1 with Hosted Checkout redirect, Dankort/Vipps/MobilePay/Swish support,
/// charge capture, authorization voiding, full/partial refunds, and constant-time webhook authorization verification.
/// </summary>
public partial class NetsEasyPaymentProvider(
    ILogger<NetsEasyPaymentProvider> logger,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null) : PaymentProviderBase, IDisposable
{
    private const string ProviderAlias = Constants.PaymentProviders.Aliases.NetsEasy;
    private const string HttpClientName = "NetsEasy";
    private const string LiveBaseUrl = "https://api.dibspayment.eu/v1/";
    private const string TestBaseUrl = "https://test.api.dibspayment.eu/v1/";
    private const string SkipValidationHeader = "X-Merchello-Skip-Validation";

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

    private volatile NetsEasyConfig? _config;

    public bool IsTestMode => Configuration?.IsTestMode ?? true;

    [GeneratedRegex("^[a-zA-Z0-9]{8,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex WebhookSecretFormatRegex();

    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = ProviderAlias,
        DisplayName = "Nets Easy (Nexi)",
        Icon = "icon-credit-card",
        IconHtml = ProviderBrandLogoCatalog.NetsEasy,
        Description = "Accept Nordic payments via Nets Easy / Nexi Checkout (Cards, Dankort, Vipps, MobilePay, Swish).",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsAuthAndCapture = true,
        RequiresWebhook = true,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false,
        RequiresProviderCustomerId = false,
        SetupInstructions = """
            ## Nets Easy (Nexi Checkout) Setup Instructions

            1. Sign in to the [Nexi Checkout Portal](https://portal.dibspayment.eu).
            2. Navigate to **Company → Integration** and copy your **Secret Key** (`test-secret-key-...` / `live-secret-key-...`) and **Checkout Key**.
            3. Enter a **Webhook Authorization Secret** containing **8–32 alphanumeric characters (`[a-zA-Z0-9]{8,32}`)** — Nets Easy rejects webhook secrets containing symbols or falling outside 8–32 characters. Webhooks are registered per payment to:
               `https://your-site.com/umbraco/merchello/webhooks/payments/nets-easy`
            4. Uncheck **Test Mode** to switch from `test.api.dibspayment.eu` to `api.dibspayment.eu`.
            """
    };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = "nets-easy",
            DisplayName = "Nets Easy Checkout",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.NetsEasy,
            CheckoutIconHtml = ProviderBrandLogoCatalog.NetsEasy,
            Description = "Pay with Cards, Dankort, Vipps, MobilePay, or Swish via Nets Easy.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = true,
            DefaultSortOrder = 10
        },
        new PaymentMethodDefinition
        {
            Alias = "dankort",
            DisplayName = "Dankort",
            Icon = "icon-credit-card",
            IconHtml = ProviderBrandLogoCatalog.NetsEasy,
            Description = "Pay with Dankort via Nets Easy.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 11,
            SupportedRegions = [new PaymentMethodRegion { Code = "DK", Name = "Denmark" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "vipps",
            DisplayName = "Vipps",
            Icon = "icon-phone",
            IconHtml = ProviderBrandLogoCatalog.NetsEasy,
            Description = "Pay with Vipps via Nets Easy.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 12,
            SupportedRegions = [new PaymentMethodRegion { Code = "NO", Name = "Norway" }]
        },
        new PaymentMethodDefinition
        {
            Alias = "mobilepay",
            DisplayName = "MobilePay",
            Icon = "icon-phone",
            IconHtml = ProviderBrandLogoCatalog.NetsEasy,
            Description = "Pay with MobilePay via Nets Easy.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 13,
            SupportedRegions =
            [
                new PaymentMethodRegion { Code = "DK", Name = "Denmark" },
                new PaymentMethodRegion { Code = "FI", Name = "Finland" }
            ]
        },
        new PaymentMethodDefinition
        {
            Alias = "swish",
            DisplayName = "Swish",
            Icon = "icon-phone",
            IconHtml = ProviderBrandLogoCatalog.NetsEasy,
            Description = "Pay with Swish via Nets Easy.",
            IntegrationType = PaymentIntegrationType.Redirect,
            ShowInCheckoutByDefault = false,
            DefaultSortOrder = 14,
            SupportedRegions = [new PaymentMethodRegion { Code = "SE", Name = "Sweden" }]
        }
    ];

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new()
            {
                Key = "secretKey",
                Label = "Secret Key",
                Description = "Your Nets Easy Secret API Key from Nexi Checkout Portal",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "test-secret-key-..."
            },
            new()
            {
                Key = "checkoutKey",
                Label = "Checkout Key",
                Description = "Optional Nets Easy public Checkout Key",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "test-checkout-key-..."
            },
            new()
            {
                Key = "webhookSecret",
                Label = "Webhook Authorization Secret",
                Description = "Shared secret sent by Nets Easy in the Authorization header on webhook callbacks (must be 8–32 alphanumeric characters: [a-zA-Z0-9]{8,32})",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "8 to 32 alphanumeric characters"
            },
            new()
            {
                Key = "termsUrl",
                Label = "Terms URL",
                Description = "Public HTTPS URL of your store Terms & Conditions (required by Nets Easy Hosted Checkout)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "https://your-site.com/terms"
            },
            new()
            {
                Key = "autoCharge",
                Label = "Auto Charge",
                Description = "Automatically charge authorized payments immediately",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "true"
            }
        ]);
    }

    public override async ValueTask ConfigureAsync(
        PaymentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        var secretKey = configuration?.GetValue("secretKey")?.Trim();
        var webhookSecret = configuration?.GetValue("webhookSecret")?.Trim();
        var termsUrl = configuration?.GetValue("termsUrl")?.Trim();
        var autoCharge = configuration?.GetBool("autoCharge", defaultValue: true) ?? true;

        if (string.IsNullOrWhiteSpace(secretKey) && string.IsNullOrWhiteSpace(webhookSecret))
        {
            _config = null;
            return;
        }

        if (!string.IsNullOrWhiteSpace(webhookSecret) && !WebhookSecretFormatRegex().IsMatch(webhookSecret))
        {
            logger.LogWarning(
                "Nets Easy webhookSecret does not match Nets Easy's 8-32 alphanumeric requirement ([a-zA-Z0-9]{{8,32}}). Nets Easy may reject webhook registration.");
        }

        _config = new NetsEasyConfig(
            SecretKey: secretKey ?? string.Empty,
            WebhookSecret: webhookSecret ?? string.Empty,
            TermsUrl: termsUrl,
            AutoCharge: autoCharge,
            BaseUrl: IsTestMode ? TestBaseUrl : LiveBaseUrl);
    }

    public override async Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config || string.IsNullOrWhiteSpace(config.SecretKey))
        {
            return PaymentSessionResult.Failed("Nets Easy is not configured. Please add your Secret Key.");
        }

        if (request.Amount <= 0m)
        {
            return PaymentSessionResult.Failed("Payment amount must be greater than zero.");
        }

        if (string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            return PaymentSessionResult.Failed("Return URL is required for Nets Easy payments.");
        }

        try
        {
            var currency = request.Currency.Trim().ToUpperInvariant();
            var minorAmount = currencyService.ToMinorUnits(request.Amount, currency);
            var invoiceRef = request.InvoiceId.ToString("N");
            var orderItems = BuildOrderItems(request, invoiceRef, currency, minorAmount);

            var returnUrl = BuildReturnUrl(request.ReturnUrl, request.InvoiceId);
            var rawCancelUrl = string.IsNullOrWhiteSpace(request.CancelUrl) ? request.ReturnUrl : request.CancelUrl;
            var cancelUrl = BuildReturnUrl(rawCancelUrl, request.InvoiceId);

            var body = new Dictionary<string, object?>
            {
                ["myReference"] = invoiceRef,
                ["order"] = new
                {
                    items = orderItems,
                    amount = minorAmount,
                    currency,
                    reference = invoiceRef
                },
                ["checkout"] = new
                {
                    integrationType = "HostedPaymentPage",
                    returnUrl,
                    cancelUrl,
                    termsUrl = string.IsNullOrWhiteSpace(config.TermsUrl) ? request.ReturnUrl : config.TermsUrl,
                    charge = config.AutoCharge
                }
            };

            var methodConfigName = MapMethodAliasToPaymentMethodName(request.MethodAlias, currency);
            if (!string.IsNullOrWhiteSpace(methodConfigName))
            {
                body["paymentMethodsConfiguration"] = new[]
                {
                    new { name = methodConfigName, enabled = true }
                };
            }

            if (!string.IsNullOrWhiteSpace(request.WebhookUrl) && !string.IsNullOrWhiteSpace(config.WebhookSecret))
            {
                body["notifications"] = new
                {
                    webHooks = new[]
                    {
                        new { eventName = "payment.reservation.created.v2", url = request.WebhookUrl, authorization = config.WebhookSecret },
                        new { eventName = "payment.charge.created.v2", url = request.WebhookUrl, authorization = config.WebhookSecret },
                        new { eventName = "payment.charge.failed", url = request.WebhookUrl, authorization = config.WebhookSecret },
                        new { eventName = "payment.refund.completed", url = request.WebhookUrl, authorization = config.WebhookSecret },
                        new { eventName = "payment.refund.failed", url = request.WebhookUrl, authorization = config.WebhookSecret },
                        new { eventName = "payment.cancel.created", url = request.WebhookUrl, authorization = config.WebhookSecret }
                    }
                };
            }

            using var response = await SendAsync(config, HttpMethod.Post, "payments", body, idempotencyKey: null, cancellationToken);
            var responseText = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Nets Easy CreatePaymentSession API error ({StatusCode}) for invoice {InvoiceId}: {ResponseBody}",
                    (int)response.StatusCode,
                    request.InvoiceId,
                    TruncateForLog(responseText));
                return PaymentSessionResult.Failed(
                    $"Nets Easy API error ({(int)response.StatusCode}).",
                    ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            using var doc = JsonDocument.Parse(responseText);
            var root = doc.RootElement;
            var paymentId = root.TryGetProperty("paymentId", out var pidEl) ? pidEl.GetString() : null;
            var hostedUrl = root.TryGetProperty("hostedPaymentPageUrl", out var urlEl) ? urlEl.GetString() : null;

            if (string.IsNullOrWhiteSpace(paymentId) || string.IsNullOrWhiteSpace(hostedUrl))
            {
                return PaymentSessionResult.Failed("Nets Easy did not return a paymentId and hostedPaymentPageUrl.");
            }

            return PaymentSessionResult.Redirect(hostedUrl, paymentId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating Nets Easy session for invoice {InvoiceId}", request.InvoiceId);
            return PaymentSessionResult.Failed("An unexpected error occurred while creating the Nets Easy payment session.");
        }
    }

    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config || string.IsNullOrWhiteSpace(config.SecretKey))
        {
            return PaymentResult.TransientFailure("Nets Easy is not configured.");
        }

        var paymentId = request.SessionId;
        if (string.IsNullOrWhiteSpace(paymentId) && request.RedirectParams != null)
        {
            request.RedirectParams.TryGetValue("paymentid", out paymentId);
            paymentId ??= request.RedirectParams.GetValueOrDefault("paymentId");
        }

        if (string.IsNullOrWhiteSpace(paymentId))
        {
            return PaymentResult.Failed("Nets Easy paymentId is required.");
        }

        try
        {
            var lookup = await FetchPaymentSummaryAsync(config, paymentId, cancellationToken);
            if (!lookup.Success)
            {
                var lookupError = lookup.ErrorMessage ?? "Nets Easy status lookup failed.";
                return lookup.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound
                    ? PaymentResult.Failed(lookupError, "payment_not_found")
                    : PaymentResult.TransientFailure(lookupError);
            }

            if (request.InvoiceId != Guid.Empty)
            {
                var returnedRef = lookup.OrderReference ?? lookup.MyReference;
                if (string.IsNullOrWhiteSpace(returnedRef))
                {
                    return PaymentMismatch.CreateWithoutReference(
                        lookup.ChargedAmount <= 0 && lookup.CancelledAmount > 0 && lookup.CancelledAmount >= lookup.ReservedAmount,
                        paymentId);
                }

                if (!string.Equals(returnedRef, request.InvoiceId.ToString("N"), StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(returnedRef, request.InvoiceId.ToString("D"), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentResult.Failed("Nets Easy payment reference does not match the requested invoice.", "invoice_mismatch");
                }
            }

            var currency = lookup.Currency;
            if (!string.IsNullOrWhiteSpace(request.CurrencyCode))
            {
                if (string.IsNullOrWhiteSpace(currency) ||
                    !string.Equals(currency, request.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return PaymentMismatch.Create(
                        lookup.ChargedAmount > 0 || lookup.ReservedAmount > lookup.CancelledAmount,
                        $"Nets Easy payment currency ({currency ?? "missing"}) does not match expected currency ({request.CurrencyCode}).",
                        "currency_mismatch",
                        paymentId);
                }
            }

            currency ??= "DKK";

            if (lookup.ChargedAmount > 0)
            {
                return PaymentResult.Completed(paymentId, currencyService.FromMinorUnits(lookup.ChargedAmount, currency));
            }

            if (lookup.CancelledAmount > 0 && (lookup.ReservedAmount <= 0 || lookup.CancelledAmount >= lookup.ReservedAmount))
            {
                return PaymentResult.Cancelled("Nets Easy payment was cancelled.");
            }

            if (lookup.ReservedAmount > 0)
            {
                var activeReserved = Math.Max(0L, lookup.ReservedAmount - lookup.CancelledAmount);
                return PaymentResult.Authorized(paymentId, currencyService.FromMinorUnits(activeReserved, currency));
            }

            return PaymentResult.Pending(paymentId, currencyService.Round(request.Amount ?? 0m, currency));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error verifying Nets Easy payment {PaymentId}", paymentId);
            return PaymentResult.TransientFailure("The Nets Easy payment status could not be confirmed.");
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
        if (_config is not { } config || string.IsNullOrWhiteSpace(config.SecretKey))
        {
            return PaymentCaptureResult.Failure("Nets Easy is not configured.");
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
            string? orderRef = null;
            long minorAmount;

            if (!amount.HasValue || string.IsNullOrWhiteSpace(resolvedCurrency))
            {
                var paymentInfo = await FetchPaymentSummaryAsync(config, transactionId, cancellationToken);
                if (!paymentInfo.Success)
                {
                    return PaymentCaptureResult.Failure(paymentInfo.ErrorMessage ?? "Unable to retrieve Nets Easy payment details for capture.");
                }

                resolvedCurrency ??= !string.IsNullOrWhiteSpace(paymentInfo.Currency)
                    ? paymentInfo.Currency.Trim().ToUpperInvariant()
                    : "DKK";
                orderRef = paymentInfo.OrderReference;

                if (!amount.HasValue)
                {
                    var remainingReserved = paymentInfo.ReservedAmount - paymentInfo.ChargedAmount - paymentInfo.CancelledAmount;
                    if (remainingReserved <= 0)
                    {
                        return PaymentCaptureResult.Failure("No remaining reserved amount available to capture on Nets Easy payment.");
                    }

                    minorAmount = remainingReserved;
                }
                else
                {
                    minorAmount = currencyService.ToMinorUnits(amount.Value, resolvedCurrency);
                }
            }
            else
            {
                minorAmount = currencyService.ToMinorUnits(amount.Value, resolvedCurrency);
            }

            if (minorAmount <= 0)
            {
                return PaymentCaptureResult.Failure("Capture amount must be greater than zero.");
            }

            var quantizedAmount = currencyService.FromMinorUnits(minorAmount, resolvedCurrency);
            var chargePayload = new
            {
                amount = minorAmount,
                orderItems = new[]
                {
                    CreateSingleOrderItem(orderRef ?? transactionId, "Payment capture", minorAmount)
                },
                // One payment is captured once, so the rest of the reservation is released
                finalCharge = true
            };

            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                $"payments/{Uri.EscapeDataString(transactionId)}/charges",
                chargePayload,
                idempotencyKey: request.IdempotencyKey ?? Guid.NewGuid().ToString("N"),
                cancellationToken);

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Nets Easy charge failed ({StatusCode}) for payment {PaymentId}: {ResponseBody}",
                    (int)response.StatusCode,
                    transactionId,
                    TruncateForLog(text));
                var message = $"Nets Easy charge failed ({(int)response.StatusCode}).";
                return IsRefusedCharge(response.StatusCode, text)
                    ? PaymentCaptureResult.Failure(message)
                    : CaptureFailure.FromStatus((int)response.StatusCode, message);
            }

            using var doc = JsonDocument.Parse(text);
            _ = doc.RootElement.TryGetProperty("chargeId", out _);
            // Keep Payment.TransactionId anchored to paymentId so subsequent payment.charge.created.v2
            // and payment.refund.completed webhooks reconcile cleanly without inserting duplicate rows.
            return PaymentCaptureResult.Successful(transactionId, quantizedAmount, replacePaymentTransactionId: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing Nets Easy payment {PaymentId}", transactionId);
            return CaptureFailure.FromException(ex, "An unexpected error occurred while capturing the Nets Easy payment.");
        }
    }

    public override async Task<PaymentVoidResult> VoidPaymentAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config || string.IsNullOrWhiteSpace(config.SecretKey))
        {
            return PaymentVoidResult.Failure("Nets Easy is not configured.");
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return PaymentVoidResult.Failure("Transaction ID is required.");
        }

        try
        {
            var paymentInfo = await FetchPaymentSummaryAsync(config, transactionId, cancellationToken);
            if (!paymentInfo.Success)
            {
                return PaymentVoidResult.Failure(paymentInfo.ErrorMessage ?? "Unable to retrieve Nets Easy payment details for void.");
            }

            var remainingReserved = paymentInfo.ReservedAmount - paymentInfo.ChargedAmount - paymentInfo.CancelledAmount;
            if (remainingReserved <= 0)
            {
                return PaymentVoidResult.Failure("No remaining reserved amount available to cancel on Nets Easy payment.");
            }

            using var response = await SendAsync(
                config,
                HttpMethod.Post,
                $"payments/{Uri.EscapeDataString(transactionId)}/cancels",
                new { amount = remainingReserved },
                idempotencyKey: Guid.NewGuid().ToString("N"),
                cancellationToken);

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Nets Easy cancel failed ({StatusCode}) for payment {PaymentId}: {ResponseBody}",
                    (int)response.StatusCode,
                    transactionId,
                    TruncateForLog(text));
                return PaymentVoidResult.Failure($"Nets Easy cancel failed ({(int)response.StatusCode}).");
            }

            return PaymentVoidResult.Successful(transactionId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error cancelling Nets Easy payment {PaymentId}", transactionId);
            return PaymentVoidResult.Failure("An unexpected error occurred while voiding the Nets Easy authorization.");
        }
    }

    public override async Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_config is not { } config || string.IsNullOrWhiteSpace(config.SecretKey))
        {
            return RefundResult.Refused("Nets Easy is not configured.");
        }

        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Refused("Transaction ID is required.");
        }

        if (request.Amount.HasValue && request.Amount.Value <= 0m)
        {
            return RefundResult.Refused("Refund amount must be greater than zero.");
        }

        var refundAmount = request.Amount ?? request.OriginalAmount ?? 0m;
        if (refundAmount <= 0m)
        {
            return RefundResult.Refused("Refund amount must be greater than zero.");
        }

        var currency = (request.CurrencyCode ?? "DKK").Trim().ToUpperInvariant();
        var minorAmount = currencyService.ToMinorUnits(refundAmount, currency);
        if (minorAmount <= 0)
        {
            return RefundResult.Refused("Refund amount must be greater than zero.");
        }

        var quantizedAmount = currencyService.FromMinorUnits(minorAmount, currency);
        var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? request.IdempotencyKey.Trim()
            : Guid.NewGuid().ToString("N");
        var refundReason = string.IsNullOrWhiteSpace(request.Reason) ? "Merchello refund" : request.Reason;
        long refundedMinorTotal = 0;

        try
        {
            // Payments store paymentId as TransactionId; resolve all charges (multi-capture safe) before posting
            // /charges/{chargeId}/refunds, falling back to request.TransactionId for legacy payments storing chargeId directly.
            var charges = await TryResolveChargesFromPaymentAsync(config, request.TransactionId, cancellationToken);
            if (charges.Count == 0)
            {
                return await ExecuteSingleChargeRefundAsync(
                    config,
                    request.TransactionId,
                    request.TransactionId,
                    refundReason,
                    minorAmount,
                    quantizedAmount,
                    idempotencyKey,
                    cancellationToken);
            }

            // Prefer a single charge that can absorb the full refund amount.
            var singleTarget = charges.FirstOrDefault(c => c.RemainingMinorAmount >= minorAmount);
            if (!string.IsNullOrWhiteSpace(singleTarget.ChargeId))
            {
                return await ExecuteSingleChargeRefundAsync(
                    config,
                    request.TransactionId,
                    singleTarget.ChargeId,
                    refundReason,
                    minorAmount,
                    quantizedAmount,
                    idempotencyKey,
                    cancellationToken);
            }

            // Distribute across multiple partial-capture charges when no single charge has enough remaining capacity.
            var eligibleCharges = charges.Where(c => c.RemainingMinorAmount > 0).ToList();
            long totalRemaining = 0;
            foreach (var charge in eligibleCharges)
            {
                totalRemaining = charge.RemainingMinorAmount >= long.MaxValue - totalRemaining
                    ? long.MaxValue
                    : totalRemaining + charge.RemainingMinorAmount;
            }

            if (totalRemaining < minorAmount)
            {
                logger.LogWarning(
                    "Nets Easy refund of {RequestedMinor} minor units exceeds remaining refundable amount ({RemainingMinor}) across {ChargeCount} charge(s) for payment {TransactionId}.",
                    minorAmount,
                    totalRemaining,
                    eligibleCharges.Count,
                    request.TransactionId);
                return RefundResult.Refused("Requested refund exceeds remaining refundable amount across captured Nets Easy charges.");
            }

            var remainingToRefund = minorAmount;
            var refundedIds = new List<string>(eligibleCharges.Count);

            foreach (var charge in eligibleCharges)
            {
                if (remainingToRefund <= 0)
                {
                    break;
                }

                var sliceMinor = Math.Min(remainingToRefund, charge.RemainingMinorAmount);
                var sliceIdempotencyKey = BuildChargeRefundIdempotencyKey(idempotencyKey, charge.ChargeId);
                var slicePayload = new
                {
                    amount = sliceMinor,
                    orderItems = new[]
                    {
                        CreateSingleOrderItem(request.TransactionId, refundReason, sliceMinor)
                    }
                };

                using var sliceResponse = await SendAsync(
                    config,
                    HttpMethod.Post,
                    $"charges/{Uri.EscapeDataString(charge.ChargeId)}/refunds",
                    slicePayload,
                    sliceIdempotencyKey,
                    cancellationToken);

                var sliceText = await sliceResponse.Content.ReadAsStringAsync(cancellationToken);
                if (!sliceResponse.IsSuccessStatusCode)
                {
                    logger.LogError(
                        "Nets Easy split refund failed ({StatusCode}) on charge {ChargeId} for payment {TransactionId} after refunding {RefundedMinor} minor units ({RefundIds}): {ResponseBody}",
                        (int)sliceResponse.StatusCode,
                        charge.ChargeId,
                        request.TransactionId,
                        refundedMinorTotal,
                        string.Join(",", refundedIds),
                        TruncateForLog(sliceText));
                    return refundedMinorTotal > 0
                        ? RefundResult.Failure($"Nets Easy split refund partially completed ({currencyService.FromMinorUnits(refundedMinorTotal, currency)} {currency} refunded; manual reconciliation required) before failing ({(int)sliceResponse.StatusCode}).")
                        : RefundFailure.FromStatus((int)sliceResponse.StatusCode, $"Nets Easy refund failed ({(int)sliceResponse.StatusCode}).");
                }

                using var sliceDoc = JsonDocument.Parse(sliceText);
                var sliceRefundId = sliceDoc.RootElement.TryGetProperty("refundId", out var rid) && !string.IsNullOrWhiteSpace(rid.GetString())
                    ? rid.GetString()!
                    : $"nets_ref_{Guid.NewGuid():N}";
                refundedIds.Add(sliceRefundId);
                refundedMinorTotal += sliceMinor;
                remainingToRefund -= sliceMinor;
            }

            return new RefundResult
            {
                Success = true,
                RefundTransactionId = string.Join(",", refundedIds),
                AmountRefunded = quantizedAmount,
                ComponentRefundTransactionIds = refundedIds.Count > 1 ? refundedIds : null
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refunding Nets Easy charge {ChargeId}", request.TransactionId);
            const string message = "An unexpected error occurred while refunding the Nets Easy payment.";
            return refundedMinorTotal > 0 ? RefundResult.Failure(message) : RefundFailure.FromException(ex, message, isSent: true);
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

        if (_config is not { } config || string.IsNullOrWhiteSpace(config.WebhookSecret))
        {
            return Task.FromResult(false);
        }

        if (!TryGetHeader(headers, "Authorization", out var authHeader))
        {
            return Task.FromResult(false);
        }

        var expected = Encoding.UTF8.GetBytes(config.WebhookSecret);
        var provided = Encoding.UTF8.GetBytes(authHeader.Trim());
        return Task.FromResult(expected.Length == provided.Length && CryptographicOperations.FixedTimeEquals(expected, provided));
    }

    public override async Task<WebhookProcessingResult> ProcessWebhookAsync(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var eventId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var eventName = root.TryGetProperty("event", out var evEl) ? evEl.GetString() ?? string.Empty : string.Empty;
            var data = root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object
                ? dataEl
                : root;

            var paymentId = data.TryGetProperty("paymentId", out var pidEl) ? pidEl.GetString() ?? string.Empty : string.Empty;
            string? currency = null;
            long? minorAmount = null;
            if (data.TryGetProperty("amount", out var amtObj) && amtObj.ValueKind == JsonValueKind.Object)
            {
                if (amtObj.TryGetProperty("currency", out var curEl))
                {
                    currency = curEl.GetString()?.Trim().ToUpperInvariant();
                }

                if (amtObj.TryGetProperty("amount", out var minorEl) && TryGetInt64Flexible(minorEl, out var parsedMinor))
                {
                    minorAmount = parsedMinor;
                }
            }

            Guid? invoiceId = TryExtractGuid(data, "myReference")
                ?? TryExtractGuid(data, "orderReference")
                ?? (data.TryGetProperty("order", out var orderObj) && orderObj.ValueKind == JsonValueKind.Object
                    ? TryExtractGuid(orderObj, "reference")
                    : null);

            var normalizedEvent = NormalizeEventName(eventName);
            var isSimulated = IsTestMode &&
                              TryGetHeader(headers, SkipValidationHeader, out var skip) &&
                              string.Equals(skip, "true", StringComparison.OrdinalIgnoreCase);
            NetsEasyPaymentSummary? summary = null;
            if ((!invoiceId.HasValue || string.IsNullOrWhiteSpace(currency) || (IsPaymentStateEvent(normalizedEvent) && !isSimulated)) &&
                _config is { SecretKey.Length: > 0 } config &&
                !string.IsNullOrWhiteSpace(paymentId))
            {
                var fetched = await FetchPaymentSummaryAsync(config, paymentId, cancellationToken);
                if (!fetched.Success && !isSimulated && IsHandledEvent(normalizedEvent))
                {
                    // Nexi sends the event again
                    return WebhookProcessingResult.Failure(fetched.ErrorMessage ?? "Nets Easy status lookup failed.");
                }

                if (fetched.Success)
                {
                    summary = fetched;
                    if (!invoiceId.HasValue)
                    {
                        var fetchedRef = fetched.OrderReference ?? fetched.MyReference;
                        if (!string.IsNullOrWhiteSpace(fetchedRef) && Guid.TryParse(fetchedRef, out var fetchedGuid))
                        {
                            invoiceId = fetchedGuid;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(currency) && !string.IsNullOrWhiteSpace(fetched.Currency))
                    {
                        currency = fetched.Currency.Trim().ToUpperInvariant();
                    }
                }
            }

            decimal? amount = minorAmount.HasValue
                ? currencyService.FromMinorUnits(minorAmount.Value, currency ?? "DKK")
                : null;

            var eventType = normalizedEvent switch
            {
                "payment.charge.created" => WebhookEventType.PaymentCompleted,
                "payment.reservation.created" => WebhookEventType.PaymentCompleted,
                "payment.refund.completed" => WebhookEventType.RefundCompleted,
                "payment.refund.failed" => WebhookEventType.RefundFailed,
                "payment.cancel.created" => WebhookEventType.PaymentCancelled,
                "payment.charge.failed" or "payment.reservation.failed" => WebhookEventType.PaymentFailed,
                _ => WebhookEventType.Unknown
            };

            var isAuthorizedOnly = normalizedEvent == "payment.reservation.created";
            var isCapturedTotal = false;
            if (summary is { } paid &&
                IsPaymentStateEvent(normalizedEvent) &&
                ReadPaymentState(paid, currency ?? "DKK") is { } state)
            {
                (eventType, amount, isAuthorizedOnly) = state;
                isCapturedTotal = eventType == WebhookEventType.PaymentCompleted && !isAuthorizedOnly;
            }

            var refundId = data.TryGetProperty("refundId", out var ridEl) ? ridEl.GetString() : null;
            var chargeId = data.TryGetProperty("chargeId", out var cidEl) ? cidEl.GetString() : null;
            var isRefundEvent = eventType is WebhookEventType.RefundCompleted or WebhookEventType.RefundFailed;
            var failureReason = data.TryGetProperty("error", out var errorEl) &&
                                errorEl.ValueKind == JsonValueKind.Object &&
                                errorEl.TryGetProperty("message", out var messageEl)
                ? messageEl.GetString()
                : null;

            return new WebhookProcessingResult
            {
                Success = true,
                EventType = eventType,
                EventId = eventId ?? $"{paymentId}:{eventName}",
                TransactionId = isRefundEvent && !string.IsNullOrWhiteSpace(refundId)
                    ? refundId
                    : paymentId,
                OriginalTransactionId = isRefundEvent
                    ? (!string.IsNullOrWhiteSpace(paymentId) ? paymentId : chargeId)
                    : null,
                InvoiceId = invoiceId,
                Amount = amount,
                CurrencyCode = currency,
                Reason = failureReason,
                IsAuthorizedOnly = isAuthorizedOnly,
                IsCapturedTotal = isCapturedTotal
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Invalid Nets Easy webhook payload.");
            return WebhookProcessingResult.Failure("Invalid Nets Easy webhook payload.");
        }
    }

    public override ValueTask<IReadOnlyList<WebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IReadOnlyList<WebhookEventTemplate>>(
        [
            new WebhookEventTemplate
            {
                EventType = "payment.reservation.created.v2",
                DisplayName = "Reservation Created",
                Description = "Nets Easy payment funds authorized/reserved.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new WebhookEventTemplate
            {
                EventType = "payment.charge.created.v2",
                DisplayName = "Charge Created",
                Description = "Nets Easy payment charge completed.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentCompleted
            },
            new WebhookEventTemplate
            {
                EventType = "payment.charge.failed",
                DisplayName = "Charge Failed",
                Description = "Nets Easy payment charge failed.",
                Category = WebhookEventCategory.Payment,
                MerchelloEventType = WebhookEventType.PaymentFailed
            },
            new WebhookEventTemplate
            {
                EventType = "payment.refund.completed",
                DisplayName = "Refund Completed",
                Description = "Nets Easy refund completed.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundCompleted
            },
            new WebhookEventTemplate
            {
                EventType = "payment.refund.failed",
                DisplayName = "Refund Failed",
                Description = "Nets Easy refund could not be completed.",
                Category = WebhookEventCategory.Refund,
                MerchelloEventType = WebhookEventType.RefundFailed
            }
        ]);
    }

    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        TestWebhookParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var currency = (string.IsNullOrWhiteSpace(parameters.Currency) ? "DKK" : parameters.Currency).Trim().ToUpperInvariant();
        var minor = currencyService.ToMinorUnits(parameters.Amount, currency);
        var eventName = string.IsNullOrWhiteSpace(parameters.EventType) ? "payment.charge.created.v2" : parameters.EventType;
        var invoiceRef = (parameters.InvoiceId ?? Guid.NewGuid()).ToString("N");
        var paymentId = parameters.TransactionId ?? Guid.NewGuid().ToString("N");

        var payload = !string.IsNullOrWhiteSpace(parameters.CustomPayload)
            ? parameters.CustomPayload
            : JsonSerializer.Serialize(new
            {
                id = Guid.NewGuid().ToString("N"),
                @event = eventName,
                data = new
                {
                    paymentId,
                    myReference = invoiceRef,
                    orderReference = invoiceRef,
                    amount = new { amount = minor, currency }
                }
            });

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_config is { WebhookSecret.Length: > 0 } config)
        {
            headers["Authorization"] = config.WebhookSecret;
        }

        return ValueTask.FromResult<(string, IDictionary<string, string>)>((payload, headers));
    }

    private object[] BuildOrderItems(
        PaymentRequest request,
        string invoiceRef,
        string currency,
        long totalMinorAmount)
    {
        if (request.OrderLines is { Count: > 0 })
        {
            var mapped = new List<object>(request.OrderLines.Count);
            long sumGross = 0;

            foreach (var line in request.OrderLines)
            {
                var qty = Math.Max(1, line.Quantity);
                var gross = currencyService.ToMinorUnits(line.TotalAmount, currency);
                var tax = currencyService.ToMinorUnits(line.TaxAmount, currency);
                var net = gross - tax;
                var taxRateBps = (int)Math.Round(line.TaxRate * 100m, MidpointRounding.AwayFromZero);

                int effectiveQty;
                long unitPrice;
                var name = SanitizeItemText(line.Name, "Item");
                if (net % qty == 0)
                {
                    effectiveQty = qty;
                    unitPrice = net / qty;
                }
                else
                {
                    effectiveQty = 1;
                    unitPrice = net;
                    name = $"{name} (x{qty})";
                }

                if (name.Length > 128)
                {
                    name = name[..128];
                }

                var reference = SanitizeItemText(line.Sku, invoiceRef);
                if (reference.Length > 128)
                {
                    reference = reference[..128];
                }

                sumGross += gross;
                mapped.Add(new
                {
                    reference,
                    name,
                    quantity = effectiveQty,
                    unit = "pcs",
                    unitPrice,
                    taxRate = taxRateBps,
                    taxAmount = tax,
                    grossTotalAmount = gross,
                    netTotalAmount = net
                });
            }

            if (sumGross == totalMinorAmount && mapped.Count > 0)
            {
                return [.. mapped];
            }
        }

        return
        [
            CreateSingleOrderItem(invoiceRef, request.Description ?? $"Invoice {invoiceRef}", totalMinorAmount)
        ];
    }

    private static object CreateSingleOrderItem(string reference, string name, long minorAmount)
    {
        var safeRef = SanitizeItemText(reference, "order");
        if (safeRef.Length > 128)
        {
            safeRef = safeRef[..128];
        }

        var safeName = SanitizeItemText(name, "Order");
        if (safeName.Length > 128)
        {
            safeName = safeName[..128];
        }

        return new
        {
            reference = safeRef,
            name = safeName,
            quantity = 1,
            unit = "pcs",
            unitPrice = minorAmount,
            taxRate = 0,
            taxAmount = 0,
            grossTotalAmount = minorAmount,
            netTotalAmount = minorAmount
        };
    }

    // Nets rejects the whole payment when an item name or reference contains '<', '>' or '\'
    private static string SanitizeItemText(string? value, string fallback)
    {
        var sanitized = value?
            .Replace("<", string.Empty, StringComparison.Ordinal)
            .Replace(">", string.Empty, StringComparison.Ordinal)
            .Replace("\\", string.Empty, StringComparison.Ordinal)
            .Trim();
        return string.IsNullOrEmpty(sanitized) ? fallback : sanitized;
    }

    // Naming one method disables all the others, so a method that can't take the order's currency would leave the
    // hosted page with nothing to pay with. Show every method instead.
    private static string? MapMethodAliasToPaymentMethodName(string? methodAlias, string currency) =>
        (methodAlias?.Trim().ToLowerInvariant(), currency) switch
        {
            ("dankort", "DKK") => "Dankort",
            ("vipps", "NOK") => "Vipps",
            ("mobilepay", "DKK" or "EUR") => "MobilePay",
            ("swish", "SEK") => "Swish",
            _ => null
        };

    private async Task<NetsEasyPaymentSummary> FetchPaymentSummaryAsync(
        NetsEasyConfig config,
        string paymentId,
        CancellationToken ct)
    {
        using var response = await SendAsync(
            config,
            HttpMethod.Get,
            $"payments/{Uri.EscapeDataString(paymentId)}",
            payload: null,
            idempotencyKey: null,
            ct);

        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Nets Easy GET payment failed ({StatusCode}) for payment {PaymentId}: {ResponseBody}",
                (int)response.StatusCode,
                paymentId,
                TruncateForLog(text));
            return new NetsEasyPaymentSummary(
                Success: false,
                Currency: null,
                OrderReference: null,
                MyReference: null,
                ReservedAmount: 0,
                ChargedAmount: 0,
                CancelledAmount: 0,
                ErrorMessage: $"Nets Easy status lookup failed ({(int)response.StatusCode}).",
                StatusCode: response.StatusCode);
        }

        using var doc = JsonDocument.Parse(text);
        var payment = doc.RootElement.TryGetProperty("payment", out var p) && p.ValueKind == JsonValueKind.Object
            ? p
            : doc.RootElement;

        string? orderReference = null;
        string? currency = null;
        if (payment.TryGetProperty("orderDetails", out var od) && od.ValueKind == JsonValueKind.Object)
        {
            orderReference = od.TryGetProperty("reference", out var refEl) ? refEl.GetString()?.Trim() : null;
            currency = od.TryGetProperty("currency", out var curEl) ? curEl.GetString()?.Trim() : null;
        }

        var myReference = payment.TryGetProperty("myReference", out var myRefEl) ? myRefEl.GetString()?.Trim() : null;

        long reservedAmount = 0;
        long chargedAmount = 0;
        long cancelledAmount = 0;
        if (payment.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Object)
        {
            if (summary.TryGetProperty("reservedAmount", out var resEl))
            {
                TryGetInt64Flexible(resEl, out reservedAmount);
            }

            if (summary.TryGetProperty("chargedAmount", out var chgEl))
            {
                TryGetInt64Flexible(chgEl, out chargedAmount);
            }

            if (summary.TryGetProperty("cancelledAmount", out var canEl))
            {
                TryGetInt64Flexible(canEl, out cancelledAmount);
            }
        }

        return new NetsEasyPaymentSummary(
            Success: true,
            Currency: currency,
            OrderReference: orderReference,
            MyReference: myReference,
            ReservedAmount: reservedAmount,
            ChargedAmount: chargedAmount,
            CancelledAmount: cancelledAmount,
            ErrorMessage: null);
    }

    private readonly record struct NetsEasyChargeInfo(string ChargeId, long RemainingMinorAmount);

    private async Task<RefundResult> ExecuteSingleChargeRefundAsync(
        NetsEasyConfig config,
        string transactionId,
        string targetChargeId,
        string refundReason,
        long minorAmount,
        decimal quantizedAmount,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var refundPayload = new
        {
            amount = minorAmount,
            orderItems = new[]
            {
                CreateSingleOrderItem(transactionId, refundReason, minorAmount)
            }
        };

        using var response = await SendAsync(
            config,
            HttpMethod.Post,
            $"charges/{Uri.EscapeDataString(targetChargeId)}/refunds",
            refundPayload,
            idempotencyKey,
            cancellationToken);

        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Nets Easy refund failed ({StatusCode}) for transaction {TransactionId} (charge {ChargeId}): {ResponseBody}",
                (int)response.StatusCode,
                transactionId,
                targetChargeId,
                TruncateForLog(text));
            return RefundFailure.FromStatus((int)response.StatusCode, $"Nets Easy refund failed ({(int)response.StatusCode}).");
        }

        using var doc = JsonDocument.Parse(text);
        var refundId = doc.RootElement.TryGetProperty("refundId", out var rid) && !string.IsNullOrWhiteSpace(rid.GetString())
            ? rid.GetString()!
            : $"nets_ref_{Guid.NewGuid():N}";
        return RefundResult.Successful(refundId, quantizedAmount);
    }

    private static string BuildChargeRefundIdempotencyKey(string baseKey, string chargeId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{baseKey}:{chargeId}"));
        return Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    private async Task<List<NetsEasyChargeInfo>> TryResolveChargesFromPaymentAsync(
        NetsEasyConfig config,
        string paymentId,
        CancellationToken ct)
    {
        var results = new List<NetsEasyChargeInfo>();
        using var lookup = await SendAsync(
            config,
            HttpMethod.Get,
            $"payments/{Uri.EscapeDataString(paymentId)}",
            payload: null,
            idempotencyKey: null,
            ct);
        if (!lookup.IsSuccessStatusCode)
        {
            return results;
        }

        var json = await lookup.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var payment = doc.RootElement.TryGetProperty("payment", out var p) && p.ValueKind == JsonValueKind.Object
            ? p
            : doc.RootElement;

        // Collect any top-level payment.refunds[] keyed by chargeId in case per-charge refunds[] isn't nested.
        var topLevelRefundsByCharge = new Dictionary<string, long>(StringComparer.Ordinal);
        if (payment.TryGetProperty("refunds", out var paymentRefunds) &&
            paymentRefunds.ValueKind == JsonValueKind.Array)
        {
            foreach (var refundEl in paymentRefunds.EnumerateArray())
            {
                if (refundEl.ValueKind != JsonValueKind.Object || IsFailedOrCancelledRefund(refundEl))
                {
                    continue;
                }

                if (refundEl.TryGetProperty("chargeId", out var rcEl) &&
                    !string.IsNullOrWhiteSpace(rcEl.GetString()) &&
                    refundEl.TryGetProperty("amount", out var raEl) &&
                    raEl.TryGetInt64(out var refundAmt) &&
                    refundAmt > 0)
                {
                    var cid = rcEl.GetString()!;
                    topLevelRefundsByCharge[cid] = topLevelRefundsByCharge.GetValueOrDefault(cid) + refundAmt;
                }
            }
        }

        if (payment.TryGetProperty("charges", out var charges) &&
            charges.ValueKind == JsonValueKind.Array)
        {
            foreach (var chargeEl in charges.EnumerateArray())
            {
                if (chargeEl.ValueKind != JsonValueKind.Object ||
                    !chargeEl.TryGetProperty("chargeId", out var cidEl))
                {
                    continue;
                }

                var chargeId = cidEl.GetString();
                if (string.IsNullOrWhiteSpace(chargeId))
                {
                    continue;
                }

                if (!chargeEl.TryGetProperty("amount", out var amtEl) || !amtEl.TryGetInt64(out var chargeAmount))
                {
                    // Legacy/minimal payload without amount metadata: treat as unbounded capacity.
                    results.Add(new NetsEasyChargeInfo(chargeId, long.MaxValue));
                    continue;
                }

                long refundedMinor = 0;
                if (chargeEl.TryGetProperty("refunds", out var chargeRefunds) &&
                    chargeRefunds.ValueKind == JsonValueKind.Array)
                {
                    foreach (var refundEl in chargeRefunds.EnumerateArray())
                    {
                        if (refundEl.ValueKind != JsonValueKind.Object || IsFailedOrCancelledRefund(refundEl))
                        {
                            continue;
                        }

                        if (refundEl.TryGetProperty("amount", out var raEl) &&
                            raEl.TryGetInt64(out var refundAmt) &&
                            refundAmt > 0)
                        {
                            refundedMinor += refundAmt;
                        }
                    }
                }
                else if (topLevelRefundsByCharge.TryGetValue(chargeId, out var topLevelRefunded))
                {
                    refundedMinor = topLevelRefunded;
                }

                var remaining = Math.Max(0L, chargeAmount - refundedMinor);
                results.Add(new NetsEasyChargeInfo(chargeId, remaining));
            }
        }

        return results;
    }

    private static bool IsFailedOrCancelledRefund(JsonElement refundEl)
    {
        if (!refundEl.TryGetProperty("state", out var stateEl) || stateEl.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var state = stateEl.GetString();
        return string.Equals(state, "Failed", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(state, "Cancelled", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(state, "Canceled", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HttpResponseMessage> SendAsync(
        NetsEasyConfig config,
        HttpMethod method,
        string relativePath,
        object? payload,
        string? idempotencyKey,
        CancellationToken ct)
    {
        var client = httpClientFactory?.CreateClient(HttpClientName) ?? FallbackHttpClient.Value;
        using var request = new HttpRequestMessage(method, new Uri(new Uri(config.BaseUrl), relativePath));
        request.Headers.TryAddWithoutValidation("Authorization", config.SecretKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        }

        if (payload != null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request, ct);
    }

    private static bool TryGetInt64Flexible(JsonElement element, out long value)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.String &&
            long.TryParse(element.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static Guid? TryExtractGuid(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var el) &&
            el.ValueKind == JsonValueKind.String &&
            Guid.TryParse(el.GetString()?.Trim(), out var parsed))
        {
            return parsed;
        }

        return null;
    }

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

    private sealed record NetsEasyConfig(
        string SecretKey,
        string WebhookSecret,
        string? TermsUrl,
        bool AutoCharge,
        string BaseUrl);

    private sealed record NetsEasyPaymentSummary(
        bool Success,
        string? Currency,
        string? OrderReference,
        string? MyReference,
        long ReservedAmount,
        long ChargedAmount,
        long CancelledAmount,
        string? ErrorMessage,
        HttpStatusCode? StatusCode = null);
}
