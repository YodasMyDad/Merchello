using System.Globalization;
using System.Text.Json;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Microsoft.Extensions.Logging;
using Stripe;
using Stripe.Tax;

namespace Merchello.Core.Tax.Providers.BuiltIn;

/// <summary>
/// Tax provider that uses the Stripe Tax API for real-time tax calculation.
/// </summary>
public class StripeTaxProvider(
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null,
    ILogger<StripeTaxProvider>? logger = null) : TaxProviderBase, IDisposable
{
    private const string HttpClientName = "StripeTax";
    private const string DefaultTaxCodeValue = "txcd_99999999";
    private const string DefaultShippingTaxCodeValue = "txcd_92010001";
    private const string NonTaxableTaxCodeValue = "txcd_00000000";
    private const string ExclusiveTaxBehaviorValue = "exclusive";
    private const string InclusiveTaxBehaviorValue = "inclusive";
    private const string ShippingOnlyPlaceholderReference = "__shipping_only__";

    /// <summary>
    /// Stripe backwards-compatible zero-decimal currencies that must be passed as whole units * 100 (ending in 00).
    /// </summary>
    private static readonly HashSet<string> StripeTwoDecimalWholeUnitCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "UGX",
        "ISK"
    };

    private readonly ICurrencyService _currencyService = currencyService ?? throw new ArgumentNullException(nameof(currencyService));
    private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;
    private readonly ILogger<StripeTaxProvider>? _logger = logger;
    private readonly Lazy<HttpClient> _fallbackHttpClient = new(() => new HttpClient());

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
            2. Go to **Developers → API keys** and copy your **Secret key** (`sk_test_...` for testing or `sk_live_...` for production).
            3. Optionally map Merchello **Tax Groups** to Stripe Tax product codes (for example `txcd_99999999` for general tangible goods, `txcd_10000000` for electronically supplied services, or `txcd_92010001` for shipping).
            4. Click **Test Connection** to verify your API key and confirm your Stripe Tax status is `active`.
            """,
        IconSvg: ProviderBrandLogoCatalog.Stripe
    );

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
                Description = "Your Stripe Secret API Key (starts with sk_test_ for test mode or sk_live_ for live mode)",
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

        var defaultTaxCode = NullIfWhiteSpace(configuration.GetValue("defaultTaxCode")) ?? DefaultTaxCodeValue;
        var shippingTaxCode = NullIfWhiteSpace(configuration.GetValue("shippingTaxCode")) ?? DefaultShippingTaxCodeValue;
        var enableLogging = bool.TryParse(configuration.GetValue("enableLogging"), out var parsedLogging) && parsedLogging;
        var taxGroupMappings = ParseTaxGroupMappings(configuration.GetValue("taxGroupMappings"));

        _configurationError = null;
        _config = new StripeTaxConfig(
            ApiKey: apiKey,
            DefaultTaxCode: defaultTaxCode,
            ShippingTaxCode: shippingTaxCode,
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
                return TaxProviderValidationResult.Valid(new Dictionary<string, string>
                {
                    ["Status"] = settings.Status ?? "active",
                    ["HeadOfficeCountry"] = settings.HeadOffice?.Address?.Country ?? "Not set",
                    ["Mode"] = mode
                });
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
    public override async Task<TaxCalculationResult> CalculateOrderTaxAsync(
        TaxCalculationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.IsTaxExempt && (request.IsEstimate || string.IsNullOrWhiteSpace(request.TaxExemptionNumber)))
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

            var lineTaxBehavior = request.PricesIncludeTax ? InclusiveTaxBehaviorValue : ExclusiveTaxBehaviorValue;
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

        var options = new CalculationCreateOptions
        {
            Currency = currencyCode.ToLowerInvariant(),
            CustomerDetails = new CalculationCustomerDetailsOptions
            {
                Address = MapAddress(request.ShippingAddress),
                AddressSource = "shipping",
                TaxabilityOverride = request.IsTaxExempt ? "customer_exempt" : "none"
            },
            LineItems = stripeLineItems,
            ShippingCost = shippingCost,
            TaxDate = request.TransactionDate,
            Expand = ["line_items"]
        };

        try
        {
            if (config.EnableLogging)
            {
                _logger?.LogDebug(
                    "Sending Stripe Tax calculation for {LineCount} line(s) in {CurrencyCode} to {CountryCode}.",
                    stripeLineItems.Count,
                    currencyCode,
                    request.ShippingAddress.CountryCode);
            }

            var stripeClient = CreateStripeClient(config);
            var calculationService = new CalculationService(stripeClient);
            var calculation = await calculationService.CreateAsync(options, cancellationToken: cancellationToken);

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
                    "Stripe Tax calculation {CalculationId} completed with exclusiveTax={ExclusiveTax}, lineItems={LineItemCount}.",
                    calculation.Id,
                    calculation.TaxAmountExclusive,
                    allStripeLineItems.Count);
            }

            return MapCalculationResult(request, calculation, allStripeLineItems, currencyCode, config.EnableLogging);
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

        var totalTaxMinorUnits = (request.PricesIncludeTax || request.ShippingPricesIncludeTax)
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
            isEstimated: request.IsEstimate);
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
            State = NullIfWhiteSpace(address.CountyState?.RegionCode),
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

    private StripeClient CreateStripeClient(StripeTaxConfig config)
    {
        var httpClient = _httpClientFactory?.CreateClient(HttpClientName) ?? _fallbackHttpClient.Value;
        return new StripeClient(
            apiKey: config.ApiKey,
            httpClient: new SystemNetHttpClient(httpClient));
    }

    private static Dictionary<string, string> ParseTaxGroupMappings(string? mappingsJson)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(mappingsJson))
        {
            return result;
        }

        try
        {
            var rawMappings = JsonSerializer.Deserialize<Dictionary<string, string>>(mappingsJson);
            if (rawMappings == null || rawMappings.Count == 0)
            {
                return result;
            }

            foreach (var kvp in rawMappings)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    result[kvp.Key.Trim()] = kvp.Value.Trim();
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed mappings JSON and fall back to default tax code.
        }

        return result;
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

        if (_fallbackHttpClient.IsValueCreated)
        {
            _fallbackHttpClient.Value.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    private sealed record StripeTaxConfig(
        string ApiKey,
        string DefaultTaxCode,
        string ShippingTaxCode,
        bool EnableLogging,
        IReadOnlyDictionary<string, string> TaxGroupMappings);
}
