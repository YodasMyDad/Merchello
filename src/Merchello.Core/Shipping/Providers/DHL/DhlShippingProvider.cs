using System.Globalization;
using System.Text.Json;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.DHL.Models;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Shipping.Providers.DHL;

/// <summary>
/// DHL Express shipping provider with real-time rate quotes via the MyDHL API.
/// </summary>
public class DhlShippingProvider(
    IOptions<MerchelloSettings> settings,
    IExchangeRateCache exchangeRateCache,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : ShippingProviderBase(currencyService), IDisposable
{
    private const decimal DefaultPackageDimensionCm = 10m;
    private const decimal MinPackageWeightKg = 0.1m;
    private const decimal FallbackTotalWeightKg = 0.5m;
    private const string TrackingUrlTemplate = "https://www.dhl.com/en/express/tracking.html?AWB={trackingNumber}";

    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IExchangeRateCache _exchangeRateCache = exchangeRateCache;
    private readonly ICurrencyService _currencyService = currencyService;
    private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;
    private readonly Lock _clientLock = new();

    private volatile DhlApiClient? _apiClient;
    private int _disposed;

    /// <inheritdoc />
    public override ShippingProviderMetadata Metadata => new()
    {
        Key = "dhl",
        DisplayName = "DHL Express",
        Icon = Constants.ShippingProviders.Icons.Truck,
        IconSvg = ProviderBrandLogoCatalog.Dhl,
        Description = "Real-time DHL Express shipping rates via the MyDHL API",
        SupportsRealTimeRates = true,
        SupportsTracking = true,
        SupportsLabelGeneration = false,
        SupportsDeliveryDateSelection = false,
        SupportsInternational = true,
        RequiresFullAddress = true,
        RatesIncludeTax = false,
        SetupInstructions = """
            ## DHL Express MyDHL API Setup Instructions

            ### 1. Create a DHL Developer Account

            1. Go to [developer.dhl.com](https://developer.dhl.com) and sign in or register
            2. Create a new App and request access to **DHL Express - MyDHL API**
            3. Link your DHL Express Shipper Account Number during approval

            ### 2. Get Your Credentials

            Once your application is approved for sandbox or production, copy:
            - **API Key** (HTTP Basic username)
            - **API Secret** (HTTP Basic password)
            - **Account Number** (your 9-digit DHL Express Shipper Account Number)

            ### 3. Configure Settings

            - **Environment**: Start with **Sandbox (Testing)** before switching to **Production (Live)**
            - **Customs Declarable**: Enable for international dutiable/non-document shipments (automatically set to `false` on domestic routes)
            - **Planned Shipping Days Offset**: Days ahead of the quote timestamp to schedule collection (default `+1 day`, with `nextBusinessDay` rollover enabled)

            ### 4. Notes on Dimensions & Rates

            - MyDHL API v3.1+ requires package dimensions; packages without dimensions default to `10 x 10 x 10 cm`
            - When MyDHL returns a `totalPriceBreakdown` containing tax (`STTXA`), tax is automatically stripped so returned rates remain tax-exclusive (net) and never double-tax at checkout
            - Returned rates are converted automatically to your store currency when needed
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
        new ShippingServiceType { Code = "P", DisplayName = "DHL Express Worldwide", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "U", DisplayName = "DHL Express Worldwide (EU)", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "N", DisplayName = "DHL Express Domestic", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "K", DisplayName = "DHL Express 9:00", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "T", DisplayName = "DHL Express 12:00", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "Y", DisplayName = "DHL Express 12:00 Non-Doc", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "D", DisplayName = "DHL Express Worldwide (Doc)", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "W", DisplayName = "DHL Economy Select", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "1", DisplayName = "DHL Express Domestic 12:00", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "O", DisplayName = "DHL Express Domestic 10:30", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "I", DisplayName = "DHL Express Domestic 9:00", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "H", DisplayName = "DHL Economy Select (EU)", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "E", DisplayName = "DHL Express 9:00 (Non-Doc)", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "Q", DisplayName = "DHL Medical Express", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "7", DisplayName = "DHL Express Worldwide (B2C)", ProviderKey = "dhl" },
        new ShippingServiceType { Code = "8", DisplayName = "DHL Express Easy", ProviderKey = "dhl" }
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
                Key = Constants.ShippingProviders.ConfigKeys.ApiKey,
                Label = "API Key",
                Description = "Your DHL Express MyDHL API Key",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "apK..."
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.ApiSecret,
                Label = "API Secret",
                Description = "Your DHL Express MyDHL API Secret",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.AccountNumber,
                Label = "Account Number",
                Description = "Your DHL Express Shipper Account Number",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "123456789"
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
                Key = Constants.ShippingProviders.ConfigKeys.IsCustomsDeclarable,
                Label = "Customs Declarable",
                Description = "Enable when shipments generally contain dutiable/non-document goods requiring customs declaration",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.PlannedShippingDaysOffset,
                Label = "Planned Shipping Days Offset",
                Description = "Number of days ahead of today to use as the planned shipping date",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "1",
                Options =
                [
                    new SelectOption { Value = "0", Label = "Same day (0 days)" },
                    new SelectOption { Value = "1", Label = "Next day (+1 day)" },
                    new SelectOption { Value = "2", Label = "+2 days" },
                    new SelectOption { Value = "3", Label = "+3 days" }
                ]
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
                Description = "Display name shown to customers (optional, defaults to service type name)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "e.g., DHL Express Worldwide"
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.Markup,
                Label = "Markup %",
                Description = "Percentage to add to DHL Express rates (e.g., 10 for 10%)",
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

        DhlApiClient? newClient = null;

        if (!string.IsNullOrWhiteSpace(configuration?.SettingsJson))
        {
            try
            {
                var settings = ParseSettings(configuration.SettingsJson);
                if (settings != null)
                {
                    var apiKey = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ApiKey)?.Trim();
                    var apiSecret = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ApiSecret);
                    var accountNumber = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.AccountNumber)?.Trim();
                    var environment = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.Environment)?.Trim()
                        ?? Constants.ShippingProviders.Environments.Sandbox;
                    var isCustomsDeclarable = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.IsCustomsDeclarable)
                        ?.Equals("true", StringComparison.OrdinalIgnoreCase) ?? false;

                    var plannedDaysOffset = 1;
                    if (settings.TryGetValue(Constants.ShippingProviders.ConfigKeys.PlannedShippingDaysOffset, out var offsetStr) &&
                        int.TryParse(offsetStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedOffset))
                    {
                        plannedDaysOffset = Math.Clamp(parsedOffset, 0, 3);
                    }

                    if (!string.IsNullOrWhiteSpace(apiKey) &&
                        !string.IsNullOrWhiteSpace(apiSecret) &&
                        !string.IsNullOrWhiteSpace(accountNumber))
                    {
                        var useSandbox = environment.Equals(
                            Constants.ShippingProviders.Environments.Sandbox,
                            StringComparison.OrdinalIgnoreCase);

                        newClient = _httpClientFactory != null
                            ? new DhlApiClient(
                                _httpClientFactory.CreateClient("DHL"),
                                apiKey,
                                apiSecret,
                                accountNumber,
                                useSandbox,
                                isCustomsDeclarable,
                                plannedDaysOffset)
                            : new DhlApiClient(
                                apiKey,
                                apiSecret,
                                accountNumber,
                                useSandbox,
                                isCustomsDeclarable,
                                plannedDaysOffset);
                    }
                }
            }
            catch (JsonException)
            {
                newClient = null;
            }
        }

        ReplaceApiClient(newClient);
    }

    /// <inheritdoc />
    public override bool IsAvailableFor(ShippingQuoteRequest request)
    {
        var apiClient = _apiClient;
        if (request.IsEstimateMode || apiClient == null)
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

        var apiClient = _apiClient;
        if (apiClient == null)
        {
            return new ShippingRateQuote
            {
                ProviderKey = Metadata.Key,
                ProviderName = Metadata.DisplayName,
                Metadata = Metadata,
                ServiceLevels = [],
                Errors = ["DHL Express provider is not configured. Please add API credentials."]
            };
        }

        try
        {
            var storeCurrency = _storeSettingsService != null
                ? (await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode
                : _settings.StoreCurrencyCode;

            var requestCurrency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
                ? request.CurrencyCode.Trim().ToUpperInvariant()
                : (!string.IsNullOrWhiteSpace(storeCurrency)
                    ? storeCurrency.Trim().ToUpperInvariant()
                    : "USD");

            List<string> errors = [];

            var shipper = BuildShipperAddress(request.OriginAddress);
            var receiver = BuildReceiverAddress(request.DestinationAddress, request);
            var packages = BuildPackages(request);

            var rateRequest = apiClient.BuildRateRequest(
                shipper,
                receiver,
                packages,
                declaredValue: request.ItemsSubtotal,
                currencyCode: requestCurrency);
            var response = await apiClient.GetRatesAsync(rateRequest, cancellationToken);

            if (response.Errors.Count > 0)
            {
                return new ShippingRateQuote
                {
                    ProviderKey = Metadata.Key,
                    ProviderName = Metadata.DisplayName,
                    Metadata = Metadata,
                    ServiceLevels = [],
                    Errors = response.Errors,
                    Outage = response.Outage
                };
            }

            Dictionary<string, ShippingServiceLevel> serviceLevelsByCode = new(StringComparer.OrdinalIgnoreCase);

            if (response.Products != null)
            {
                var rateLookup = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);
                var missingCurrencyErrors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var product in response.Products)
                {
                    if (string.IsNullOrWhiteSpace(product.ProductCode))
                    {
                        continue;
                    }

                    var selectedPrice = SelectBestPrice(product.TotalPrice, requestCurrency);
                    if (selectedPrice == null || selectedPrice.Price <= 0m)
                    {
                        continue;
                    }

                    var serviceCode = product.ProductCode.Trim();
                    var totalCost = ResolveTaxExclusivePrice(product, selectedPrice);
                    var carrierCurrency = !string.IsNullOrWhiteSpace(selectedPrice.PriceCurrency)
                        ? selectedPrice.PriceCurrency.Trim().ToUpperInvariant()
                        : requestCurrency;

                    if (!string.Equals(carrierCurrency, requestCurrency, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!rateLookup.TryGetValue(carrierCurrency, out var conversionRate))
                        {
                            conversionRate = await _exchangeRateCache.GetRateAsync(
                                carrierCurrency,
                                requestCurrency,
                                cancellationToken);
                            rateLookup[carrierCurrency] = conversionRate;
                        }

                        if (!conversionRate.HasValue || conversionRate.Value <= 0m)
                        {
                            if (missingCurrencyErrors.Add(carrierCurrency))
                            {
                                errors.Add(
                                    $"No exchange rate available to convert DHL Express rates from {carrierCurrency} to {requestCurrency}.");
                            }

                            continue;
                        }

                        totalCost = _currencyService.Round(totalCost * conversionRate.Value, requestCurrency);
                    }
                    else
                    {
                        totalCost = _currencyService.Round(totalCost, requestCurrency);
                    }

                    TimeSpan? transitTime = null;
                    if (product.DeliveryCapabilities?.TotalTransitDays is > 0)
                    {
                        transitTime = TimeSpan.FromDays(product.DeliveryCapabilities.TotalTransitDays.Value);
                    }

                    DateTime? estimatedDelivery = null;
                    if (!string.IsNullOrWhiteSpace(product.DeliveryCapabilities?.EstimatedDeliveryDateAndTime) &&
                        DateTime.TryParse(
                            product.DeliveryCapabilities.EstimatedDeliveryDateAndTime,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind,
                            out var parsedDate))
                    {
                        estimatedDelivery = parsedDate;
                    }
                    else if (transitTime.HasValue)
                    {
                        estimatedDelivery = DateTime.UtcNow.Date.AddDays(transitTime.Value.TotalDays);
                    }

                    var serviceType = ServiceTypeLookup.GetValueOrDefault(serviceCode);
                    var serviceName = serviceType?.DisplayName
                        ?? (!string.IsNullOrWhiteSpace(product.ProductName) ? product.ProductName.Trim() : serviceCode);

                    var candidate = new ShippingServiceLevel
                    {
                        ServiceCode = serviceCode,
                        ServiceName = serviceName,
                        TotalCost = totalCost,
                        CurrencyCode = requestCurrency,
                        TransitTime = transitTime,
                        EstimatedDeliveryDate = estimatedDelivery,
                        Description = BuildTransitDescription(product.DeliveryCapabilities, estimatedDelivery),
                        ServiceType = serviceType ?? new ShippingServiceType
                        {
                            Code = serviceCode,
                            DisplayName = serviceName,
                            ProviderKey = Metadata.Key
                        },
                        ExtendedProperties = new Dictionary<string, string>
                        {
                            ["trackingUrlTemplate"] = TrackingUrlTemplate
                        }
                    };

                    if (!serviceLevelsByCode.TryGetValue(serviceCode, out var existing) ||
                        candidate.TotalCost < existing.TotalCost)
                    {
                        serviceLevelsByCode[serviceCode] = candidate;
                    }
                }
            }

            var serviceLevels = serviceLevelsByCode.Values
                .OrderBy(s => s.TotalCost)
                .ThenBy(s => s.ServiceCode, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new ShippingRateQuote
            {
                ProviderKey = Metadata.Key,
                ProviderName = Metadata.DisplayName,
                Metadata = Metadata,
                ServiceLevels = serviceLevels,
                Errors = errors
            };
        }
        catch (HttpRequestException ex)
        {
            return new ShippingRateQuote
            {
                ProviderKey = Metadata.Key,
                ProviderName = Metadata.DisplayName,
                Metadata = Metadata,
                ServiceLevels = [],
                Errors = [$"DHL Express API error: {ex.Message}"],
                Outage = CarrierFailure.ReadOutage(ex)
            };
        }
        catch (Exception ex)
        {
            return new ShippingRateQuote
            {
                ProviderKey = Metadata.Key,
                ProviderName = Metadata.DisplayName,
                Metadata = Metadata,
                ServiceLevels = [],
                Errors = [$"Error getting DHL Express rates: {ex.Message}"],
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
    public override Task<IReadOnlyList<ShippingServiceType>?> GetAvailableServicesAsync(
        string originCountryCode,
        string originPostalCode,
        string destinationCountryCode,
        string? destinationPostalCode = null,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<ShippingServiceType>?>(SupportedServiceTypes);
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

    private static DhlTotalPrice? SelectBestPrice(List<DhlTotalPrice>? prices, string requestCurrency)
    {
        if (prices is not { Count: > 0 })
        {
            return null;
        }

        var positivePrices = prices.Where(p => p.Price > 0m).ToList();
        if (positivePrices.Count == 0)
        {
            return null;
        }

        return positivePrices.FirstOrDefault(p =>
                   string.Equals(p.CurrencyType, "BILLC", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(p.PriceCurrency, requestCurrency, StringComparison.OrdinalIgnoreCase))
               ?? positivePrices.FirstOrDefault(p =>
                   string.Equals(p.CurrencyType, "BASEC", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(p.PriceCurrency, requestCurrency, StringComparison.OrdinalIgnoreCase))
               ?? positivePrices.FirstOrDefault(p =>
                   string.Equals(p.PriceCurrency, requestCurrency, StringComparison.OrdinalIgnoreCase))
               ?? positivePrices.FirstOrDefault(p =>
                   string.Equals(p.CurrencyType, "BILLC", StringComparison.OrdinalIgnoreCase))
               ?? positivePrices.FirstOrDefault(p =>
                   string.Equals(p.CurrencyType, "BASEC", StringComparison.OrdinalIgnoreCase))
               ?? positivePrices[0];
    }

    private static decimal ResolveTaxExclusivePrice(DhlProduct product, DhlTotalPrice selectedPrice)
    {
        if (product.TotalPriceBreakdown is not { Count: > 0 })
        {
            return selectedPrice.Price;
        }

        var matchingBreakdown = product.TotalPriceBreakdown.FirstOrDefault(b =>
                string.Equals(b.CurrencyType, selectedPrice.CurrencyType, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(b.PriceCurrency, selectedPrice.PriceCurrency, StringComparison.OrdinalIgnoreCase))
            ?? product.TotalPriceBreakdown.FirstOrDefault(b =>
                string.Equals(b.PriceCurrency, selectedPrice.PriceCurrency, StringComparison.OrdinalIgnoreCase));

        if (matchingBreakdown?.PriceBreakdown is not { Count: > 0 })
        {
            return selectedPrice.Price;
        }

        var taxAmount = matchingBreakdown.PriceBreakdown
            .Where(item => string.Equals(item.TypeCode, "STTXA", StringComparison.OrdinalIgnoreCase) && item.Price > 0m)
            .Sum(item => item.Price);

        if (taxAmount > 0m && selectedPrice.Price > taxAmount)
        {
            return selectedPrice.Price - taxAmount;
        }

        return selectedPrice.Price;
    }

    private static DhlCustomerAddress BuildShipperAddress(Address? origin)
    {
        var provinceCode = origin?.CountyState?.RegionCode;

        return new DhlCustomerAddress
        {
            PostalCode = origin?.PostalCode?.Trim() ?? string.Empty,
            CityName = origin?.TownCity?.Trim() ?? string.Empty,
            CountryCode = !string.IsNullOrWhiteSpace(origin?.CountryCode)
                ? origin.CountryCode.Trim().ToUpperInvariant()
                : "US",
            ProvinceCode = !string.IsNullOrWhiteSpace(provinceCode) ? provinceCode.Trim() : null,
            AddressLine1 = !string.IsNullOrWhiteSpace(origin?.AddressOne) ? origin.AddressOne.Trim() : null,
            AddressLine2 = !string.IsNullOrWhiteSpace(origin?.AddressTwo) ? origin.AddressTwo.Trim() : null
        };
    }

    private static DhlCustomerAddress BuildReceiverAddress(Address? destination, ShippingQuoteRequest request)
    {
        var countryCode = !string.IsNullOrWhiteSpace(destination?.CountryCode)
            ? destination.CountryCode
            : request.CountryCode;
        var provinceCode = !string.IsNullOrWhiteSpace(destination?.CountyState?.RegionCode)
            ? destination.CountyState.RegionCode
            : request.RegionCode;

        return new DhlCustomerAddress
        {
            PostalCode = (destination?.PostalCode ?? request.PostalCode)?.Trim() ?? string.Empty,
            CityName = (destination?.TownCity ?? request.City)?.Trim() ?? string.Empty,
            CountryCode = countryCode?.Trim().ToUpperInvariant() ?? string.Empty,
            ProvinceCode = !string.IsNullOrWhiteSpace(provinceCode) ? provinceCode.Trim() : null,
            AddressLine1 = !string.IsNullOrWhiteSpace(destination?.AddressOne) ? destination.AddressOne.Trim() : null,
            AddressLine2 = !string.IsNullOrWhiteSpace(destination?.AddressTwo) ? destination.AddressTwo.Trim() : null
        };
    }

    private static List<DhlPackage> BuildPackages(ShippingQuoteRequest request)
    {
        if (request.Packages.Count > 0)
        {
            return request.Packages.Select(pkg =>
            {
                var hasDimensions = pkg.LengthCm.HasValue && pkg.WidthCm.HasValue && pkg.HeightCm.HasValue
                    && pkg.LengthCm.Value > 0m && pkg.WidthCm.Value > 0m && pkg.HeightCm.Value > 0m;

                return new DhlPackage
                {
                    Weight = Math.Max(MinPackageWeightKg, Math.Round(pkg.WeightKg, 3, MidpointRounding.AwayFromZero)),
                    Dimensions = hasDimensions
                        ? new DhlDimensions
                        {
                            Length = Math.Round(pkg.LengthCm!.Value, 2, MidpointRounding.AwayFromZero),
                            Width = Math.Round(pkg.WidthCm!.Value, 2, MidpointRounding.AwayFromZero),
                            Height = Math.Round(pkg.HeightCm!.Value, 2, MidpointRounding.AwayFromZero)
                        }
                        : new DhlDimensions
                        {
                            Length = DefaultPackageDimensionCm,
                            Width = DefaultPackageDimensionCm,
                            Height = DefaultPackageDimensionCm
                        }
                };
            }).ToList();
        }

        var totalWeightKg = request.Items
            .Where(i => i.IsShippable)
            .Sum(i => i.TotalWeightKg ?? 0m);

        return
        [
            new DhlPackage
            {
                Weight = Math.Max(FallbackTotalWeightKg, Math.Round(totalWeightKg, 3, MidpointRounding.AwayFromZero)),
                Dimensions = new DhlDimensions
                {
                    Length = DefaultPackageDimensionCm,
                    Width = DefaultPackageDimensionCm,
                    Height = DefaultPackageDimensionCm
                }
            }
        ];
    }

    private static string? BuildTransitDescription(DhlDeliveryCapabilities? capabilities, DateTime? estimatedDelivery)
    {
        if (capabilities?.TotalTransitDays is > 0)
        {
            return $"Estimated {capabilities.TotalTransitDays.Value} business day(s)";
        }

        if (estimatedDelivery.HasValue)
        {
            return $"Estimated delivery: {estimatedDelivery.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        }

        return null;
    }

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

    private void ReplaceApiClient(DhlApiClient? newClient)
    {
        DhlApiClient? previousClient;
        lock (_clientLock)
        {
            if (Volatile.Read(ref _disposed) != 0 && newClient != null)
            {
                newClient.Dispose();
                return;
            }

            previousClient = _apiClient;
            _apiClient = newClient;
        }

        previousClient?.Dispose();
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
            ReplaceApiClient(null);
        }
    }
}
