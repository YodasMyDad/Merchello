using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Providers.TaxJar.Models;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Tax.Providers.BuiltIn;

/// <summary>
/// Tax provider that uses the TaxJar API v2 for real-time sales tax calculation.
/// </summary>
public class TaxJarTaxProvider(
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null,
    ILogger<TaxJarTaxProvider>? logger = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : TaxProviderBase, IDisposable
{
    private const string HttpClientName = "TaxJar";
    private const string ProductionBaseUrl = "https://api.taxjar.com/v2/";
    private const string SandboxBaseUrl = "https://api.sandbox.taxjar.com/v2/";
    private const string ApiVersionHeaderName = "x-api-version";
    private const string ApiVersionHeaderValue = "2022-01-24";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    private readonly ICurrencyService _currencyService = currencyService ?? throw new ArgumentNullException(nameof(currencyService));
    private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;
    private readonly ILogger<TaxJarTaxProvider>? _logger = logger;
    private readonly Lock _httpClientLock = new();

    private HttpClient? _fallbackHttpClient;
    private string? _apiToken;
    private bool _useProduction;
    private string? _fromCountry;
    private string? _fromState;
    private string? _fromZip;
    private string? _fromCity;
    private string? _fromStreet;
    private string? _defaultTaxCode;
    private bool _enableLogging;
    private bool _isConfigured;
    private string? _configurationError;
    private volatile bool _disposed;

    /// <inheritdoc />
    public override TaxProviderMetadata Metadata => new(
        Alias: "taxjar",
        DisplayName: "TaxJar",
        Icon: "icon-cloud",
        Description: "Automatic real-time sales tax calculation via the TaxJar SmartCalcs API",
        SupportsRealTimeCalculation: true,
        RequiresApiCredentials: true,
        SetupInstructions: """
            ## TaxJar Setup Instructions

            1. Sign in to your TaxJar account and navigate to **Account → TaxJar API** to generate a Sandbox or Live API token.
            2. Choose the matching **Environment** (`Sandbox` for testing or `Production` for live calculations).
            3. Enter your ship-from **Origin Address** (Origin Country is required; State and ZIP are recommended for US origin and nexus calculations).
            4. Optionally map Merchello **Tax Groups** to TaxJar `product_tax_code` values (for example `20010` for clothing or `31000` for digital goods).
            5. Click **Test Connection** to verify your API token against the TaxJar `/v2/categories` endpoint.
            """,
        IconSvg: ProviderBrandLogoCatalog.TaxJar
    );

    /// <inheritdoc />
    public override async ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        var defaultOriginCountry = Constants.FallbackCountryCode;
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.DefaultShippingCountry))
            {
                defaultOriginCountry = runtime.Merchello.DefaultShippingCountry.Trim().ToUpperInvariant();
            }
        }

        return
        [
            new ProviderConfigurationField
            {
                Key = "apiToken",
                Label = "API Token",
                Description = "Your TaxJar SmartCalcs API token (Sandbox or Live token matching the selected environment)",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = true,
                IsSensitive = true
            },
            new ProviderConfigurationField
            {
                Key = "environment",
                Label = "Environment",
                Description = "Use Sandbox for testing and Production for live transactions",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = true,
                DefaultValue = "sandbox",
                Options =
                [
                    new SelectOption { Value = "sandbox", Label = "Sandbox (Testing)" },
                    new SelectOption { Value = "production", Label = "Production (Live)" }
                ]
            },
            new ProviderConfigurationField
            {
                Key = "fromCountry",
                Label = "Origin Country",
                Description = "Two-letter ISO country code for your ship-from location (e.g., US)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                DefaultValue = defaultOriginCountry,
                Placeholder = defaultOriginCountry
            },
            new ProviderConfigurationField
            {
                Key = "fromState",
                Label = "Origin State / Region",
                Description = "Two-letter state or province code for your ship-from location (e.g., CA)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "CA"
            },
            new ProviderConfigurationField
            {
                Key = "fromZip",
                Label = "Origin Postal / ZIP Code",
                Description = "Postal or ZIP code for your ship-from location (e.g., 94111)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "94111"
            },
            new ProviderConfigurationField
            {
                Key = "fromCity",
                Label = "Origin City",
                Description = "City name for your ship-from location",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "San Francisco"
            },
            new ProviderConfigurationField
            {
                Key = "fromStreet",
                Label = "Origin Street Address",
                Description = "Street address for your ship-from location",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "600 Montgomery St"
            },
            new ProviderConfigurationField
            {
                Key = "taxGroupMappings",
                Label = "Tax Group Mappings",
                Description = "Map your tax groups to TaxJar product_tax_code values (e.g., 20010 for clothing, 31000 for digital goods)",
                FieldType = ConfigurationFieldType.TaxGroupMapping,
                IsRequired = false,
                Placeholder = "20010"
            },
            new ProviderConfigurationField
            {
                Key = "defaultTaxCode",
                Label = "Default Product Tax Code",
                Description = "Optional fallback TaxJar product_tax_code when no tax group mapping matches (leave empty for general taxable goods)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "Optional default product_tax_code"
            },
            new ProviderConfigurationField
            {
                Key = "enableLogging",
                Label = "Enable API Logging",
                Description = "Log TaxJar API calls for debugging (not recommended for production)",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
            }
        ];
    }

    /// <inheritdoc />
    public override async ValueTask ConfigureAsync(
        TaxProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        _apiToken = null;
        _useProduction = false;
        _fromCountry = null;
        _fromState = null;
        _fromZip = null;
        _fromCity = null;
        _fromStreet = null;
        _defaultTaxCode = null;
        _enableLogging = false;
        _isConfigured = false;
        _configurationError = null;

        if (configuration == null)
        {
            return;
        }

        var apiToken = NullIfWhiteSpace(GetConfigValue("apiToken"));
        var environment = NullIfWhiteSpace(GetConfigValue("environment")) ?? "sandbox";
        var fromCountry = NullIfWhiteSpace(GetConfigValue("fromCountry"));

        _useProduction = string.Equals(environment, "production", StringComparison.OrdinalIgnoreCase);
        _fromState = NullIfWhiteSpace(GetConfigValue("fromState"))?.ToUpperInvariant();
        _fromZip = NullIfWhiteSpace(GetConfigValue("fromZip"));
        _fromCity = NullIfWhiteSpace(GetConfigValue("fromCity"));
        _fromStreet = NullIfWhiteSpace(GetConfigValue("fromStreet"));
        _defaultTaxCode = NullIfWhiteSpace(GetConfigValue("defaultTaxCode"));
        _enableLogging = GetConfigBool("enableLogging");

        if (string.IsNullOrWhiteSpace(apiToken))
        {
            _configurationError = "TaxJar API token is required. Please enter your TaxJar API token.";
            _logger?.LogWarning("TaxJar tax provider configuration is incomplete (missing apiToken) and will remain inactive until saved.");
            return;
        }

        if (string.IsNullOrWhiteSpace(fromCountry))
        {
            _configurationError = "TaxJar origin country (fromCountry) is required.";
            _logger?.LogWarning("TaxJar tax provider configuration is incomplete (missing fromCountry) and will remain inactive until saved.");
            return;
        }

        _apiToken = apiToken;
        _fromCountry = fromCountry.ToUpperInvariant();
        _isConfigured = true;
    }

    /// <inheritdoc />
    public override async Task<TaxProviderValidationResult> ValidateConfigurationAsync(
        CancellationToken cancellationToken = default)
    {
        if (!_isConfigured || string.IsNullOrWhiteSpace(_apiToken) || string.IsNullOrWhiteSpace(_fromCountry))
        {
            return TaxProviderValidationResult.Invalid(
                _configurationError ?? "TaxJar is not configured. Please enter your TaxJar API token and origin country.");
        }

        try
        {
            var client = GetHttpClient();
            using var httpRequest = CreateRequestMessage(HttpMethod.Get, $"{BaseUrl}categories");
            using var response = await client.SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return TaxProviderValidationResult.Invalid(
                    FormatErrorMessage(response.StatusCode, responseBody));
            }

            var categoriesResponse = JsonSerializer.Deserialize<TaxJarCategoriesResponse>(responseBody, JsonOptions);
            var categoryCount = categoriesResponse?.Categories?.Count ?? 0;

            return TaxProviderValidationResult.Valid(new Dictionary<string, string>
            {
                ["Environment"] = _useProduction ? "Production" : "Sandbox",
                ["CategoryCount"] = categoryCount.ToString(CultureInfo.InvariantCulture),
                ["OriginCountry"] = _fromCountry
            });
        }
        catch (HttpRequestException ex)
        {
            return TaxProviderValidationResult.Invalid($"Connection failed: {ex.Message}");
        }
        catch (JsonException ex)
        {
            return TaxProviderValidationResult.Invalid($"Invalid TaxJar API response: {ex.Message}");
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

        if (!_isConfigured || string.IsNullOrWhiteSpace(_apiToken) || string.IsNullOrWhiteSpace(_fromCountry))
        {
            return TaxCalculationResult.Failed(
                _configurationError ?? "TaxJar is not configured. Please enter your TaxJar API token and origin country.");
        }

        if (string.IsNullOrWhiteSpace(request.ShippingAddress?.CountryCode))
        {
            return TaxCalculationResult.Failed("Shipping address country code is required for TaxJar calculation.");
        }

        var currencyCode = NormalizeCurrencyCode(request.CurrencyCode);
        var taxableLineItems = new List<TaxJarLineItemRequest>();
        var submittedUnitPricesByIndex = new Dictionary<int, decimal>();

        for (var i = 0; i < request.LineItems.Count; i++)
        {
            var item = request.LineItems[i];
            if (!item.IsTaxable || item.Quantity <= 0 || item.Amount <= 0m)
            {
                continue;
            }

            var unitPrice = item.Amount;
            if (request.PricesIncludeTax)
            {
                decimal? embeddedRate = null;
                if (item.TaxGroupId.HasValue &&
                    request.HomeTaxRatesByGroup != null &&
                    request.HomeTaxRatesByGroup.TryGetValue(item.TaxGroupId.Value, out var groupRate))
                {
                    embeddedRate = groupRate;
                }
                else if (request.HomeTaxRate.HasValue)
                {
                    embeddedRate = request.HomeTaxRate.Value;
                }

                if (embeddedRate is > 0m)
                {
                    unitPrice = _currencyService.Round(unitPrice / (1m + (embeddedRate.Value / 100m)), currencyCode);
                }
                else
                {
                    _logger?.LogWarning(
                        "TaxJar API v2 expects tax-exclusive prices, but PricesIncludeTax=true was requested without a home tax rate for SKU {Sku}.",
                        item.Sku);
                }
            }

            submittedUnitPricesByIndex[i] = unitPrice;
            var explicitTaxCode = NullIfWhiteSpace(item.TaxCode);
            var productTaxCode = GetTaxCodeForTaxGroup(item.TaxGroupId) ?? explicitTaxCode ?? _defaultTaxCode;

            taxableLineItems.Add(new TaxJarLineItemRequest
            {
                Id = i.ToString(CultureInfo.InvariantCulture),
                Quantity = item.Quantity,
                UnitPrice = unitPrice,
                ProductTaxCode = productTaxCode
            });
        }

        var shippingForTaxJar = request.ShippingAmount;
        if (request.ShippingPricesIncludeTax && shippingForTaxJar > 0m)
        {
            if (request.HomeTaxRate is > 0m)
            {
                shippingForTaxJar = shippingForTaxJar / (1m + (request.HomeTaxRate.Value / 100m));
            }
            else
            {
                _logger?.LogWarning(
                    "TaxJar API v2 expects tax-exclusive shipping, but ShippingPricesIncludeTax=true was requested without a home tax rate.");
            }
        }

        var roundedShipping = shippingForTaxJar > 0m
            ? _currencyService.Round(shippingForTaxJar, currencyCode)
            : 0m;

        if (taxableLineItems.Count == 0 && roundedShipping <= 0m)
        {
            return TaxCalculationResult.ZeroTax(request.LineItems);
        }

        var taxRequest = new TaxJarTaxRequest
        {
            FromCountry = _fromCountry,
            FromState = _fromState,
            FromZip = _fromZip,
            FromCity = _fromCity,
            FromStreet = _fromStreet,
            ToCountry = request.ShippingAddress.CountryCode.Trim().ToUpperInvariant(),
            ToState = NullIfWhiteSpace(request.ShippingAddress.CountyState?.RegionCode)?.ToUpperInvariant(),
            ToZip = NullIfWhiteSpace(request.ShippingAddress.PostalCode),
            ToCity = NullIfWhiteSpace(request.ShippingAddress.TownCity),
            ToStreet = NullIfWhiteSpace(request.ShippingAddress.AddressOne),
            Shipping = roundedShipping,
            Amount = taxableLineItems.Count == 0 ? 0m : null,
            LineItems = taxableLineItems.Count > 0 ? taxableLineItems : null,
            ExemptionType = request.IsTaxExempt ? "other" : null
        };

        try
        {
            if (_enableLogging)
            {
                _logger?.LogDebug(
                    "Sending TaxJar tax calculation for {LineCount} taxable line(s) and shipping {Shipping} to {CountryCode} ({Environment}).",
                    taxableLineItems.Count,
                    roundedShipping,
                    taxRequest.ToCountry,
                    _useProduction ? "Production" : "Sandbox");
            }

            var client = GetHttpClient();
            using var httpRequest = CreateRequestMessage(HttpMethod.Post, $"{BaseUrl}taxes");
            httpRequest.Content = JsonContent.Create(taxRequest, options: JsonOptions);

            using var response = await client.SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var errorMessage = FormatErrorMessage(response.StatusCode, responseBody);
                _logger?.LogWarning("TaxJar tax calculation returned HTTP {StatusCode}: {ErrorMessage}", (int)response.StatusCode, errorMessage);
                return TaxCalculationResult.Failed(errorMessage);
            }

            var taxResponse = JsonSerializer.Deserialize<TaxJarTaxResponse>(responseBody, JsonOptions);
            if (taxResponse?.Tax == null)
            {
                return TaxCalculationResult.Failed("TaxJar returned an empty tax calculation response.");
            }

            if (_enableLogging)
            {
                _logger?.LogDebug(
                    "TaxJar tax calculation completed with amountToCollect={AmountToCollect}, rate={Rate}, hasNexus={HasNexus}.",
                    taxResponse.Tax.AmountToCollect,
                    taxResponse.Tax.Rate,
                    taxResponse.Tax.HasNexus);
            }

            return MapTaxResult(request, taxResponse.Tax, currencyCode, submittedUnitPricesByIndex);
        }
        catch (HttpRequestException ex)
        {
            _logger?.LogWarning(ex, "TaxJar HTTP request failed: {ErrorMessage}", ex.Message);
            return TaxCalculationResult.Failed($"TaxJar request failed: {ex.Message}");
        }
        catch (JsonException ex)
        {
            _logger?.LogWarning(ex, "TaxJar JSON deserialization failed: {ErrorMessage}", ex.Message);
            return TaxCalculationResult.Failed($"Invalid TaxJar response format: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "TaxJar tax calculation failed: {ErrorMessage}", ex.Message);
            return TaxCalculationResult.Failed($"TaxJar calculation failed: {ex.Message}");
        }
    }

    private string BaseUrl => _useProduction ? ProductionBaseUrl : SandboxBaseUrl;

    private HttpClient GetHttpClient()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_httpClientFactory != null)
        {
            return _httpClientFactory.CreateClient(HttpClientName);
        }

        lock (_httpClientLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            _fallbackHttpClient ??= new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            })
            {
                Timeout = TimeSpan.FromSeconds(30)
            };

            return _fallbackHttpClient;
        }
    }

    private HttpRequestMessage CreateRequestMessage(HttpMethod method, string url)
    {
        var httpRequest = new HttpRequestMessage(method, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiToken);
        httpRequest.Headers.TryAddWithoutValidation(ApiVersionHeaderName, ApiVersionHeaderValue);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return httpRequest;
    }

    private TaxCalculationResult MapTaxResult(
        TaxCalculationRequest request,
        TaxJarTaxResult tax,
        string currencyCode,
        Dictionary<int, decimal> submittedUnitPricesByIndex)
    {
        var breakdownById = new Dictionary<string, TaxJarLineItemBreakdown>(StringComparer.Ordinal);
        if (tax.Breakdown?.LineItems != null)
        {
            foreach (var breakdownLine in tax.Breakdown.LineItems)
            {
                if (!string.IsNullOrWhiteSpace(breakdownLine.Id))
                {
                    breakdownById[breakdownLine.Id] = breakdownLine;
                }
            }
        }

        var jurisdiction = FormatJurisdiction(tax.Jurisdictions, request.ShippingAddress);
        var lineResults = new List<LineTaxResult>(request.LineItems.Count);

        for (var i = 0; i < request.LineItems.Count; i++)
        {
            var item = request.LineItems[i];
            if (!item.IsTaxable)
            {
                lineResults.Add(new LineTaxResult
                {
                    LineItemId = item.LineItemId,
                    Sku = item.Sku,
                    TaxRate = 0m,
                    TaxAmount = 0m,
                    IsTaxable = false
                });
                continue;
            }

            if (item.Quantity <= 0 || item.Amount <= 0m)
            {
                lineResults.Add(new LineTaxResult
                {
                    LineItemId = item.LineItemId,
                    Sku = item.Sku,
                    TaxRate = 0m,
                    TaxAmount = 0m,
                    IsTaxable = true,
                    TaxJurisdiction = jurisdiction
                });
                continue;
            }

            var lineId = i.ToString(CultureInfo.InvariantCulture);
            decimal taxRate = 0m;
            decimal taxAmount = 0m;

            if (breakdownById.TryGetValue(lineId, out var breakdownLine))
            {
                taxAmount = _currencyService.Round(breakdownLine.TaxCollectable, currencyCode);
                taxRate = breakdownLine.CombinedTaxRate > 0m
                    ? Math.Round(breakdownLine.CombinedTaxRate * 100m, 4)
                    : (breakdownLine.TaxableAmount > 0m && breakdownLine.TaxCollectable > 0m
                        ? Math.Round(breakdownLine.TaxCollectable / breakdownLine.TaxableAmount * 100m, 4)
                        : 0m);
            }
            else if (tax.Breakdown == null && tax.AmountToCollect > 0m && tax.Rate > 0m)
            {
                var submittedUnitPrice = submittedUnitPricesByIndex.GetValueOrDefault(i, item.Amount);
                taxRate = Math.Round(tax.Rate * 100m, 4);
                taxAmount = _currencyService.Round(submittedUnitPrice * item.Quantity * tax.Rate, currencyCode);
            }

            lineResults.Add(new LineTaxResult
            {
                LineItemId = item.LineItemId,
                Sku = item.Sku,
                TaxRate = taxRate,
                TaxAmount = taxAmount,
                IsTaxable = true,
                TaxJurisdiction = jurisdiction
            });
        }

        var sumLineTax = lineResults.Sum(r => r.TaxAmount);
        decimal shippingTax;
        if (tax.Breakdown?.Shipping != null)
        {
            shippingTax = _currencyService.Round(tax.Breakdown.Shipping.TaxCollectable, currencyCode);
        }
        else if (tax.FreightTaxable && request.ShippingAmount > 0m)
        {
            shippingTax = Math.Max(0m, _currencyService.Round(tax.AmountToCollect - sumLineTax, currencyCode));
        }
        else
        {
            shippingTax = 0m;
        }

        var totalTax = _currencyService.Round(tax.AmountToCollect, currencyCode);
        var lineAndShippingSum = sumLineTax + shippingTax;
        if (_enableLogging && totalTax != lineAndShippingSum)
        {
            _logger?.LogDebug(
                "TaxJar totalTax ({AuthoritativeTotalTax}) differed from line+shipping sum ({LineSum}); reconciling to amount_to_collect.",
                totalTax,
                lineAndShippingSum);
        }

        return TaxCalculationResult.Successful(
            totalTax: totalTax,
            lineResults: lineResults,
            shippingTax: shippingTax,
            isEstimated: request.IsEstimate);
    }

    private static string? FormatJurisdiction(
        TaxJarJurisdictions? jurisdictions,
        Locality.Models.Address? fallbackAddress)
    {
        if (jurisdictions != null)
        {
            List<string> parts = [];
            AddIfPresent(parts, jurisdictions.Country);
            AddIfPresent(parts, jurisdictions.State);
            AddIfPresent(parts, jurisdictions.County);
            AddIfPresent(parts, jurisdictions.City);

            if (parts.Count > 0)
            {
                return string.Join("/", parts);
            }
        }

        if (fallbackAddress != null && !string.IsNullOrWhiteSpace(fallbackAddress.CountryCode))
        {
            var country = fallbackAddress.CountryCode.Trim().ToUpperInvariant();
            var state = NullIfWhiteSpace(fallbackAddress.CountyState?.RegionCode)?.ToUpperInvariant();
            return state != null ? $"{country}/{state}" : country;
        }

        return null;
    }

    private static void AddIfPresent(List<string> parts, string? value)
    {
        var trimmed = NullIfWhiteSpace(value);
        if (trimmed != null)
        {
            parts.Add(trimmed);
        }
    }

    private static string FormatErrorMessage(HttpStatusCode statusCode, string responseBody)
    {
        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                var errorResponse = JsonSerializer.Deserialize<TaxJarErrorResponse>(responseBody, JsonOptions);
                var error = NullIfWhiteSpace(errorResponse?.Error);
                var detail = NullIfWhiteSpace(errorResponse?.Detail);

                if (error != null && detail != null)
                {
                    return $"TaxJar API error ({error}): {detail}";
                }

                if (detail != null)
                {
                    return $"TaxJar API error: {detail}";
                }

                if (error != null)
                {
                    return $"TaxJar API error: {error}";
                }
            }
            catch (JsonException)
            {
                // Response body is not TaxJar JSON; fall back to status code below.
            }
        }

        return $"TaxJar API error ({(int)statusCode} {statusCode})";
    }

    private static string NormalizeCurrencyCode(string? currencyCode)
        => string.IsNullOrWhiteSpace(currencyCode) ? "USD" : currencyCode.Trim().ToUpperInvariant();

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_httpClientLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _fallbackHttpClient?.Dispose();
            _fallbackHttpClient = null;
        }

        GC.SuppressFinalize(this);
    }
}
