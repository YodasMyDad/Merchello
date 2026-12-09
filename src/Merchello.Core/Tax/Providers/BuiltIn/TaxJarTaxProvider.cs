using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Providers.TaxJar.Models;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Tax.Providers.BuiltIn;

/// <summary>
/// Tax provider that uses the TaxJar SmartCalcs API v2 for real-time sales tax calculation
/// and optional order/refund transaction reporting.
/// </summary>
public class TaxJarTaxProvider(
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null,
    ILogger<TaxJarTaxProvider>? logger = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : TaxProviderBase, ITaxTransactionLifecycleProvider, IDisposable
{
    private const string HttpClientName = "TaxJar";
    private const string ProductionBaseUrl = "https://api.taxjar.com/v2/";
    private const string SandboxBaseUrl = "https://api.sandbox.taxjar.com/v2/";
    private const string ApiVersionHeaderName = "x-api-version";
    private const string ApiVersionHeaderValue = "2022-01-24";
    private const string ExemptionTypeExtendedDataKey = "taxjar:exemption_type";

    private static readonly HashSet<string> ValidExemptionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "wholesale",
        "government",
        "marketplace",
        "other",
        "non_exempt"
    };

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
    private volatile TaxJarConfig? _config;
    private volatile string? _configurationError;
    private int _disposed;

    /// <inheritdoc />
    public override TaxProviderMetadata Metadata => new(
        Alias: "taxjar",
        DisplayName: "TaxJar",
        Icon: "icon-cloud",
        Description: "Automatic real-time sales tax calculation via the TaxJar SmartCalcs API v2",
        SupportsRealTimeCalculation: true,
        RequiresApiCredentials: true,
        SetupInstructions: """
            ## TaxJar Setup Instructions

            1. Sign in to your TaxJar account and navigate to **Account → TaxJar API** to generate a Sandbox or Live API token.
            2. Choose the matching **Environment** (`Sandbox` for testing or `Production` for live calculations).
            3. Enter your default ship-from **Origin Address** (Origin Country is required; State and ZIP are recommended for US origin and nexus calculations; warehouse origin addresses override this automatically when available).
            4. Optionally map Merchello **Tax Groups** to TaxJar `product_tax_code` values (for example `20010` for clothing or `31000` for digital goods).
            5. Enable **Report Transactions for Filing** if you want Merchello to automatically report paid orders, cancellations, and refunds to the TaxJar Transactions API for reporting and AutoFile.
            6. Click **Test Provider** to verify your API token and inspect your registered nexus regions.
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
                Key = "recordTransactions",
                Label = "Report Transactions for Filing",
                Description = "Automatically report paid orders, cancellations, and refunds to the TaxJar Transactions API for reporting and AutoFile",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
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

        if (configuration == null)
        {
            _configurationError = null;
            _config = null;
            return;
        }

        var apiToken = NullIfWhiteSpace(configuration.GetValue("apiToken"));
        var environment = NullIfWhiteSpace(configuration.GetValue("environment")) ?? "sandbox";
        var fromCountry = NullIfWhiteSpace(configuration.GetValue("fromCountry"));

        if (string.IsNullOrWhiteSpace(apiToken))
        {
            _configurationError = "TaxJar API token is required. Please enter your TaxJar API token.";
            _config = null;
            _logger?.LogWarning("TaxJar tax provider configuration is incomplete (missing apiToken) and will remain inactive until saved.");
            return;
        }

        if (string.IsNullOrWhiteSpace(fromCountry))
        {
            _configurationError = "TaxJar origin country (fromCountry) is required.";
            _config = null;
            _logger?.LogWarning("TaxJar tax provider configuration is incomplete (missing fromCountry) and will remain inactive until saved.");
            return;
        }

        var normalizedFromCountry = fromCountry.ToUpperInvariant();
        if (normalizedFromCountry.Length != 2 || !normalizedFromCountry.All(char.IsLetter))
        {
            _configurationError = "TaxJar origin country (fromCountry) must be a two-letter ISO country code (e.g., US).";
            _config = null;
            _logger?.LogWarning("TaxJar tax provider configuration has an invalid fromCountry value.");
            return;
        }

        var useProduction = string.Equals(environment, "production", StringComparison.OrdinalIgnoreCase);
        var fromState = NullIfWhiteSpace(configuration.GetValue("fromState"))?.ToUpperInvariant();
        var fromZip = NullIfWhiteSpace(configuration.GetValue("fromZip"));
        var fromCity = NullIfWhiteSpace(configuration.GetValue("fromCity"));
        var fromStreet = NullIfWhiteSpace(configuration.GetValue("fromStreet"));
        var defaultTaxCode = NullIfWhiteSpace(configuration.GetValue("defaultTaxCode"));
        var recordTransactions = bool.TryParse(configuration.GetValue("recordTransactions"), out var parsedRecord) && parsedRecord;
        var enableLogging = bool.TryParse(configuration.GetValue("enableLogging"), out var parsedLogging) && parsedLogging;
        var taxGroupMappings = ParseTaxGroupMappings(configuration.GetValue("taxGroupMappings"));

        _configurationError = null;
        _config = new TaxJarConfig(
            ApiToken: apiToken,
            UseProduction: useProduction,
            FromCountry: normalizedFromCountry,
            FromState: fromState,
            FromZip: fromZip,
            FromCity: fromCity,
            FromStreet: fromStreet,
            DefaultTaxCode: defaultTaxCode,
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
                _configurationError ?? "TaxJar is not configured. Please enter your TaxJar API token and origin country.");
        }

        try
        {
            var client = GetHttpClient();
            var baseUrl = GetBaseUrl(config);
            using var httpRequest = CreateRequestMessage(config, HttpMethod.Get, $"{baseUrl}categories");
            using var response = await client.SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return TaxProviderValidationResult.Invalid(
                    FormatErrorMessage(response, responseBody));
            }

            var categoriesResponse = JsonSerializer.Deserialize<TaxJarCategoriesResponse>(responseBody, JsonOptions);
            var categoryCount = categoriesResponse?.Categories?.Count ?? 0;

            var details = new Dictionary<string, string>
            {
                ["Environment"] = config.UseProduction ? "Production" : "Sandbox",
                ["CategoryCount"] = categoryCount.ToString(CultureInfo.InvariantCulture),
                ["OriginCountry"] = config.FromCountry,
                ["RecordTransactions"] = config.RecordTransactions ? "Enabled" : "Disabled"
            };

            await EnrichWithNexusRegionsAsync(client, config, baseUrl, details, cancellationToken);
            return TaxProviderValidationResult.Valid(details);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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

        var config = _config;
        if (config == null)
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
            var productTaxCode = ResolveMappedTaxCode(config, item.TaxGroupId) ?? explicitTaxCode ?? config.DefaultTaxCode;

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
                shippingForTaxJar /= 1m + (request.HomeTaxRate.Value / 100m);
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

        var origin = ResolveOriginAddress(config, request.OriginAddress);
        var exemptionType = ResolveExemptionType(request);

        var taxRequest = new TaxJarTaxRequest
        {
            FromCountry = origin.Country,
            FromState = origin.State,
            FromZip = origin.Zip,
            FromCity = origin.City,
            FromStreet = origin.Street,
            ToCountry = request.ShippingAddress.CountryCode.Trim().ToUpperInvariant(),
            ToState = NullIfWhiteSpace(request.ShippingAddress.CountyState?.RegionCode)?.ToUpperInvariant(),
            ToZip = NullIfWhiteSpace(request.ShippingAddress.PostalCode),
            ToCity = NullIfWhiteSpace(request.ShippingAddress.TownCity),
            ToStreet = NullIfWhiteSpace(request.ShippingAddress.AddressOne),
            Shipping = roundedShipping,
            Amount = taxableLineItems.Count == 0 ? 0m : null,
            LineItems = taxableLineItems.Count > 0 ? taxableLineItems : null,
            CustomerId = request.CustomerId?.ToString(),
            ExemptionType = exemptionType
        };

        try
        {
            if (config.EnableLogging)
            {
                _logger?.LogDebug(
                    "Sending TaxJar tax calculation for {LineCount} taxable line(s) and shipping {Shipping} from {FromCountry} to {ToCountry} ({Environment}).",
                    taxableLineItems.Count,
                    roundedShipping,
                    taxRequest.FromCountry,
                    taxRequest.ToCountry,
                    config.UseProduction ? "Production" : "Sandbox");
            }

            var client = GetHttpClient();
            var baseUrl = GetBaseUrl(config);
            using var httpRequest = CreateRequestMessage(config, HttpMethod.Post, $"{baseUrl}taxes");
            httpRequest.Content = JsonContent.Create(taxRequest, options: JsonOptions);

            using var response = await client.SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var errorMessage = FormatErrorMessage(response, responseBody);
                _logger?.LogWarning("TaxJar tax calculation returned HTTP {StatusCode}: {ErrorMessage}", (int)response.StatusCode, errorMessage);
                return TaxCalculationResult.Failed(errorMessage);
            }

            var taxResponse = JsonSerializer.Deserialize<TaxJarTaxResponse>(responseBody, JsonOptions);
            if (taxResponse?.Tax == null)
            {
                return TaxCalculationResult.Failed("TaxJar returned an empty tax calculation response.");
            }

            if (config.EnableLogging)
            {
                _logger?.LogDebug(
                    "TaxJar tax calculation completed with amountToCollect={AmountToCollect}, rate={Rate}, hasNexus={HasNexus}.",
                    taxResponse.Tax.AmountToCollect,
                    taxResponse.Tax.Rate,
                    taxResponse.Tax.HasNexus);
            }

            return MapTaxResult(request, taxResponse.Tax, currencyCode, submittedUnitPricesByIndex, config.EnableLogging);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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

        if (string.IsNullOrWhiteSpace(request.ShippingAddress?.CountryCode))
        {
            return TaxTransactionLifecycleResult.Failed("Shipping address country code is required to report an order transaction to TaxJar.");
        }

        var transactionId = FormatTaxJarTransactionId(NullIfWhiteSpace(request.TransactionId) ?? request.InvoiceNumber);
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        var currencyCode = NormalizeCurrencyCode(request.CurrencyCode);
        var origin = ResolveOriginAddress(config, request.OriginAddress);
        var shipping = _currencyService.Round(Math.Max(0m, request.ShippingAmount), currencyCode);
        var subTotal = _currencyService.Round(Math.Max(0m, request.SubTotal), currencyCode);
        var salesTax = _currencyService.Round(Math.Max(0m, request.TotalTax), currencyCode);

        var lineItems = new List<TaxJarOrderTransactionLineItem>();
        for (var i = 0; i < request.LineItems.Count; i++)
        {
            var item = request.LineItems[i];
            if (item.Quantity <= 0)
            {
                continue;
            }

            var explicitTaxCode = NullIfWhiteSpace(item.TaxCode);
            var productTaxCode = item.IsTaxable
                ? ResolveMappedTaxCode(config, item.TaxGroupId) ?? explicitTaxCode ?? config.DefaultTaxCode
                : null;

            lineItems.Add(new TaxJarOrderTransactionLineItem
            {
                Id = (i + 1).ToString(CultureInfo.InvariantCulture),
                Quantity = item.Quantity,
                ProductIdentifier = NullIfWhiteSpace(item.Sku),
                Description = NullIfWhiteSpace(item.Name),
                ProductTaxCode = productTaxCode,
                UnitPrice = _currencyService.Round(item.UnitPrice, currencyCode),
                SalesTax = _currencyService.Round(Math.Max(0m, item.TaxAmount), currencyCode)
            });
        }

        // Per TaxJar API v2 docs: amount = order total including shipping, excluding sales tax.
        var payload = new TaxJarOrderTransactionRequest
        {
            TransactionId = transactionId,
            TransactionDate = request.TransactionDateUtc.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            FromCountry = origin.Country,
            FromState = origin.State,
            FromZip = origin.Zip,
            FromCity = origin.City,
            FromStreet = origin.Street,
            ToCountry = request.ShippingAddress.CountryCode.Trim().ToUpperInvariant(),
            ToState = NullIfWhiteSpace(request.ShippingAddress.CountyState?.RegionCode)?.ToUpperInvariant(),
            ToZip = NullIfWhiteSpace(request.ShippingAddress.PostalCode),
            ToCity = NullIfWhiteSpace(request.ShippingAddress.TownCity),
            ToStreet = NullIfWhiteSpace(request.ShippingAddress.AddressOne),
            Amount = _currencyService.Round(subTotal + shipping, currencyCode),
            Shipping = shipping,
            SalesTax = salesTax,
            CustomerId = request.CustomerId?.ToString(),
            ExemptionType = request.IsTaxExempt ? "other" : null,
            LineItems = lineItems.Count > 0 ? lineItems : null
        };

        try
        {
            var client = GetHttpClient();
            var baseUrl = GetBaseUrl(config);
            using var postRequest = CreateRequestMessage(config, HttpMethod.Post, $"{baseUrl}transactions/orders");
            postRequest.Content = JsonContent.Create(payload, options: JsonOptions);

            using var response = await client.SendAsync(postRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity &&
                responseBody.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                using var putRequest = CreateRequestMessage(
                    config,
                    HttpMethod.Put,
                    $"{baseUrl}transactions/orders/{Uri.EscapeDataString(transactionId)}");
                putRequest.Content = JsonContent.Create(payload, options: JsonOptions);

                using var putResponse = await client.SendAsync(putRequest, cancellationToken);
                var putBody = await putResponse.Content.ReadAsStringAsync(cancellationToken);
                if (!putResponse.IsSuccessStatusCode)
                {
                    return TaxTransactionLifecycleResult.Failed(FormatErrorMessage(putResponse, putBody));
                }

                var updated = JsonSerializer.Deserialize<TaxJarOrderTransactionResponse>(putBody, JsonOptions);
                return TaxTransactionLifecycleResult.Succeeded(updated?.Order?.TransactionId ?? transactionId);
            }

            if (!response.IsSuccessStatusCode)
            {
                return TaxTransactionLifecycleResult.Failed(FormatErrorMessage(response, responseBody));
            }

            var created = JsonSerializer.Deserialize<TaxJarOrderTransactionResponse>(responseBody, JsonOptions);
            return TaxTransactionLifecycleResult.Succeeded(created?.Order?.TransactionId ?? transactionId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return TaxTransactionLifecycleResult.Failed($"TaxJar order reporting failed: {ex.Message}");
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

        var transactionId = FormatTaxJarTransactionId(NullIfWhiteSpace(request.TransactionId) ?? request.InvoiceNumber);
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        try
        {
            var client = GetHttpClient();
            var baseUrl = GetBaseUrl(config);
            using var httpRequest = CreateRequestMessage(
                config,
                HttpMethod.Delete,
                $"{baseUrl}transactions/orders/{Uri.EscapeDataString(transactionId)}");

            using var response = await client.SendAsync(httpRequest, cancellationToken);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
            {
                return TaxTransactionLifecycleResult.Succeeded(transactionId);
            }

            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            return TaxTransactionLifecycleResult.Failed(FormatErrorMessage(response, responseBody));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return TaxTransactionLifecycleResult.Failed($"TaxJar order deletion failed: {ex.Message}");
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

        var originalId = FormatTaxJarTransactionId(NullIfWhiteSpace(request.OriginalTransactionId) ?? request.InvoiceNumber);
        var refundId = FormatTaxJarTransactionId(request.RefundReference);
        if (string.IsNullOrWhiteSpace(originalId) ||
            string.IsNullOrWhiteSpace(refundId) ||
            request.RefundAmount <= 0m ||
            string.IsNullOrWhiteSpace(request.ShippingAddress?.CountryCode))
        {
            return TaxTransactionLifecycleResult.NotApplicable();
        }

        var currencyCode = NormalizeCurrencyCode(request.CurrencyCode);
        var origin = ResolveOriginAddress(config, request.OriginAddress);
        var refundTax = _currencyService.Round(Math.Max(0m, request.RefundTaxAmount), currencyCode);
        var refundShipping = _currencyService.Round(Math.Max(0m, request.RefundShippingAmount), currencyCode);
        var netRefundAmount = _currencyService.Round(Math.Max(0m, request.RefundAmount - refundTax), currencyCode);

        // Per TaxJar API v2 docs, refund monetary values must be negative numbers.
        var payload = new TaxJarRefundTransactionRequest
        {
            TransactionId = refundId,
            TransactionReferenceId = originalId,
            TransactionDate = request.RefundDateUtc.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            FromCountry = origin.Country,
            FromState = origin.State,
            FromZip = origin.Zip,
            FromCity = origin.City,
            FromStreet = origin.Street,
            ToCountry = request.ShippingAddress.CountryCode.Trim().ToUpperInvariant(),
            ToState = NullIfWhiteSpace(request.ShippingAddress.CountyState?.RegionCode)?.ToUpperInvariant(),
            ToZip = NullIfWhiteSpace(request.ShippingAddress.PostalCode),
            ToCity = NullIfWhiteSpace(request.ShippingAddress.TownCity),
            ToStreet = NullIfWhiteSpace(request.ShippingAddress.AddressOne),
            Amount = netRefundAmount > 0m ? -netRefundAmount : 0m,
            Shipping = refundShipping > 0m ? -refundShipping : 0m,
            SalesTax = refundTax > 0m ? -refundTax : 0m,
            CustomerId = request.CustomerId?.ToString()
        };

        try
        {
            var client = GetHttpClient();
            var baseUrl = GetBaseUrl(config);
            using var httpRequest = CreateRequestMessage(config, HttpMethod.Post, $"{baseUrl}transactions/refunds");
            httpRequest.Content = JsonContent.Create(payload, options: JsonOptions);

            using var response = await client.SendAsync(httpRequest, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return TaxTransactionLifecycleResult.Failed(FormatErrorMessage(response, responseBody));
            }

            var created = JsonSerializer.Deserialize<TaxJarRefundTransactionResponse>(responseBody, JsonOptions);
            return TaxTransactionLifecycleResult.Succeeded(created?.Refund?.TransactionId ?? refundId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return TaxTransactionLifecycleResult.Failed($"TaxJar refund reporting failed: {ex.Message}");
        }
    }

    private async Task EnrichWithNexusRegionsAsync(
        HttpClient client,
        TaxJarConfig config,
        string baseUrl,
        Dictionary<string, string> details,
        CancellationToken cancellationToken)
    {
        try
        {
            using var nexusRequest = CreateRequestMessage(config, HttpMethod.Get, $"{baseUrl}nexus/regions");
            using var nexusResponse = await client.SendAsync(nexusRequest, cancellationToken);
            if (!nexusResponse.IsSuccessStatusCode)
            {
                return;
            }

            var nexusBody = await nexusResponse.Content.ReadAsStringAsync(cancellationToken);
            var parsed = JsonSerializer.Deserialize<TaxJarNexusRegionsResponse>(nexusBody, JsonOptions);
            var regions = parsed?.Regions ?? [];

            details["NexusRegionCount"] = regions.Count.ToString(CultureInfo.InvariantCulture);

            if (regions.Count > 0)
            {
                var labels = regions
                    .Select(r =>
                    {
                        var country = NullIfWhiteSpace(r.CountryCode) ?? NullIfWhiteSpace(r.Country);
                        var region = NullIfWhiteSpace(r.RegionCode) ?? NullIfWhiteSpace(r.Region);
                        return country != null && region != null ? $"{country}-{region}" : country ?? region;
                    })
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(l => l, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (labels.Count > 0)
                {
                    details["NexusRegions"] = string.Join(", ", labels);
                }
            }
            else
            {
                details["Warning"] = "No nexus regions are configured in TaxJar. TaxJar will return 0 tax until at least one nexus region is configured.";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Unable to retrieve TaxJar nexus regions during validation.");
        }
    }

    private static string GetBaseUrl(TaxJarConfig config)
        => config.UseProduction ? ProductionBaseUrl : SandboxBaseUrl;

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
                PooledConnectionLifetime = TimeSpan.FromMinutes(10)
            })
            {
                Timeout = TimeSpan.FromSeconds(30)
            };

            return _fallbackHttpClient;
        }
    }

    private static HttpRequestMessage CreateRequestMessage(TaxJarConfig config, HttpMethod method, string url)
    {
        var httpRequest = new HttpRequestMessage(method, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiToken);
        httpRequest.Headers.TryAddWithoutValidation(ApiVersionHeaderName, ApiVersionHeaderValue);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return httpRequest;
    }

    private static OriginAddressSnapshot ResolveOriginAddress(TaxJarConfig config, Address? requestOrigin)
    {
        if (requestOrigin != null && !string.IsNullOrWhiteSpace(requestOrigin.CountryCode))
        {
            return new OriginAddressSnapshot(
                Country: requestOrigin.CountryCode.Trim().ToUpperInvariant(),
                State: NullIfWhiteSpace(requestOrigin.CountyState?.RegionCode)?.ToUpperInvariant(),
                Zip: NullIfWhiteSpace(requestOrigin.PostalCode),
                City: NullIfWhiteSpace(requestOrigin.TownCity),
                Street: NullIfWhiteSpace(requestOrigin.AddressOne));
        }

        return new OriginAddressSnapshot(
            Country: config.FromCountry,
            State: config.FromState,
            Zip: config.FromZip,
            City: config.FromCity,
            Street: config.FromStreet);
    }

    private static string? ResolveExemptionType(TaxCalculationRequest request)
    {
        if (request.ExtendedData != null &&
            request.ExtendedData.TryGetValue(ExemptionTypeExtendedDataKey, out var explicitType))
        {
            var trimmed = NullIfWhiteSpace(explicitType);
            if (trimmed != null && ValidExemptionTypes.Contains(trimmed))
            {
                return trimmed.ToLowerInvariant();
            }
        }

        return request.IsTaxExempt ? "other" : null;
    }

    private TaxCalculationResult MapTaxResult(
        TaxCalculationRequest request,
        TaxJarTaxResult tax,
        string currencyCode,
        Dictionary<int, decimal> submittedUnitPricesByIndex,
        bool enableLogging)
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
                var lineTaxCollectable = ResolveLineTaxCollectable(breakdownLine);
                taxAmount = _currencyService.Round(lineTaxCollectable, currencyCode);
                taxRate = ResolveLineTaxRatePercent(breakdownLine, lineTaxCollectable);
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
            var shippingTaxCollectable = ResolveShippingTaxCollectable(tax.Breakdown.Shipping);
            shippingTax = _currencyService.Round(shippingTaxCollectable, currencyCode);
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
        if (enableLogging && totalTax != lineAndShippingSum)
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
            isEstimated: false);
    }

    private static decimal ResolveLineTaxCollectable(TaxJarLineItemBreakdown line)
    {
        if (line.TaxCollectable > 0m)
        {
            return line.TaxCollectable;
        }

        if (line.CountryTaxCollectable > 0m)
        {
            return line.CountryTaxCollectable;
        }

        var canadianSum = line.Gst + line.Pst + line.Qst;
        return canadianSum > 0m ? canadianSum : line.TaxCollectable;
    }

    private static decimal ResolveShippingTaxCollectable(TaxJarShippingBreakdown shipping)
    {
        if (shipping.TaxCollectable > 0m)
        {
            return shipping.TaxCollectable;
        }

        if (shipping.CountryTaxCollectable > 0m)
        {
            return shipping.CountryTaxCollectable;
        }

        var canadianSum = shipping.Gst + shipping.Pst + shipping.Qst;
        return canadianSum > 0m ? canadianSum : shipping.TaxCollectable;
    }

    private static decimal ResolveLineTaxRatePercent(TaxJarLineItemBreakdown line, decimal lineTaxCollectable)
    {
        if (line.CombinedTaxRate > 0m)
        {
            return Math.Round(line.CombinedTaxRate * 100m, 4);
        }

        if (line.CountryTaxRate > 0m)
        {
            return Math.Round(line.CountryTaxRate * 100m, 4);
        }

        var canadianRate = line.GstTaxRate + line.PstTaxRate + line.QstTaxRate;
        if (canadianRate > 0m)
        {
            return Math.Round(canadianRate * 100m, 4);
        }

        if (line.TaxableAmount > 0m && lineTaxCollectable > 0m)
        {
            return Math.Round(lineTaxCollectable / line.TaxableAmount * 100m, 4);
        }

        return 0m;
    }

    internal static string? FormatTaxJarTransactionId(string? rawId)
    {
        var trimmed = NullIfWhiteSpace(rawId);
        if (trimmed == null)
        {
            return null;
        }

        // Per TaxJar API v2 documentation, transaction_id values must not contain periods.
        return trimmed.Replace('.', '-');
    }

    private static string? FormatJurisdiction(
        TaxJarJurisdictions? jurisdictions,
        Address? fallbackAddress)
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

    private static string FormatErrorMessage(HttpResponseMessage response, string responseBody)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAfter = response.Headers.RetryAfter?.Delta?.TotalSeconds is double seconds
                ? $" Retry after {Math.Ceiling(seconds).ToString(CultureInfo.InvariantCulture)}s."
                : string.Empty;
            return $"TaxJar API rate limit exceeded (429 Too Many Requests).{retryAfter}";
        }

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

        return $"TaxJar API error ({(int)response.StatusCode} {response.StatusCode})";
    }

    private static string NormalizeCurrencyCode(string? currencyCode)
        => string.IsNullOrWhiteSpace(currencyCode) ? "USD" : currencyCode.Trim().ToUpperInvariant();

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ResolveMappedTaxCode(TaxJarConfig config, Guid? taxGroupId)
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

    private sealed record OriginAddressSnapshot(
        string Country,
        string? State,
        string? Zip,
        string? City,
        string? Street);

    private sealed record TaxJarConfig(
        string ApiToken,
        bool UseProduction,
        string FromCountry,
        string? FromState,
        string? FromZip,
        string? FromCity,
        string? FromStreet,
        string? DefaultTaxCode,
        bool RecordTransactions,
        bool EnableLogging,
        IReadOnlyDictionary<string, string> TaxGroupMappings);
}
