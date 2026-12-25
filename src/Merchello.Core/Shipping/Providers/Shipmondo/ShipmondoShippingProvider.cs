using System.Globalization;
using System.Text.Json;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Shipmondo.Models;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Shipping.Providers.Shipmondo;

/// <summary>
/// Shipmondo multi-carrier shipping provider with real-time rate quotes via Shipmondo API v3.
/// </summary>
public class ShipmondoShippingProvider(
    IOptions<MerchelloSettings> settings,
    IExchangeRateCache exchangeRateCache,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : ShippingProviderBase(currencyService), IDisposable
{
    private const decimal FallbackTotalWeightKg = 0.5m;

    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IExchangeRateCache _exchangeRateCache = exchangeRateCache;
    private readonly ICurrencyService _currencyService = currencyService;
    private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;
    private readonly Lock _configLock = new();

    private volatile ShipmondoConfig? _config;
    private int _disposed;

    /// <inheritdoc />
    public override ShippingProviderMetadata Metadata => CreateMetadata(_config?.IncludeVat ?? false);

    private static ShippingProviderMetadata CreateMetadata(bool includeVat) => new()
    {
        Key = "shipmondo",
        DisplayName = "Shipmondo",
        Icon = Constants.ShippingProviders.Icons.Truck,
        IconSvg = ProviderBrandLogoCatalog.Shipmondo,
        Description = "Multi-carrier real-time shipping rates via Shipmondo API v3 (GLS, PostNord, DAO, Bring, DHL, and more)",
        SupportsRealTimeRates = true,
        SupportsTracking = true,
        SupportsLabelGeneration = false,
        SupportsDeliveryDateSelection = false,
        SupportsInternational = true,
        RequiresFullAddress = true,
        RatesIncludeTax = includeVat,
        SetupInstructions = """
            ## Shipmondo API Setup Instructions

            ### 1. Create a Shipmondo Account

            1. Go to [shipmondo.com](https://shipmondo.com) and create a production or sandbox account
            2. Enable the carriers and shipping agreements you wish to quote (e.g., GLS, PostNord, DAO, Bring, DHL)

            ### 2. Generate API Credentials

            1. Log into Shipmondo and go to **Settings → API → Access**
            2. Copy your **API User** and **API Key**

            ### 3. Configure Settings

            - **Environment**: Choose **Sandbox (Testing)** (`sandbox.shipmondo.com`) or **Production (Live)** (`app.shipmondo.com`)
            - **Carrier Codes**: Optionally restrict returned quotes to specific Shipmondo carrier codes (comma-separated, e.g., `gls,pdk,dao,bring,dhl,ups` — note Shipmondo uses `pdk`/`pse`/`pno` for PostNord Denmark/Sweden/Norway)
            - **Include VAT in Rates**: Leave unchecked (recommended) so Merchello receives tax-exclusive net rates (`price_before_vat`) and calculates shipping tax consistently (`RatesIncludeTax = false`). When enabled, Shipmondo's VAT-inclusive `price` is used and `RatesIncludeTax` is automatically set to `true` so Merchello does not double-tax shipping.

            ### 4. Agreement & Product Discovery Notes

            - `POST /api/public/v3/quotes/list` returns live estimate quotes under Shipmondo's freight agreements
            - Available services per route are discovered dynamically via `GET /api/public/v3/products` when configured
            """,
        ConfigCapabilities = new ProviderConfigCapabilities
        {
            HasLocationBasedCosts = false,
            HasWeightTiers = false,
            UsesLiveRates = true,
            RequiresGlobalConfig = true
        }
    };

    private static readonly IReadOnlyList<ShippingServiceType> SupportedServiceTypes =
    [
        new ShippingServiceType { Code = "gls:GLSDK_HD", DisplayName = "GLS HomeDelivery", ProviderKey = "shipmondo" },
        new ShippingServiceType { Code = "gls:GLSDK_SD", DisplayName = "GLS ShopDelivery", ProviderKey = "shipmondo" },
        new ShippingServiceType { Code = "gls:GLSDK_BP", DisplayName = "GLS BusinessParcel", ProviderKey = "shipmondo" },
        new ShippingServiceType { Code = "pdk:PDK_MC", DisplayName = "PostNord MyPack Collect (DK)", ProviderKey = "shipmondo" },
        new ShippingServiceType { Code = "pdk:PDK_MH", DisplayName = "PostNord MyPack Home (DK)", ProviderKey = "shipmondo" },
        new ShippingServiceType { Code = "pse:PSE_MC", DisplayName = "PostNord MyPack Collect (SE)", ProviderKey = "shipmondo" },
        new ShippingServiceType { Code = "pno:PNO_MC", DisplayName = "PostNord MyPack Collect (NO)", ProviderKey = "shipmondo" },
        new ShippingServiceType { Code = "dao:DAO_DIRECT", DisplayName = "DAO Direct", ProviderKey = "shipmondo" },
        new ShippingServiceType { Code = "dao:DAO_SHOP", DisplayName = "DAO Pakkeshop", ProviderKey = "shipmondo" },
        new ShippingServiceType { Code = "bring:BRING_PP", DisplayName = "Bring PickUp Parcel", ProviderKey = "shipmondo" },
        new ShippingServiceType { Code = "bring:BRING_HD", DisplayName = "Bring Home Delivery", ProviderKey = "shipmondo" },
        new ShippingServiceType { Code = "dhl:DHLEX_EXP", DisplayName = "DHL Express Worldwide", ProviderKey = "shipmondo" },
        new ShippingServiceType { Code = "ups:UPS_STD", DisplayName = "UPS Standard", ProviderKey = "shipmondo" }
    ];

    private static readonly Dictionary<string, ShippingServiceType> ServiceTypeLookup =
        SupportedServiceTypes.ToDictionary(st => st.Code, StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public override ValueTask<IReadOnlyList<ShippingServiceType>> GetSupportedServiceTypesAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult(SupportedServiceTypes);
    }

    /// <inheritdoc />
    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.ApiUser,
                Label = "API User",
                Description = "Your Shipmondo API User from Settings → API → Access",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.ApiKey,
                Label = "API Key",
                Description = "Your Shipmondo API Key from Settings → API → Access",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.Environment,
                Label = "Environment",
                Description = "Use Sandbox for testing, Production for live rates",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = true,
                DefaultValue = Constants.ShippingProviders.Environments.Sandbox,
                Options =
                [
                    new SelectOption { Value = Constants.ShippingProviders.Environments.Sandbox, Label = "Sandbox (Testing)" },
                    new SelectOption { Value = Constants.ShippingProviders.Environments.Production, Label = "Production (Live)" }
                ]
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.CarrierCodes,
                Label = "Carrier Codes (Optional)",
                Description = "Optional comma-separated Shipmondo carrier codes to include (e.g., gls,pdk,dao,bring,dhl,ups)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "gls,pdk,dao,bring,dhl"
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.IncludeVat,
                Label = "Include VAT in Rates",
                Description = "Uses tax-exclusive price_before_vat when disabled (recommended) or VAT-inclusive price when enabled",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
            }
        ]);
    }

    /// <inheritdoc />
    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetMethodConfigFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.Name,
                Label = "Method Name",
                Description = "Display name shown to customers (optional, defaults to carrier quote description)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "e.g., GLS HomeDelivery"
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.Markup,
                Label = "Markup %",
                Description = "Percentage to add to Shipmondo rates (e.g., 10 for 10%)",
                FieldType = ConfigurationFieldType.Percentage,
                IsRequired = false,
                DefaultValue = "0"
            }
        ]);
    }

    /// <inheritdoc />
    public override async ValueTask ConfigureAsync(
        ShippingProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);

        ShipmondoConfig? newConfig = null;

        if (!string.IsNullOrWhiteSpace(configuration?.SettingsJson))
        {
            try
            {
                var settings = ParseSettings(configuration.SettingsJson);
                if (settings != null)
                {
                    var apiUser = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ApiUser)?.Trim();
                    var apiKey = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ApiKey);
                    var environment = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.Environment)?.Trim()
                        ?? Constants.ShippingProviders.Environments.Sandbox;

                    if (!string.IsNullOrWhiteSpace(apiUser) && !string.IsNullOrWhiteSpace(apiKey))
                    {
                        var includeVat = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.IncludeVat)
                            ?.Equals("true", StringComparison.OrdinalIgnoreCase) ?? false;

                        var carrierCodesFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var carrierCodesRaw = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.CarrierCodes);
                        if (!string.IsNullOrWhiteSpace(carrierCodesRaw))
                        {
                            carrierCodesFilter = carrierCodesRaw
                                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                .Where(c => !string.IsNullOrWhiteSpace(c))
                                .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        }

                        var useSandbox = environment.Equals(
                            Constants.ShippingProviders.Environments.Sandbox,
                            StringComparison.OrdinalIgnoreCase);

                        var apiClient = _httpClientFactory != null
                            ? new ShipmondoApiClient(_httpClientFactory.CreateClient("Shipmondo"), apiUser, apiKey, useSandbox)
                            : new ShipmondoApiClient(apiUser, apiKey, useSandbox);

                        newConfig = new ShipmondoConfig(apiClient, carrierCodesFilter, includeVat);
                    }
                }
            }
            catch (JsonException)
            {
                newConfig = null;
            }
        }

        ReplaceConfig(newConfig);
    }

    /// <inheritdoc />
    public override bool IsAvailableFor(ShippingQuoteRequest request)
    {
        var config = _config;
        if (request.IsEstimateMode || config == null)
        {
            return false;
        }

        return request.Items.Any(i => i.IsShippable && (i.TotalWeightKg ?? 0) > 0)
            || request.Packages.Any(p => p.WeightKg > 0);
    }

    /// <inheritdoc />
    public override async Task<ShippingRateQuote?> GetRatesAsync(
        ShippingQuoteRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailableFor(request))
        {
            return null;
        }

        var config = _config;
        if (config == null)
        {
            var unconfiguredMetadata = CreateMetadata(includeVat: false);
            return new ShippingRateQuote
            {
                ProviderKey = unconfiguredMetadata.Key,
                ProviderName = unconfiguredMetadata.DisplayName,
                Metadata = unconfiguredMetadata,
                ServiceLevels = [],
                Errors = ["Shipmondo provider is not configured. Please add API credentials."]
            };
        }

        var metadata = CreateMetadata(config.IncludeVat);

        try
        {
            var storeCurrency = _storeSettingsService != null
                ? (await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode
                : _settings.StoreCurrencyCode;

            var requestCurrency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
                ? request.CurrencyCode.Trim().ToUpperInvariant()
                : (!string.IsNullOrWhiteSpace(storeCurrency)
                    ? storeCurrency.Trim().ToUpperInvariant()
                    : "DKK");

            List<string> errors = [];

            var quoteRequest = new ShipmondoQuoteListRequest
            {
                Sender = BuildSenderAddress(request.OriginAddress),
                Receiver = BuildReceiverAddress(request.DestinationAddress, request),
                Parcels = BuildParcels(request)
            };

            var response = await config.ApiClient.GetQuotesAsync(quoteRequest, cancellationToken);

            if (response.Errors.Count > 0)
            {
                return new ShippingRateQuote
                {
                    ProviderKey = metadata.Key,
                    ProviderName = metadata.DisplayName,
                    Metadata = metadata,
                    ServiceLevels = [],
                    Errors = response.Errors,
                    Outage = response.Outage
                };
            }

            Dictionary<string, ShippingServiceLevel> serviceLevelsByCode = new(StringComparer.OrdinalIgnoreCase);
            var rateLookup = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);
            var missingCurrencyErrors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var quote in response.Quotes)
            {
                if (string.IsNullOrWhiteSpace(quote.CarrierCode) || string.IsNullOrWhiteSpace(quote.ProductCode))
                {
                    continue;
                }

                var carrierCode = quote.CarrierCode.Trim();
                var productCode = quote.ProductCode.Trim();

                if (config.CarrierCodesFilter.Count > 0 && !config.CarrierCodesFilter.Contains(carrierCode))
                {
                    continue;
                }

                var selectedPrice = config.IncludeVat
                    ? (quote.Price ?? quote.PriceBeforeVat)
                    : (quote.PriceBeforeVat ?? quote.Price);

                if (!selectedPrice.HasValue || selectedPrice.Value < 0m)
                {
                    continue;
                }

                var totalCost = selectedPrice.Value;
                var quoteCurrency = !string.IsNullOrWhiteSpace(quote.CurrencyCode)
                    ? quote.CurrencyCode.Trim().ToUpperInvariant()
                    : (!string.IsNullOrWhiteSpace(quote.Currency)
                        ? quote.Currency.Trim().ToUpperInvariant()
                        : "DKK");

                if (!string.Equals(quoteCurrency, requestCurrency, StringComparison.OrdinalIgnoreCase))
                {
                    if (!rateLookup.TryGetValue(quoteCurrency, out var conversionRate))
                    {
                        conversionRate = await _exchangeRateCache.GetRateAsync(
                            quoteCurrency,
                            requestCurrency,
                            cancellationToken);
                        rateLookup[quoteCurrency] = conversionRate;
                    }

                    if (!conversionRate.HasValue || conversionRate.Value <= 0m)
                    {
                        if (missingCurrencyErrors.Add(quoteCurrency))
                        {
                            errors.Add(
                                $"No exchange rate available to convert Shipmondo rates from {quoteCurrency} to {requestCurrency}.");
                        }

                        continue;
                    }

                    totalCost = _currencyService.Round(totalCost * conversionRate.Value, requestCurrency);
                }
                else
                {
                    totalCost = _currencyService.Round(totalCost, requestCurrency);
                }

                var serviceCode = $"{carrierCode}:{productCode}";
                var serviceName = !string.IsNullOrWhiteSpace(quote.Description)
                    ? quote.Description.Trim()
                    : (!string.IsNullOrWhiteSpace(quote.ProductName)
                        ? quote.ProductName.Trim()
                        : $"{carrierCode.ToUpperInvariant()} {productCode}");

                var serviceType = ServiceTypeLookup.GetValueOrDefault(serviceCode) ?? new ShippingServiceType
                {
                    Code = serviceCode,
                    DisplayName = serviceName,
                    ProviderKey = metadata.Key
                };

                var extendedProperties = new Dictionary<string, string>
                {
                    ["carrierCode"] = carrierCode,
                    ["productCode"] = productCode
                };

                if (!string.IsNullOrWhiteSpace(quote.ServiceCodes))
                {
                    extendedProperties["serviceCodes"] = quote.ServiceCodes.Trim();
                }

                var trackingUrlTemplate = ResolveTrackingUrlTemplate(carrierCode);
                if (!string.IsNullOrWhiteSpace(trackingUrlTemplate))
                {
                    extendedProperties["trackingUrlTemplate"] = trackingUrlTemplate;
                }

                var candidate = new ShippingServiceLevel
                {
                    ServiceCode = serviceCode,
                    ServiceName = serviceName,
                    TotalCost = totalCost,
                    CurrencyCode = requestCurrency,
                    ServiceType = serviceType,
                    ExtendedProperties = extendedProperties
                };

                // Keep cheapest quote if Shipmondo returns duplicate entries for the same carrier:product
                if (!serviceLevelsByCode.TryGetValue(serviceCode, out var existing) ||
                    candidate.TotalCost < existing.TotalCost)
                {
                    serviceLevelsByCode[serviceCode] = candidate;
                }
            }

            var serviceLevels = serviceLevelsByCode.Values
                .OrderBy(s => s.TotalCost)
                .ThenBy(s => s.ServiceCode, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new ShippingRateQuote
            {
                ProviderKey = metadata.Key,
                ProviderName = metadata.DisplayName,
                Metadata = metadata,
                ServiceLevels = serviceLevels,
                Errors = errors
            };
        }
        catch (HttpRequestException ex)
        {
            return new ShippingRateQuote
            {
                ProviderKey = metadata.Key,
                ProviderName = metadata.DisplayName,
                Metadata = metadata,
                ServiceLevels = [],
                Errors = [$"Shipmondo API error: {ex.Message}"],
                Outage = CarrierFailure.ReadOutage(ex)
            };
        }
        catch (Exception ex)
        {
            return new ShippingRateQuote
            {
                ProviderKey = metadata.Key,
                ProviderName = metadata.DisplayName,
                Metadata = metadata,
                ServiceLevels = [],
                Errors = [$"Error getting Shipmondo rates: {ex.Message}"],
                Outage = CarrierFailure.ReadOutage(ex)
            };
        }
    }

    /// <inheritdoc />
    public override async Task<ShippingRateQuote?> GetRatesForServicesAsync(
        ShippingQuoteRequest request,
        IReadOnlyList<string> serviceTypes,
        IReadOnlyList<ShippingOptionSnapshot> shippingOptions,
        CancellationToken cancellationToken = default)
    {
        var quote = await GetRatesAsync(request, cancellationToken);
        if (quote == null)
        {
            return null;
        }

        var optionsByServiceType = shippingOptions
            .Where(o => !string.IsNullOrEmpty(o.ServiceType))
            .GroupBy(o => o.ServiceType!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var serviceTypeSet = new HashSet<string>(serviceTypes, StringComparer.OrdinalIgnoreCase);
        List<ShippingServiceLevel> filteredLevels = [];

        foreach (var sl in quote.ServiceLevels)
        {
            var serviceCode = sl.ServiceType?.Code ?? sl.ServiceCode;
            if (string.IsNullOrEmpty(serviceCode) || !serviceTypeSet.Contains(serviceCode))
            {
                continue;
            }

            var totalCost = sl.TotalCost;
            var serviceName = sl.ServiceName;
            var extendedProps = sl.ExtendedProperties != null
                ? new Dictionary<string, string>(sl.ExtendedProperties)
                : new Dictionary<string, string>();

            if (optionsByServiceType.TryGetValue(serviceCode, out var option))
            {
                var markup = GetMarkupFromSettings(option.ProviderSettings);
                if (markup != 0m)
                {
                    totalCost = Math.Max(0m, sl.TotalCost * (1m + markup / 100m));
                    totalCost = _currencyService.Round(totalCost, sl.CurrencyCode);
                }

                if (!string.IsNullOrEmpty(option.Name))
                {
                    serviceName = option.Name;
                }

                var optionId = option.Id.ToString();
                extendedProps["ShippingOptionId"] = optionId;
                extendedProps["shippingOptionId"] = optionId;
            }

            filteredLevels.Add(new ShippingServiceLevel
            {
                ServiceCode = sl.ServiceCode,
                ServiceName = serviceName,
                TotalCost = totalCost,
                CurrencyCode = sl.CurrencyCode,
                TransitTime = sl.TransitTime,
                EstimatedDeliveryDate = sl.EstimatedDeliveryDate,
                Description = sl.Description,
                ServiceType = sl.ServiceType,
                ExtendedProperties = extendedProps
            });
        }

        filteredLevels = filteredLevels.OrderBy(s => s.TotalCost).ToList();

        return new ShippingRateQuote
        {
            ProviderKey = quote.ProviderKey,
            ProviderName = quote.ProviderName,
            ServiceLevels = filteredLevels,
            Metadata = quote.Metadata,
            IsFallbackRate = quote.IsFallbackRate,
            FallbackReason = quote.FallbackReason,
            Errors = quote.Errors,
            Outage = quote.Outage
        };
    }

    /// <inheritdoc />
    public override async Task<IReadOnlyList<ShippingServiceType>?> GetAvailableServicesAsync(
        string originCountryCode,
        string originPostalCode,
        string destinationCountryCode,
        string? destinationPostalCode = null,
        CancellationToken cancellationToken = default)
    {
        var config = _config;
        if (config != null &&
            !string.IsNullOrWhiteSpace(originCountryCode) &&
            !string.IsNullOrWhiteSpace(destinationCountryCode))
        {
            try
            {
                var products = await config.ApiClient.GetProductsAsync(
                    originCountryCode,
                    destinationCountryCode,
                    cancellationToken);

                if (products is { Count: > 0 })
                {
                    Dictionary<string, ShippingServiceType> discovered = new(StringComparer.OrdinalIgnoreCase);

                    foreach (var product in products)
                    {
                        if (product.Available == false ||
                            string.IsNullOrWhiteSpace(product.Code) ||
                            string.IsNullOrWhiteSpace(product.Carrier?.Code))
                        {
                            continue;
                        }

                        var carrierCode = product.Carrier.Code.Trim();
                        var productCode = product.Code.Trim();

                        if (config.CarrierCodesFilter.Count > 0 && !config.CarrierCodesFilter.Contains(carrierCode))
                        {
                            continue;
                        }

                        var serviceCode = $"{carrierCode}:{productCode}";
                        if (discovered.ContainsKey(serviceCode))
                        {
                            continue;
                        }

                        var known = ServiceTypeLookup.GetValueOrDefault(serviceCode);
                        var carrierDisplay = !string.IsNullOrWhiteSpace(product.Carrier.Name)
                            ? product.Carrier.Name.Trim()
                            : carrierCode.ToUpperInvariant();
                        var productDisplay = !string.IsNullOrWhiteSpace(product.Name)
                            ? product.Name.Trim()
                            : productCode;

                        discovered[serviceCode] = known ?? new ShippingServiceType
                        {
                            Code = serviceCode,
                            DisplayName = $"{carrierDisplay} {productDisplay}",
                            ProviderKey = "shipmondo"
                        };
                    }

                    if (discovered.Count > 0)
                    {
                        return discovered.Values.ToList();
                    }
                }
            }
            catch (HttpRequestException)
            {
                // Fall back to static supported service types on network failure
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Fall back to static supported service types on HTTP timeout
            }
        }

        return SupportedServiceTypes;
    }

    /// <inheritdoc />
    public override async Task<ShippingRateQuote?> GetRatesForAllServicesAsync(
        ShippingQuoteRequest request,
        WarehouseProviderConfig warehouseConfig,
        CancellationToken cancellationToken = default)
    {
        var quote = await GetRatesAsync(request, cancellationToken);
        if (quote == null)
        {
            return null;
        }

        List<ShippingServiceLevel> filteredLevels = [];

        foreach (var sl in quote.ServiceLevels)
        {
            var serviceCode = sl.ServiceType?.Code ?? sl.ServiceCode;

            if (warehouseConfig.IsServiceExcluded(serviceCode))
            {
                continue;
            }

            var markupPercent = warehouseConfig.GetMarkupForService(serviceCode);
            var totalCost = sl.TotalCost;

            if (markupPercent != 0m)
            {
                totalCost = Math.Max(0m, sl.TotalCost * (1m + (markupPercent / 100m)));
                totalCost = _currencyService.Round(totalCost, sl.CurrencyCode);
            }

            filteredLevels.Add(new ShippingServiceLevel
            {
                ServiceCode = sl.ServiceCode,
                ServiceName = sl.ServiceName,
                TotalCost = totalCost,
                CurrencyCode = sl.CurrencyCode,
                TransitTime = sl.TransitTime,
                EstimatedDeliveryDate = sl.EstimatedDeliveryDate,
                Description = sl.Description,
                ServiceType = sl.ServiceType,
                ExtendedProperties = sl.ExtendedProperties
            });
        }

        filteredLevels = filteredLevels.OrderBy(s => s.TotalCost).ToList();

        return new ShippingRateQuote
        {
            ProviderKey = quote.ProviderKey,
            ProviderName = quote.ProviderName,
            ServiceLevels = filteredLevels,
            Metadata = quote.Metadata,
            IsFallbackRate = quote.IsFallbackRate,
            FallbackReason = quote.FallbackReason,
            Errors = quote.Errors,
            Outage = quote.Outage
        };
    }

    private static string? ResolveTrackingUrlTemplate(string carrierCode)
    {
        return carrierCode.Trim().ToLowerInvariant() switch
        {
            "gls" => "https://gls-group.com/GROUP/en/parcel-tracking?match={trackingNumber}",
            "pdk" or "pse" or "pno" or "pfi" or "postnord" => "https://tracking.postnord.com/tracking.html?id={trackingNumber}",
            "dao" => "https://www.dao.as/privat/find-din-pakke?stregkode={trackingNumber}",
            "bring" => "https://tracking.bring.com/tracking/{trackingNumber}",
            "dhl" or "dhl_express" or "dhl_freight" => "https://www.dhl.com/en/express/tracking.html?AWB={trackingNumber}",
            "ups" => "https://www.ups.com/track?tracknum={trackingNumber}",
            "fedex" => "https://www.fedex.com/fedextrack/?trknbr={trackingNumber}",
            "dpd" => "https://tracking.dpd.de/parcelstatus?query={trackingNumber}",
            "bpost" => "https://track.bpost.cloud/btr/web/#/search?itemCode={trackingNumber}",
            "df" or "danske_fragtmaend" => "https://www.fragt.dk/track-and-trace/?id={trackingNumber}",
            _ => null
        };
    }

    private static ShipmondoAddress BuildSenderAddress(Address? origin)
    {
        return new ShipmondoAddress
        {
            Address1 = TrimOrEmpty(origin?.AddressOne),
            Address2 = TrimOrNull(origin?.AddressTwo),
            ZipCode = TrimOrEmpty(origin?.PostalCode),
            City = TrimOrEmpty(origin?.TownCity),
            CountryCode = !string.IsNullOrWhiteSpace(origin?.CountryCode)
                ? origin.CountryCode.Trim().ToUpperInvariant()
                : "DK"
        };
    }

    private static ShipmondoAddress BuildReceiverAddress(Address? destination, ShippingQuoteRequest request)
    {
        var countryCode = !string.IsNullOrWhiteSpace(destination?.CountryCode)
            ? destination.CountryCode
            : request.CountryCode;

        return new ShipmondoAddress
        {
            Address1 = TrimOrEmpty(destination?.AddressOne),
            Address2 = TrimOrNull(destination?.AddressTwo),
            ZipCode = TrimOrEmpty(destination?.PostalCode ?? request.PostalCode),
            City = TrimOrEmpty(destination?.TownCity ?? request.City),
            CountryCode = countryCode?.Trim().ToUpperInvariant() ?? string.Empty
        };
    }

    private static List<ShipmondoParcel> BuildParcels(ShippingQuoteRequest request)
    {
        if (request.Packages.Count > 0)
        {
            return request.Packages.Select(pkg =>
            {
                var weightGrams = Math.Max(1, (int)Math.Ceiling(pkg.WeightKg * 1000m));
                var hasDimensions = pkg.LengthCm.HasValue && pkg.WidthCm.HasValue && pkg.HeightCm.HasValue
                    && pkg.LengthCm.Value > 0m && pkg.WidthCm.Value > 0m && pkg.HeightCm.Value > 0m;

                return new ShipmondoParcel
                {
                    Quantity = 1,
                    Weight = weightGrams,
                    Length = hasDimensions ? (int)Math.Ceiling(pkg.LengthCm!.Value) : null,
                    Width = hasDimensions ? (int)Math.Ceiling(pkg.WidthCm!.Value) : null,
                    Height = hasDimensions ? (int)Math.Ceiling(pkg.HeightCm!.Value) : null
                };
            }).ToList();
        }

        var totalWeightKg = request.Items
            .Where(i => i.IsShippable)
            .Sum(i => i.TotalWeightKg ?? 0m);

        var fallbackWeightKg = Math.Max(FallbackTotalWeightKg, totalWeightKg);

        return
        [
            new ShipmondoParcel
            {
                Quantity = 1,
                Weight = Math.Max(1, (int)Math.Ceiling(fallbackWeightKg * 1000m))
            }
        ];
    }

    private static string TrimOrEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();

    private static string? TrimOrNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static Dictionary<string, string>? ParseSettings(string settingsJson)
    {
        using var doc = JsonDocument.Parse(settingsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            result[prop.Name] = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                _ => prop.Value.GetRawText()
            };
        }

        return result;
    }

    private static decimal GetMarkupFromSettings(string? providerSettingsJson)
    {
        if (string.IsNullOrWhiteSpace(providerSettingsJson))
        {
            return 0m;
        }

        try
        {
            var settings = ParseSettings(providerSettingsJson);
            if (settings?.TryGetValue(Constants.ShippingProviders.ConfigKeys.Markup, out var markupStr) == true &&
                decimal.TryParse(markupStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var markup))
            {
                return markup;
            }
        }
        catch (JsonException)
        {
            // Invalid JSON, ignore
        }

        return 0m;
    }

    private void ReplaceConfig(ShipmondoConfig? newConfig)
    {
        ShipmondoConfig? previousConfig;
        lock (_configLock)
        {
            if (Volatile.Read(ref _disposed) != 0 && newConfig != null)
            {
                newConfig.ApiClient.Dispose();
                return;
            }

            previousConfig = _config;
            _config = newConfig;
        }

        previousConfig?.ApiClient.Dispose();
    }

    /// <summary>
    /// Disposes resources used by the provider.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes managed resources.
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (disposing)
        {
            ReplaceConfig(null);
        }
    }

    private sealed record ShipmondoConfig(
        ShipmondoApiClient ApiClient,
        IReadOnlySet<string> CarrierCodesFilter,
        bool IncludeVat);
}
