using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Microsoft.Extensions.Logging;
using Stripe;
using Stripe.Tax;

namespace Merchello.Core.Tax.Providers.BuiltIn;

/// <summary>
/// Tax provider that uses the Stripe Tax API for real-time tax calculation
/// and optional Tax Transaction recording/reversal.
/// </summary>
public class StripeTaxProvider(
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null,
    ILogger<StripeTaxProvider>? logger = null,
    TimeProvider? timeProvider = null) : TaxProviderBase, ITaxTransactionLifecycleProvider, IDisposable
{
    private const string HttpClientName = "StripeTax";
    private const string DefaultTaxCodeValue = "txcd_99999999";
    private const string DefaultShippingTaxCodeValue = "txcd_92010001";
    private const string NonTaxableTaxCodeValue = "txcd_00000000";
    private const string ExclusiveTaxBehaviorValue = "exclusive";
    private const string InclusiveTaxBehaviorValue = "inclusive";
    private const string ShippingOnlyPlaceholderReference = "__shipping_only__";
    private const int MaxReferenceLength = 500;
    private const int MaxIdempotencyKeyLength = 255;
    private const double MaxTaxDateWindowDays = 30d; // Stripe Tax allows +/- 31 days; 30 days gives safe clock-skew margin.
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Stripe backwards-compatible zero-decimal currencies that must be passed as whole units * 100 (ending in 00).
    /// </summary>
    private static readonly HashSet<string> StripeTwoDecimalWholeUnitCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "UGX",
        "ISK"
    };

    private static readonly Dictionary<string, Regex> EuVatRegexByPrefix = new(StringComparer.Ordinal)
    {
        ["AT"] = CreateTaxIdRegex(@"^ATU\d{8}$"),
        ["BE"] = CreateTaxIdRegex(@"^BE[01]\d{9}$"),
        ["BG"] = CreateTaxIdRegex(@"^BG\d{9,10}$"),
        ["CY"] = CreateTaxIdRegex(@"^CY\d{8}[A-Z]$"),
        ["CZ"] = CreateTaxIdRegex(@"^CZ\d{8,10}$"),
        ["DE"] = CreateTaxIdRegex(@"^DE\d{9}$"),
        ["DK"] = CreateTaxIdRegex(@"^DK\d{8}$"),
        ["EE"] = CreateTaxIdRegex(@"^EE\d{9}$"),
        ["EL"] = CreateTaxIdRegex(@"^EL\d{9}$"),
        ["ES"] = CreateTaxIdRegex(@"^ES(?:[A-Z]\d{7}[A-Z0-9]|\d{8}[A-Z])$"),
        ["EU"] = CreateTaxIdRegex(@"^EU\d{9}$"),
        ["FI"] = CreateTaxIdRegex(@"^FI\d{8}$"),
        ["FR"] = CreateTaxIdRegex(@"^FR[A-HJ-NP-Z0-9]{2}\d{9}$"),
        ["HR"] = CreateTaxIdRegex(@"^HR\d{11}$"),
        ["HU"] = CreateTaxIdRegex(@"^HU\d{8}$"),
        ["IE"] = CreateTaxIdRegex(@"^IE(?:\d{7}[A-Z]{1,2}|\d[A-Z+*]\d{5}[A-Z])$"),
        ["IT"] = CreateTaxIdRegex(@"^IT\d{11}$"),
        ["LT"] = CreateTaxIdRegex(@"^LT(?:\d{9}|\d{12})$"),
        ["LU"] = CreateTaxIdRegex(@"^LU\d{8}$"),
        ["LV"] = CreateTaxIdRegex(@"^LV\d{11}$"),
        ["MT"] = CreateTaxIdRegex(@"^MT\d{8}$"),
        ["NL"] = CreateTaxIdRegex(@"^NL\d{9}B\d{2}$"),
        ["PL"] = CreateTaxIdRegex(@"^PL\d{10}$"),
        ["PT"] = CreateTaxIdRegex(@"^PT\d{9}$"),
        ["RO"] = CreateTaxIdRegex(@"^RO\d{2,10}$"),
        ["SE"] = CreateTaxIdRegex(@"^SE\d{12}$"),
        ["SI"] = CreateTaxIdRegex(@"^SI\d{8}$"),
        ["SK"] = CreateTaxIdRegex(@"^SK\d{10}$"),
        ["XI"] = CreateTaxIdRegex(@"^XI(?:\d{9}|\d{12}|GD\d{3}|HA\d{3})$")
    };

    private static readonly Regex ChVatRegex = new(
        @"^CHE[-\s]?(\d{3})[.\s]?(\d{3})[.\s]?(\d{3})\s*(MWST|TVA|IVA)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        RegexTimeout);

    private static readonly Regex NoVatRegex = CreateTaxIdRegex(@"^(?:NO)?(\d{9})MVA$");
    private static readonly Regex GbVatRegex = CreateTaxIdRegex(@"^GB(?:\d{9}|\d{12}|GD\d{3}|HA\d{3})$");
    private static readonly Regex AuAbnRegex = CreateTaxIdRegex(@"^AU(\d{11})$");
    private static readonly Regex NzGstRegex = CreateTaxIdRegex(@"^NZ(\d{8,9})$");
    private static readonly Regex CaBnRegex = CreateTaxIdRegex(@"^CA(\d{9})(?:[A-Z]{2}\d{4})?$");
    private static readonly Regex SgGstRegex = CreateTaxIdRegex(@"^SG(M\d{8}[A-Z]|\d{8,9}[A-Z]|[ST]\d{2}[A-Z]{2}\d{4}[A-Z])$");
    private static readonly Regex JpCnRegex = CreateTaxIdRegex(@"^JP(\d{13})$");
    private static readonly Regex ZaVatRegex = CreateTaxIdRegex(@"^ZA(4\d{9})$");

    private readonly ICurrencyService _currencyService = currencyService ?? throw new ArgumentNullException(nameof(currencyService));
    private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;
    private readonly ILogger<StripeTaxProvider>? _logger = logger;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Lock _httpClientLock = new();

    private HttpClient? _fallbackHttpClient;
    private volatile StripeTaxConfig? _config;
    private volatile string? _configurationError;
    private int _disposed;

    /// <inheritdoc />
    public override TaxProviderMetadata Metadata => new(
        Alias: "stripe-tax",
        DisplayName: "Stripe Tax",
        Icon: "icon-cloud",
        Description: "Automatic real-time sales tax, VAT, and GST calculation via the Stripe Tax API",
        SupportsRealTimeCalculation: true,
        RequiresApiCredentials: true,
        SetupInstructions: """
            ## Stripe Tax Setup Instructions

            1. Enable **Stripe Tax** in your Stripe Dashboard under **Settings → Tax** and configure your **Head Office** address and active tax registrations.
            2. Go to **Developers → API keys** and copy your **Secret key** (`sk_test_...` for testing or `sk_live_...` for production) or a **Restricted key** (`rk_...`) with Tax permissions.
            3. Optionally map Merchello **Tax Groups** to Stripe Tax product codes (for example `txcd_99999999` for general tangible goods, `txcd_10000000` for electronically supplied services, or `txcd_92010001` for shipping).
            4. Enable **Record Tax Transactions** if you want Merchello to record finalized transactions (`create_from_calculation`) when invoices are paid and reverse them on refunds. Leave disabled if Stripe Checkout or Stripe Billing automatic tax is already recording transactions on your behalf.
            5. Click **Test Provider** to verify your API key, confirm your Stripe Tax status is `active`, and check active tax registrations.
            """,
        IconSvg: ProviderBrandLogoCatalog.Stripe
    )
    {
        SupportsMixedTaxInclusion = true
    };

    /// <inheritdoc />
    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new ProviderConfigurationField
            {
                Key = "apiKey",
                Label = "Secret API Key",
                Description = "Your Stripe Secret API Key (sk_test_... / sk_live_...) or Restricted Key (rk_...)",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = true,
                IsSensitive = true,
                Placeholder = "sk_test_..."
            },
            new ProviderConfigurationField
            {
                Key = "taxGroupMappings",
                Label = "Tax Group Mappings",
                Description = "Map your tax groups to Stripe Tax product codes. See docs.stripe.com/tax/tax-codes",
                FieldType = ConfigurationFieldType.TaxGroupMapping,
                IsRequired = false,
                Placeholder = DefaultTaxCodeValue
            },
            new ProviderConfigurationField
            {
                Key = "defaultTaxCode",
                Label = "Default Tax Code",
                Description = "Default Stripe Tax product code when no tax group mapping matches (default: txcd_99999999)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = DefaultTaxCodeValue,
                Placeholder = DefaultTaxCodeValue
            },
            new ProviderConfigurationField
            {
                Key = "shippingTaxCode",
                Label = "Shipping Tax Code",
                Description = "Stripe Tax code for shipping charges (default: txcd_92010001)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = DefaultShippingTaxCodeValue,
                Placeholder = DefaultShippingTaxCodeValue
            },
            new ProviderConfigurationField
            {
                Key = "recordTransactions",
                Label = "Record Tax Transactions",
                Description = "Automatically record Stripe Tax transactions when invoices are paid and create reversals on refunds (enable only if not using Stripe Checkout/Billing automatic tax)",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
            },
            new ProviderConfigurationField
            {
                Key = "enableLogging",
                Label = "Enable API Logging",
                Description = "Log Stripe Tax API calls for debugging (not recommended for production)",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
            }
        ]);
    }

    /// <inheritdoc />
    public override async ValueTask ConfigureAsync(
        TaxProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        if (configuration == null)
        {
            _configurationError = null;
            _config = null;
            return;
        }

        var apiKey = NullIfWhiteSpace(configuration.GetValue("apiKey"));
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _configurationError = "Stripe Tax API key is required. Please enter your Stripe Secret API Key.";
            _config = null;
            _logger?.LogWarning("Stripe Tax provider configuration is incomplete and will remain inactive until a valid API key is saved.");
            return;
        }

        if (apiKey.StartsWith("pk_", StringComparison.OrdinalIgnoreCase))
        {
            _configurationError = "Stripe Tax requires a Secret API Key (sk_test_... / sk_live_...) or Restricted Key (rk_...), not a publishable key.";
            _config = null;
            _logger?.LogWarning("Stripe Tax provider configuration rejected a publishable API key.");
            return;
        }

        var defaultTaxCode = NullIfWhiteSpace(configuration.GetValue("defaultTaxCode")) ?? DefaultTaxCodeValue;
        var shippingTaxCode = NullIfWhiteSpace(configuration.GetValue("shippingTaxCode")) ?? DefaultShippingTaxCodeValue;
        var recordTransactions = bool.TryParse(configuration.GetValue("recordTransactions"), out var parsedRecord) && parsedRecord;
        var enableLogging = bool.TryParse(configuration.GetValue("enableLogging"), out var parsedLogging) && parsedLogging;
        var taxGroupMappings = ParseTaxGroupMappings(configuration.GetValue("taxGroupMappings"));

        _configurationError = null;
        _config = new StripeTaxConfig(
            ApiKey: apiKey,
            DefaultTaxCode: defaultTaxCode,
            ShippingTaxCode: shippingTaxCode,
            RecordTransactions: recordTransactions,
            EnableLogging: enableLogging,
            TaxGroupMappings: taxGroupMappings);
    }

    /// <inheritdoc />
    public override async Task<TaxProviderValidationResult> ValidateConfigurationAsync(
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config == null)
        {
            return TaxProviderValidationResult.Invalid(
                _configurationError ?? "Stripe Tax is not configured. Please enter your Stripe Secret API Key.");
        }

        try
        {
            var stripeClient = CreateStripeClient(config);
            var settingsService = new SettingsService(stripeClient);
            var settings = await settingsService.GetAsync(cancellationToken: cancellationToken);

            if (string.Equals(settings.Status, "active", StringComparison.OrdinalIgnoreCase))
            {
                var mode = IsTestModeKey(config.ApiKey) ? "Test" : "Live";
                var details = new Dictionary<string, string>
                {
                    ["Status"] = settings.Status ?? "active",
                    ["HeadOfficeCountry"] = settings.HeadOffice?.Address?.Country ?? "Not set",
                    ["Mode"] = mode,
                    ["RecordTransactions"] = config.RecordTransactions ? "Enabled" : "Disabled"
                };

                await EnrichWithActiveRegistrationsAsync(stripeClient, details, cancellationToken);
                return TaxProviderValidationResult.Valid(details);
            }

            if (string.Equals(settings.Status, "pending", StringComparison.OrdinalIgnoreCase))
            {
                var missingFields = settings.StatusDetails?.Pending?.MissingFields;
                var missingSuffix = missingFields is { Count: > 0 }
                    ? $" Missing fields: {string.Join(", ", missingFields)}."
                    : string.Empty;

                return TaxProviderValidationResult.Invalid(
                    $"Stripe Tax setup is pending. Please complete your Stripe Tax settings (including head office address) in the Stripe Dashboard before activating.{missingSuffix}");
            }

            return TaxProviderValidationResult.Invalid(
                $"Stripe Tax settings returned unexpected status '{settings.Status ?? "unknown"}'. Please check your Stripe Tax configuration in the Stripe Dashboard.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (StripeException ex)
        {
            var errorMessage = ex.StripeError?.Message ?? ex.Message;
            return TaxProviderValidationResult.Invalid($"Stripe API error: {errorMessage}");
        }
        catch (Exception ex)
        {
            return TaxProviderValidationResult.Invalid($"Connection failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public override Task<TaxCalculationResult> CalculateOrderTaxAsync(
        TaxCalculationRequest request,
        CancellationToken cancellationToken = default) =>
        CalculateOrderTaxAsync(request, idempotencyPrefix: null, cancellationToken);

    private async Task<TaxCalculationResult> CalculateOrderTaxAsync(
        TaxCalculationRequest request,
        string? idempotencyPrefix,
        CancellationToken cancellationToken)
    {
        // With a certificate the estimate asks too: it must fail when the sale would, before the shopper is charged
        if (request.IsTaxExempt && string.IsNullOrWhiteSpace(request.TaxExemptionNumber))
        {
            return TaxCalculationResult.ZeroTax(request.LineItems);
        }

        var config = _config;
        if (config == null)
        {
            return TaxCalculationResult.Failed(
                _configurationError ?? "Stripe Tax is not configured. Please enter your Stripe Secret API Key.");
        }

        if (string.IsNullOrWhiteSpace(request.ShippingAddress?.CountryCode))
        {
            return TaxCalculationResult.Failed("Shipping address country code is required for Stripe Tax calculation.");
        }

        if (request.LineItems.Count == 0 && request.ShippingAmount <= 0m)
        {
            return TaxCalculationResult.ZeroTax([]);
        }

        var currencyCode = NormalizeCurrencyCode(request.CurrencyCode);
        var destinationCountry = request.ShippingAddress.CountryCode.Trim().ToUpperInvariant();
        var stripeLineItems = new List<CalculationLineItemOptions>();

        for (var i = 0; i < request.LineItems.Count; i++)
        {
            var item = request.LineItems[i];
            if (item.Quantity <= 0)
            {
                continue;
            }

            var lineAmountMinorUnits = ConvertToStripeAmount(item.Amount * item.Quantity, currencyCode);
            if (lineAmountMinorUnits <= 0)
            {
                continue;
            }

            var explicitTaxCode = NullIfWhiteSpace(item.TaxCode);
            var taxCode = item.IsTaxable
                ? ResolveMappedTaxCode(config, item.TaxGroupId) ?? explicitTaxCode ?? config.DefaultTaxCode
                : NonTaxableTaxCodeValue;

            var lineTaxBehavior = item.PricesIncludeTax ?? request.PricesIncludeTax ? InclusiveTaxBehaviorValue : ExclusiveTaxBehaviorValue;
            stripeLineItems.Add(new CalculationLineItemOptions
            {
                Amount = lineAmountMinorUnits,
                Quantity = item.Quantity,
                Reference = i.ToString(CultureInfo.InvariantCulture),
                TaxBehavior = lineTaxBehavior,
                TaxCode = taxCode
            });
        }

        CalculationShippingCostOptions? shippingCost = null;
        if (request.ShippingAmount > 0m)
        {
            var shippingMinorUnits = ConvertToStripeAmount(request.ShippingAmount, currencyCode);
            if (shippingMinorUnits > 0)
            {
                shippingCost = new CalculationShippingCostOptions
                {
                    Amount = shippingMinorUnits,
                    TaxBehavior = request.ShippingPricesIncludeTax ? InclusiveTaxBehaviorValue : ExclusiveTaxBehaviorValue,
                    TaxCode = config.ShippingTaxCode
                };
            }
        }

        if (stripeLineItems.Count == 0 && shippingCost == null)
        {
            return TaxCalculationResult.ZeroTax(request.LineItems);
        }

        if (stripeLineItems.Count == 0)
        {
            // Stripe Tax requires at least one line item even for shipping-only tax calculations.
            stripeLineItems.Add(new CalculationLineItemOptions
            {
                Amount = 0L,
                Quantity = 1L,
                Reference = ShippingOnlyPlaceholderReference,
                TaxBehavior = ExclusiveTaxBehaviorValue,
                TaxCode = NonTaxableTaxCodeValue
            });
        }

        var customerDetails = new CalculationCustomerDetailsOptions
        {
            Address = MapAddress(request.ShippingAddress),
            AddressSource = "shipping",
            TaxabilityOverride = request.IsTaxExempt ? "customer_exempt" : "none"
        };

        var resolvedTaxId = TryResolveStripeTaxId(request.TaxExemptionNumber, destinationCountry);
        if (resolvedTaxId != null)
        {
            customerDetails.TaxIds = [resolvedTaxId];
        }

        CalculationShipFromDetailsOptions? shipFromDetails = null;
        if (CanSendShipFromAddress(request.OriginAddress))
        {
            shipFromDetails = new CalculationShipFromDetailsOptions
            {
                Address = MapAddress(request.OriginAddress!)
            };
        }

        var taxDate = ResolveSafeStripeTaxDate(request.TransactionDate);

        var options = new CalculationCreateOptions
        {
            Currency = currencyCode.ToLowerInvariant(),
            CustomerDetails = customerDetails,
            ShipFromDetails = shipFromDetails,
            LineItems = stripeLineItems,
            ShippingCost = shippingCost,
            TaxDate = taxDate,
            Expand = ["line_items"]
        };

        try
        {
            if (config.EnableLogging)
            {
                _logger?.LogDebug(
                    "Sending Stripe Tax calculation for {LineCount} line(s) in {CurrencyCode} to {CountryCode} (HasShipFrom={HasShipFrom}, HasTaxId={HasTaxId}).",
                    stripeLineItems.Count,
                    currencyCode,
                    destinationCountry,
                    shipFromDetails != null,
                    resolvedTaxId != null);
            }

            var stripeClient = CreateStripeClient(config);
            var calculationService = new CalculationService(stripeClient);
            var calculation = await calculationService.CreateAsync(
                options,
                idempotencyPrefix == null
                    ? null
                    : new RequestOptions { IdempotencyKey = FormatIdempotencyKey($"{idempotencyPrefix}-{HashCalculation(options)}") },
                cancellationToken);

            var allStripeLineItems = new List<CalculationLineItem>();
            if (calculation.LineItems?.Data != null)
            {
                allStripeLineItems.AddRange(calculation.LineItems.Data);
            }

            if (calculation.LineItems?.HasMore == true && !string.IsNullOrWhiteSpace(calculation.Id))
            {
                var lineItemService = new CalculationLineItemService(stripeClient);
                var hasMore = true;
                var startingAfter = allStripeLineItems.LastOrDefault()?.Id;
                while (hasMore && !string.IsNullOrWhiteSpace(startingAfter))
                {
                    var page = await lineItemService.ListAsync(
                        calculation.Id,
                        new CalculationLineItemListOptions
                        {
                            StartingAfter = startingAfter,
                            Limit = 100
                        },
                        cancellationToken: cancellationToken);

                    if (page?.Data is not { Count: > 0 })
                    {
                        break;
                    }

                    allStripeLineItems.AddRange(page.Data);
                    hasMore = page.HasMore;
                    var nextStartingAfter = page.Data[^1].Id;
                    if (string.Equals(nextStartingAfter, startingAfter, StringComparison.Ordinal))
                    {
                        break;
                    }

                    startingAfter = nextStartingAfter;
                }
            }

            if (config.EnableLogging)
            {
                _logger?.LogDebug(
                    "Stripe Tax calculation {CalculationId} completed with exclusiveTax={ExclusiveTax}, inclusiveTax={InclusiveTax}, lineItems={LineItemCount}.",
                    calculation.Id,
                    calculation.TaxAmountExclusive,
                    calculation.TaxAmountInclusive,
                    allStripeLineItems.Count);
            }

            return MapCalculationResult(request, calculation, allStripeLineItems, currencyCode, config.EnableLogging);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (StripeException ex)
        {
            var errorMessage = ex.StripeError?.Message ?? ex.Message;
            var errorCode = ex.StripeError?.Code;
            _logger?.LogWarning(
                ex,
                "Stripe Tax calculation failed with Stripe error ({ErrorCode}): {ErrorMessage}",
                errorCode ?? "unknown",
                errorMessage);

            return TaxCalculationResult.Failed(
                string.IsNullOrWhiteSpace(errorCode)
                    ? $"Stripe Tax error: {errorMessage}"
                    : $"Stripe Tax error ({errorCode}): {errorMessage}");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Stripe Tax calculation failed: {ErrorMessage}", ex.Message);
            return TaxCalculationResult.Failed($"Stripe Tax calculation failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<TaxTransactionLifecycleResult> CommitTransactionAsync(
        TaxTransactionCommitRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config == null || !config.RecordTransactions)
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        var calculationId = NullIfWhiteSpace(request.TransactionId);
        decimal? providerTax = null;
        if (calculationId == null && request.IsTaxCollectedWithoutProvider)
        {
            // Stripe Tax records only its own calculations. With the tax in the amounts, the total is what the customer paid.
            // The same calculation comes back for a repeat, so the sale is not recorded twice.
            var calculated = await CalculateOrderTaxAsync(
                CollectedSale.From(request).ToCalculationRequest(request, includesTax: true),
                $"merchello-tax-calc-{request.InvoiceId:N}",
                cancellationToken);
            if (!calculated.Success)
            {
                // Nothing is recorded before the next step
                return TaxTransactionLifecycleResult.Refused(calculated.ErrorMessage ?? "Stripe Tax could not calculate the sale.");
            }

            calculationId = NullIfWhiteSpace(calculated.TransactionId);
            providerTax = calculated.TotalTax;
        }

        if (string.IsNullOrWhiteSpace(calculationId) ||
            !calculationId.StartsWith("taxcalc_", StringComparison.OrdinalIgnoreCase))
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        var baseReference = NullIfWhiteSpace(request.InvoiceNumber) ?? request.InvoiceId.ToString("N");
        var amendmentSeq = request.ExtendedData != null &&
                           request.ExtendedData.TryGetValue(TaxLifecycleExtendedDataKeys.AmendmentSequence, out var rawSeq) &&
                           int.TryParse(rawSeq, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSeq) &&
                           parsedSeq > 0
            ? parsedSeq
            : 0;
        var reference = Truncate(amendmentSeq > 0 ? $"{baseReference}-rev-{amendmentSeq}" : baseReference, MaxReferenceLength)!;
        var requestOptions = new RequestOptions
        {
            IdempotencyKey = FormatIdempotencyKey($"merchello-tax-commit-{request.InvoiceId:N}-{calculationId}")
        };

        try
        {
            var stripeClient = CreateStripeClient(config);
            var transactionService = new TransactionService(stripeClient);
            var transaction = await transactionService.CreateFromCalculationAsync(
                new TransactionCreateFromCalculationOptions
                {
                    Calculation = calculationId,
                    Reference = reference
                },
                requestOptions,
                cancellationToken: cancellationToken);

            return TaxTransactionLifecycleResult.Succeeded(transaction.Id, providerTax);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (StripeException ex)
        {
            var errorMessage = ex.StripeError?.Message ?? ex.Message;
            return ToLifecycleFailure(ex, $"Stripe Tax transaction recording failed: {errorMessage}");
        }
        catch (Exception ex)
        {
            return TaxTransactionLifecycleResult.Failed($"Stripe Tax transaction recording failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<TaxTransactionLifecycleResult> VoidTransactionAsync(
        TaxTransactionVoidRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config == null || !config.RecordTransactions)
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        var transactionId = NullIfWhiteSpace(request.TransactionId);
        // Only recorded Stripe Tax transactions (tax_*) require reversal; calculations (taxcalc_*) expire naturally.
        if (string.IsNullOrWhiteSpace(transactionId) ||
            !transactionId.StartsWith("tax_", StringComparison.OrdinalIgnoreCase))
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        var referenceSuffix = NullIfWhiteSpace(request.ReferenceSuffix);
        var reference = Truncate(
            referenceSuffix != null ? $"{request.InvoiceNumber}-void-{referenceSuffix}" : $"{request.InvoiceNumber}-void",
            MaxReferenceLength)!;
        var requestOptions = new RequestOptions
        {
            IdempotencyKey = FormatIdempotencyKey($"merchello-tax-void-{request.InvoiceId:N}-{transactionId}")
        };

        try
        {
            var stripeClient = CreateStripeClient(config);
            var transactionService = new TransactionService(stripeClient);
            var reversal = await transactionService.CreateReversalAsync(
                new TransactionCreateReversalOptions
                {
                    Mode = "full",
                    OriginalTransaction = transactionId,
                    Reference = reference
                },
                requestOptions,
                cancellationToken: cancellationToken);

            return TaxTransactionLifecycleResult.Succeeded(reversal.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (StripeException ex)
        {
            var errorMessage = ex.StripeError?.Message ?? ex.Message;
            return ToLifecycleFailure(ex, $"Stripe Tax transaction void/reversal failed: {errorMessage}");
        }
        catch (Exception ex)
        {
            return TaxTransactionLifecycleResult.Failed($"Stripe Tax transaction void/reversal failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<TaxTransactionLifecycleResult> RefundTransactionAsync(
        TaxTransactionRefundRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config == null || !config.RecordTransactions)
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        var transactionId = NullIfWhiteSpace(request.OriginalTransactionId);
        if (string.IsNullOrWhiteSpace(transactionId) ||
            !transactionId.StartsWith("tax_", StringComparison.OrdinalIgnoreCase) ||
            request.RefundAmount <= 0m)
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        var currencyCode = NormalizeCurrencyCode(request.CurrencyCode);
        var effectiveCap = request.ProviderCoveredTotal is > 0m
            ? request.ProviderCoveredTotal.Value
            : request.OriginalInvoiceTotal;
        var isFull = request.IsFullRefund ||
                     (!request.HasPriorRefunds && effectiveCap > 0m && request.RefundAmount >= effectiveCap);

        var options = new TransactionCreateReversalOptions
        {
            Mode = isFull ? "full" : "partial",
            OriginalTransaction = transactionId,
            Reference = Truncate(request.RefundReference, MaxReferenceLength)!
        };

        if (!isFull)
        {
            var cappedRefundAmount = effectiveCap > 0m
                ? Math.Min(request.RefundAmount, effectiveCap)
                : request.RefundAmount;
            var minorUnits = ConvertToStripeAmount(cappedRefundAmount, currencyCode);
            if (minorUnits <= 0)
            {
                return TaxTransactionLifecycleResult.NotApplicable();
            }

            // Stripe Tax partial reversals require a negative tax-inclusive flat_amount in smallest currency units.
            options.FlatAmount = -minorUnits;
        }

        var requestOptions = new RequestOptions
        {
            IdempotencyKey = FormatIdempotencyKey($"merchello-tax-refund-{request.InvoiceId:N}-{request.RefundReference}")
        };

        try
        {
            var stripeClient = CreateStripeClient(config);
            var transactionService = new TransactionService(stripeClient);
            var reversal = await transactionService.CreateReversalAsync(
                options,
                requestOptions,
                cancellationToken: cancellationToken);

            return TaxTransactionLifecycleResult.Succeeded(reversal.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (StripeException ex)
        {
            var errorMessage = ex.StripeError?.Message ?? ex.Message;
            return ToLifecycleFailure(ex, $"Stripe Tax reversal failed: {errorMessage}");
        }
        catch (Exception ex)
        {
            return TaxTransactionLifecycleResult.Failed($"Stripe Tax reversal failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Stripe refuses a request with a 4xx status. An idempotency error tells that there was an earlier request, not what
    /// became of it.
    /// </summary>
    internal static TaxTransactionLifecycleResult ToLifecycleFailure(StripeException ex, string errorMessage) =>
        TaxProviderHttpStatus.IsRefusal(ex.HttpStatusCode) && ex.StripeError?.Type != "idempotency_error"
            ? TaxTransactionLifecycleResult.Refused(errorMessage)
            : TaxTransactionLifecycleResult.Failed(errorMessage);

    /// <summary>
    /// Converts a decimal amount to Stripe's smallest currency unit, honoring Stripe-specific
    /// currency rules (UGX/ISK whole units * 100, and 3-decimal currencies rounded to nearest 10 minor units).
    /// </summary>
    internal long ConvertToStripeAmount(decimal amount, string currency)
    {
        var normalized = NormalizeCurrencyCode(currency);
        if (StripeTwoDecimalWholeUnitCurrencies.Contains(normalized))
        {
            var wholeUnits = Math.Round(amount, 0, MidpointRounding.AwayFromZero);
            return decimal.ToInt64(wholeUnits * 100m);
        }

        var minorUnits = _currencyService.ToMinorUnits(amount, normalized);
        if (_currencyService.GetDecimalPlaces(normalized) == 3)
        {
            // Stripe requires three-decimal currencies (BHD, JOD, KWD, OMR, TND) to end in 0.
            return decimal.ToInt64(Math.Round(minorUnits / 10m, 0, MidpointRounding.AwayFromZero) * 10m);
        }

        return minorUnits;
    }

    /// <summary>
    /// Converts Stripe's smallest currency unit back to decimal.
    /// </summary>
    internal decimal ConvertFromStripeAmount(long amount, string? currency)
    {
        var normalized = NormalizeCurrencyCode(currency);
        if (StripeTwoDecimalWholeUnitCurrencies.Contains(normalized))
        {
            return amount / 100m;
        }

        return _currencyService.FromMinorUnits(amount, normalized);
    }

    /// <summary>
    /// Resolves a recognized international B2B tax/VAT identifier into a Stripe Tax <c>customer_details.tax_ids</c> entry.
    /// Enforces Stripe's official structural validation per tax ID type and suppresses foreign-prefix collisions
    /// on US destinations (such as US state resale permits starting with DE, MT, CA, or NO).
    /// </summary>
    internal static CalculationCustomerDetailsTaxIdOptions? TryResolveStripeTaxId(
        string? rawTaxId,
        string? destinationCountry)
    {
        var trimmed = NullIfWhiteSpace(rawTaxId);
        if (trimmed == null)
        {
            return null;
        }

        var normalizedDestination = NullIfWhiteSpace(destinationCountry)?.ToUpperInvariant();

        // US sales tax exemptions rely on taxability_override = "customer_exempt", not foreign VAT/GST IDs.
        // Returning null avoids US state permit prefixes (DE-, MT-, CA-, NO-) colliding with foreign country codes.
        if (string.Equals(normalizedDestination, "US", StringComparison.Ordinal))
        {
            return null;
        }

        var chMatch = ChVatRegex.Match(trimmed);
        if (chMatch.Success)
        {
            return new CalculationCustomerDetailsTaxIdOptions
            {
                Type = "ch_vat",
                Value = $"CHE-{chMatch.Groups[1].Value}.{chMatch.Groups[2].Value}.{chMatch.Groups[3].Value} {chMatch.Groups[4].Value.ToUpperInvariant()}"
            };
        }

        var compact = trimmed.Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(".", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();

        var noMatch = NoVatRegex.Match(compact);
        if (noMatch.Success)
        {
            return new CalculationCustomerDetailsTaxIdOptions
            {
                Type = "no_vat",
                Value = $"{noMatch.Groups[1].Value}MVA"
            };
        }

        if (compact.Length >= 4 && char.IsLetter(compact[0]) && char.IsLetter(compact[1]))
        {
            // Normalize Greek EU VAT prefix GR -> EL per EU VIES and Stripe eu_vat requirements.
            var euCandidate = compact.StartsWith("GR", StringComparison.Ordinal) &&
                              compact.Length == 11 &&
                              compact[2..].All(char.IsDigit)
                ? $"EL{compact[2..]}"
                : compact;

            var euPrefix = euCandidate[..2];
            if (EuVatRegexByPrefix.TryGetValue(euPrefix, out var euRegex) && euRegex.IsMatch(euCandidate))
            {
                return new CalculationCustomerDetailsTaxIdOptions
                {
                    Type = "eu_vat",
                    Value = euCandidate
                };
            }

            if (GbVatRegex.IsMatch(compact))
            {
                return new CalculationCustomerDetailsTaxIdOptions
                {
                    Type = "gb_vat",
                    Value = compact
                };
            }

            var auMatch = AuAbnRegex.Match(compact);
            if (auMatch.Success)
            {
                return new CalculationCustomerDetailsTaxIdOptions
                {
                    Type = "au_abn",
                    Value = auMatch.Groups[1].Value
                };
            }

            var nzMatch = NzGstRegex.Match(compact);
            if (nzMatch.Success)
            {
                return new CalculationCustomerDetailsTaxIdOptions
                {
                    Type = "nz_gst",
                    Value = nzMatch.Groups[1].Value
                };
            }

            var caMatch = CaBnRegex.Match(compact);
            if (caMatch.Success)
            {
                return new CalculationCustomerDetailsTaxIdOptions
                {
                    Type = "ca_bn",
                    Value = caMatch.Groups[1].Value
                };
            }

            var sgMatch = SgGstRegex.Match(compact);
            if (sgMatch.Success)
            {
                return new CalculationCustomerDetailsTaxIdOptions
                {
                    Type = "sg_gst",
                    Value = sgMatch.Groups[1].Value
                };
            }

            var jpMatch = JpCnRegex.Match(compact);
            if (jpMatch.Success)
            {
                return new CalculationCustomerDetailsTaxIdOptions
                {
                    Type = "jp_cn",
                    Value = jpMatch.Groups[1].Value
                };
            }

            var zaMatch = ZaVatRegex.Match(compact);
            if (zaMatch.Success)
            {
                return new CalculationCustomerDetailsTaxIdOptions
                {
                    Type = "za_vat",
                    Value = zaMatch.Groups[1].Value
                };
            }
        }

        // Bare 11-digit Australian ABN when shipping to Australia.
        if (string.Equals(normalizedDestination, "AU", StringComparison.Ordinal) &&
            compact.Length == 11 &&
            compact.All(char.IsDigit))
        {
            return new CalculationCustomerDetailsTaxIdOptions
            {
                Type = "au_abn",
                Value = compact
            };
        }

        return null;
    }

    private static Regex CreateTaxIdRegex(string pattern)
        => new(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    /// <summary>
    /// Stripe repeats its answer to a key, also a refusal, so a corrected address or amount needs another key.
    /// </summary>
    private static string HashCalculation(CalculationCreateOptions options)
    {
        var address = options.CustomerDetails.Address;
        var text = string.Join(
            '|',
            [
                options.Currency, address.Line1, address.Line2, address.City, address.State, address.PostalCode, address.Country,
                options.CustomerDetails.TaxabilityOverride, options.CustomerDetails.TaxIds?.FirstOrDefault()?.Value,
                options.ShipFromDetails?.Address?.PostalCode, options.ShipFromDetails?.Address?.Country,
                options.TaxDate?.ToString("O", CultureInfo.InvariantCulture),
                FormattableString.Invariant($"{options.ShippingCost?.Amount}/{options.ShippingCost?.TaxCode}"),
                .. options.LineItems.Select(li => FormattableString.Invariant($"{li.Amount}/{li.Quantity}/{li.TaxCode}"))
            ]);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    private static string FormatIdempotencyKey(string rawKey)
    {
        var trimmed = rawKey.Trim();
        if (trimmed.Length <= MaxIdempotencyKeyLength)
        {
            return trimmed;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trimmed)))[..16];
        return $"{trimmed[..(MaxIdempotencyKeyLength - 17)]}-{hash}";
    }

    private DateTime? ResolveSafeStripeTaxDate(DateTime? transactionDate)
    {
        if (!transactionDate.HasValue)
        {
            return null;
        }

        var raw = transactionDate.Value;
        var utcDate = raw.Kind switch
        {
            DateTimeKind.Utc => raw,
            DateTimeKind.Local => raw.ToUniversalTime(),
            _ => DateTime.SpecifyKind(raw, DateTimeKind.Utc)
        };

        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        var deltaDays = Math.Abs((utcNow - utcDate).TotalDays);
        if (deltaDays > MaxTaxDateWindowDays)
        {
            _logger?.LogWarning(
                "Requested TransactionDate {TransactionDateUtc:O} is outside Stripe Tax's allowed +/-31-day tax_date window; omitting tax_date so Stripe evaluates current rates.",
                utcDate);
            return null;
        }

        return utcDate;
    }

    private static bool CanSendShipFromAddress(Locality.Models.Address? originAddress)
    {
        if (originAddress == null || string.IsNullOrWhiteSpace(originAddress.CountryCode))
        {
            return false;
        }

        var country = originAddress.CountryCode.Trim().ToUpperInvariant();
        // Stripe Tax requires postal_code on US ship_from_details addresses.
        if (country == "US" && string.IsNullOrWhiteSpace(originAddress.PostalCode))
        {
            return false;
        }

        return true;
    }

    private async Task EnrichWithActiveRegistrationsAsync(
        StripeClient stripeClient,
        Dictionary<string, string> details,
        CancellationToken cancellationToken)
    {
        try
        {
            var registrationService = new RegistrationService(stripeClient);
            var registrations = await registrationService.ListAsync(
                new RegistrationListOptions
                {
                    Status = "active",
                    Limit = 100
                },
                cancellationToken: cancellationToken);

            var data = registrations?.Data ?? [];
            details["ActiveRegistrations"] = data.Count.ToString(CultureInfo.InvariantCulture);

            if (data.Count > 0)
            {
                var countries = data
                    .Select(r => r.Country)
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (countries.Count > 0)
                {
                    details["RegisteredCountries"] = string.Join(", ", countries);
                }
            }
            else
            {
                details["Warning"] = "No active Stripe Tax registrations found. Stripe Tax will return 0 tax until at least one jurisdiction registration is active.";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (StripeException ex)
        {
            // Restricted API keys may have tax calculation permissions without tax_registrations:read.
            _logger?.LogDebug(ex, "Unable to list Stripe Tax registrations during validation (likely restricted key permissions).");
        }
    }

    private TaxCalculationResult MapCalculationResult(
        TaxCalculationRequest request,
        Calculation calculation,
        IReadOnlyList<CalculationLineItem> stripeLineItems,
        string requestedCurrency,
        bool enableLogging)
    {
        var responseCurrency = !string.IsNullOrWhiteSpace(calculation.Currency)
            ? NormalizeCurrencyCode(calculation.Currency)
            : requestedCurrency;

        var stripeLinesByReference = new Dictionary<string, CalculationLineItem>(StringComparer.Ordinal);
        foreach (var stripeLine in stripeLineItems)
        {
            if (!string.IsNullOrWhiteSpace(stripeLine.Reference))
            {
                stripeLinesByReference[stripeLine.Reference] = stripeLine;
            }
        }

        var fallbackJurisdiction = ResolveCalculationJurisdiction(calculation);
        var lineResults = new List<LineTaxResult>(request.LineItems.Count);

        for (var i = 0; i < request.LineItems.Count; i++)
        {
            var item = request.LineItems[i];
            var reference = i.ToString(CultureInfo.InvariantCulture);

            if (!stripeLinesByReference.TryGetValue(reference, out var stripeLine))
            {
                lineResults.Add(new LineTaxResult
                {
                    LineItemId = item.LineItemId,
                    Sku = item.Sku,
                    TaxRate = 0m,
                    TaxAmount = 0m,
                    IsTaxable = item.IsTaxable
                });
                continue;
            }

            var taxAmount = _currencyService.Round(
                ConvertFromStripeAmount(stripeLine.AmountTax, responseCurrency),
                responseCurrency);
            var taxRate = CalculateEffectiveLineTaxRate(stripeLine);
            var jurisdiction = ResolveLineJurisdiction(stripeLine) ?? fallbackJurisdiction;

            lineResults.Add(new LineTaxResult
            {
                LineItemId = item.LineItemId,
                Sku = item.Sku,
                TaxRate = taxRate,
                TaxAmount = taxAmount,
                IsTaxable = item.IsTaxable,
                TaxJurisdiction = jurisdiction
            });
        }

        var shippingTax = calculation.ShippingCost != null
            ? _currencyService.Round(
                ConvertFromStripeAmount(calculation.ShippingCost.AmountTax, responseCurrency),
                responseCurrency)
            : 0m;

        var hasInclusiveAmounts = request.PricesIncludeTax ||
                                  request.ShippingPricesIncludeTax ||
                                  request.LineItems.Any(li => li.PricesIncludeTax == true);
        var totalTaxMinorUnits = hasInclusiveAmounts
            ? calculation.TaxAmountExclusive + calculation.TaxAmountInclusive
            : calculation.TaxAmountExclusive;
        var totalTax = _currencyService.Round(
            ConvertFromStripeAmount(totalTaxMinorUnits, responseCurrency),
            responseCurrency);

        var lineAndShippingSum = lineResults.Sum(r => r.TaxAmount) + shippingTax;
        if (enableLogging && totalTax != lineAndShippingSum)
        {
            _logger?.LogDebug(
                "Stripe Tax calculation {CalculationId} totalTax ({AuthoritativeTotalTax}) differed from line+shipping sum ({LineSum}); reconciling to Stripe calculation total.",
                calculation.Id,
                totalTax,
                lineAndShippingSum);
        }

        return TaxCalculationResult.Successful(
            totalTax: totalTax,
            lineResults: lineResults,
            shippingTax: shippingTax,
            transactionId: calculation.Id,
            isEstimated: false);
    }

    private static decimal CalculateEffectiveLineTaxRate(CalculationLineItem stripeLine)
    {
        if (stripeLine.AmountTax <= 0)
        {
            return 0m;
        }

        if (stripeLine.TaxBreakdown is { Count: > 0 })
        {
            var rateSum = 0m;
            var hasPositiveTaxRate = false;

            foreach (var breakdown in stripeLine.TaxBreakdown)
            {
                if (breakdown.Amount <= 0)
                {
                    continue;
                }

                var percentageText = breakdown.TaxRateDetails?.PercentageDecimal;
                if (!string.IsNullOrWhiteSpace(percentageText) &&
                    decimal.TryParse(percentageText, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedRate))
                {
                    rateSum += parsedRate;
                    hasPositiveTaxRate = true;
                }
            }

            if (hasPositiveTaxRate)
            {
                return Math.Round(rateSum, 4);
            }
        }

        long taxableAmountMinorUnits = 0;
        if (stripeLine.TaxBreakdown is { Count: > 0 })
        {
            taxableAmountMinorUnits = stripeLine.TaxBreakdown.Max(b => b.TaxableAmount);
        }

        if (taxableAmountMinorUnits <= 0)
        {
            taxableAmountMinorUnits = string.Equals(stripeLine.TaxBehavior, InclusiveTaxBehaviorValue, StringComparison.OrdinalIgnoreCase)
                ? stripeLine.Amount - stripeLine.AmountTax
                : stripeLine.Amount;
        }

        if (taxableAmountMinorUnits <= 0)
        {
            return 0m;
        }

        return Math.Round((decimal)stripeLine.AmountTax / taxableAmountMinorUnits * 100m, 4);
    }

    private static string? ResolveLineJurisdiction(CalculationLineItem stripeLine)
    {
        if (stripeLine.TaxBreakdown is not { Count: > 0 })
        {
            return null;
        }

        var primary = stripeLine.TaxBreakdown.FirstOrDefault(b => b.Amount > 0 && b.Jurisdiction != null)
            ?? stripeLine.TaxBreakdown.FirstOrDefault(b => b.Jurisdiction != null);

        var jurisdiction = primary?.Jurisdiction;
        if (jurisdiction == null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(jurisdiction.Country))
        {
            return !string.IsNullOrWhiteSpace(jurisdiction.State)
                ? $"{jurisdiction.Country}-{jurisdiction.State}"
                : jurisdiction.Country;
        }

        return NullIfWhiteSpace(jurisdiction.DisplayName);
    }

    private static string? ResolveCalculationJurisdiction(Calculation calculation)
    {
        if (calculation.TaxBreakdown is not { Count: > 0 })
        {
            return null;
        }

        var primary = calculation.TaxBreakdown.FirstOrDefault(b => b.Amount > 0 && b.TaxRateDetails != null)
            ?? calculation.TaxBreakdown.FirstOrDefault(b => b.TaxRateDetails != null);

        var details = primary?.TaxRateDetails;
        if (details == null || string.IsNullOrWhiteSpace(details.Country))
        {
            return null;
        }

        return !string.IsNullOrWhiteSpace(details.State)
            ? $"{details.Country}-{details.State}"
            : details.Country;
    }

    private static AddressOptions MapAddress(Locality.Models.Address address)
    {
        return new AddressOptions
        {
            Line1 = NullIfWhiteSpace(address.AddressOne),
            Line2 = NullIfWhiteSpace(address.AddressTwo),
            City = NullIfWhiteSpace(address.TownCity),
            State = NullIfWhiteSpace(address.CountyState?.RegionCode)?.ToUpperInvariant(),
            PostalCode = NullIfWhiteSpace(address.PostalCode),
            Country = address.CountryCode!.Trim().ToUpperInvariant()
        };
    }

    private static bool IsTestModeKey(string? apiKey)
    {
        return !string.IsNullOrWhiteSpace(apiKey) &&
               (apiKey.StartsWith("sk_test_", StringComparison.OrdinalIgnoreCase) ||
                apiKey.StartsWith("rk_test_", StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeCurrencyCode(string? currencyCode)
        => string.IsNullOrWhiteSpace(currencyCode) ? "USD" : currencyCode.Trim().ToUpperInvariant();

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private StripeClient CreateStripeClient(StripeTaxConfig config)
    {
        var httpClient = GetHttpClient();
        return new StripeClient(
            apiKey: config.ApiKey,
            httpClient: new SystemNetHttpClient(httpClient));
    }

    private HttpClient GetHttpClient()
    {
        if (_httpClientFactory != null)
        {
            return _httpClientFactory.CreateClient(HttpClientName);
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_httpClientLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            _fallbackHttpClient ??= new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                UseProxy = false,
                Proxy = null,
                AllowAutoRedirect = false
            })
            {
                Timeout = TimeSpan.FromSeconds(30)
            };

            return _fallbackHttpClient;
        }
    }

    private static string? ResolveMappedTaxCode(StripeTaxConfig config, Guid? taxGroupId)
    {
        if (!taxGroupId.HasValue || config.TaxGroupMappings.Count == 0)
        {
            return null;
        }

        return config.TaxGroupMappings.GetValueOrDefault(taxGroupId.Value.ToString());
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _config = null;

        lock (_httpClientLock)
        {
            _fallbackHttpClient?.Dispose();
            _fallbackHttpClient = null;
        }

        GC.SuppressFinalize(this);
    }

    private sealed record StripeTaxConfig(
        string ApiKey,
        string DefaultTaxCode,
        string ShippingTaxCode,
        bool RecordTransactions,
        bool EnableLogging,
        IReadOnlyDictionary<string, string> TaxGroupMappings);
}
