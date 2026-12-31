using System.Globalization;
using System.Text.Json;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.UPS.Models;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Shipping.Providers.UPS;

/// <summary>
/// UPS shipping provider with real-time rate quotes and transit times via UPS Rating REST API v2409.
/// </summary>
public class UpsShippingProvider(
    IOptions<MerchelloSettings> settings,
    IExchangeRateCache exchangeRateCache,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : ShippingProviderBase(currencyService), IDisposable
{
    private const decimal KgToLbs = 2.20462262m;
    private const decimal CmToInches = 0.39370079m;
    private const int MaxUpsFieldLength = 35;
    private const string TrackingUrlTemplate = "https://www.ups.com/track?tracknum={trackingNumber}";

    private sealed record UpsRuntimeConfig(
        UpsApiClient ApiClient,
        string? PickupType,
        string? CustomerClassification,
        bool ResidentialDelivery);

    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IExchangeRateCache _exchangeRateCache = exchangeRateCache;
    private readonly ICurrencyService _currencyService = currencyService;
    private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;
    private readonly Lock _configLock = new();

    private volatile UpsRuntimeConfig? _runtimeConfig;
    private int _disposed;

    /// <inheritdoc />
    public override ShippingProviderMetadata Metadata => new()
    {
        Key = "ups",
        DisplayName = "UPS",
        Icon = Constants.ShippingProviders.Icons.Truck,
        IconSvg = ProviderBrandLogoCatalog.Ups,
        Description = "Real-time UPS shipping rates and transit times via UPS Rating API v2409",
        SupportsRealTimeRates = true,
        SupportsTracking = true,
        SupportsLabelGeneration = false,
        SupportsDeliveryDateSelection = false,
        SupportsInternational = true,
        RequiresFullAddress = true,
        SetupInstructions = """
            ## UPS API Setup Instructions (REST Rating API v2409)

            ### 1. Create a UPS Developer Account

            1. Go to [developer.ups.com](https://developer.ups.com)
            2. Sign in and link your 6-character UPS shipper account number

            ### 2. Create an Application

            1. Go to **Apps** and click **Add Apps**
            2. Select the required APIs:
               - **Authorization (OAuth)** — required for client credentials authentication
               - **Rating** — required for real-time rates and Time-in-Transit (`Shoptimeintransit` v2409)
               - **Tracking** (optional)
            3. Copy your **Client ID**, **Client Secret**, and **Account Number** (6 characters)

            ### 3. Optional Enterprise Rating Options

            - **Use Negotiated Rates**: Requests account-specific contract rates (`NegotiatedRatesIndicator`)
            - **Pickup Type**: Defaults to `01` (Daily Pickup); set `03` (Customer Counter) or `06` (One Time Pickup) to match your UPS agreement
            - **Customer Classification**: Applies to US origins (`00` Shipper Number Rates, `01` Daily, `04` Retail, etc.)
            - **Residential Delivery**: Marks destination addresses as residential for accurate residential surcharges and Saturday delivery transit calculations

            ### 4. Testing & Going Live

            1. Start in **Sandbox (CIE)** (`wwwcie.ups.com`) to verify credentials and connectivity
            2. Switch to **Production** (`onlinetools.ups.com`) for live negotiated and published rates
            """,
        ConfigCapabilities = new ProviderConfigCapabilities
        {
            HasLocationBasedCosts = false,
            HasWeightTiers = false,
            UsesLiveRates = true,
            RequiresGlobalConfig = true
        }
    };

    /// <summary>
    /// Static list of UPS Rating API v2409 service types.
    /// </summary>
    private static readonly IReadOnlyList<ShippingServiceType> SupportedServiceTypes =
    [
        // Domestic US Services
        new ShippingServiceType { Code = "14", DisplayName = "UPS Next Day Air Early", ProviderKey = "ups" },
        new ShippingServiceType { Code = "01", DisplayName = "UPS Next Day Air", ProviderKey = "ups" },
        new ShippingServiceType { Code = "13", DisplayName = "UPS Next Day Air Saver", ProviderKey = "ups" },
        new ShippingServiceType { Code = "59", DisplayName = "UPS 2nd Day Air A.M.", ProviderKey = "ups" },
        new ShippingServiceType { Code = "02", DisplayName = "UPS 2nd Day Air", ProviderKey = "ups" },
        new ShippingServiceType { Code = "12", DisplayName = "UPS 3 Day Select", ProviderKey = "ups" },
        new ShippingServiceType { Code = "03", DisplayName = "UPS Ground", ProviderKey = "ups" },
        // International & Global Services
        new ShippingServiceType { Code = "07", DisplayName = "UPS Worldwide Express", ProviderKey = "ups" },
        new ShippingServiceType { Code = "54", DisplayName = "UPS Worldwide Express Plus", ProviderKey = "ups" },
        new ShippingServiceType { Code = "08", DisplayName = "UPS Worldwide Expedited", ProviderKey = "ups" },
        new ShippingServiceType { Code = "65", DisplayName = "UPS Worldwide Saver", ProviderKey = "ups" },
        new ShippingServiceType { Code = "11", DisplayName = "UPS Standard", ProviderKey = "ups" },
        new ShippingServiceType { Code = "96", DisplayName = "UPS Worldwide Express Freight", ProviderKey = "ups" },
        new ShippingServiceType { Code = "71", DisplayName = "UPS Worldwide Express Freight Midday", ProviderKey = "ups" },
        new ShippingServiceType { Code = "17", DisplayName = "UPS Worldwide Economy DDU", ProviderKey = "ups" },
        new ShippingServiceType { Code = "72", DisplayName = "UPS Worldwide Economy DDP", ProviderKey = "ups" },
        // Regional & Access Point Services
        new ShippingServiceType { Code = "70", DisplayName = "UPS Access Point Economy", ProviderKey = "ups" },
        new ShippingServiceType { Code = "74", DisplayName = "UPS Express 12:00", ProviderKey = "ups" },
        new ShippingServiceType { Code = "82", DisplayName = "UPS Today Standard", ProviderKey = "ups" },
        new ShippingServiceType { Code = "83", DisplayName = "UPS Today Dedicated Courier", ProviderKey = "ups" },
        new ShippingServiceType { Code = "85", DisplayName = "UPS Today Express", ProviderKey = "ups" },
        new ShippingServiceType { Code = "86", DisplayName = "UPS Today Express Saver", ProviderKey = "ups" }
    ];

    /// <summary>
    /// Lookup dictionary for O(1) service type resolution.
    /// </summary>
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
                Key = Constants.ShippingProviders.ConfigKeys.ClientId,
                Label = "Client ID",
                Description = "Your UPS API Client ID from the Developer Portal",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "Your Client ID"
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.ClientSecret,
                Label = "Client Secret",
                Description = "Your UPS API Client Secret from the Developer Portal",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.AccountNumber,
                Label = "Account Number",
                Description = "Your 6-character UPS Account/Shipper Number",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "123456"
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
                Key = Constants.ShippingProviders.ConfigKeys.UseNegotiatedRates,
                Label = "Use Negotiated Rates",
                Description = "Enable to request your negotiated/contract rates (requires valid UPS account)",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.PickupType,
                Label = "Pickup Type",
                Description = "How packages are tendered to UPS (affects rate calculation)",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "01",
                Options =
                [
                    new SelectOption { Value = "01", Label = "Daily Pickup (01)" },
                    new SelectOption { Value = "03", Label = "Customer Counter (03)" },
                    new SelectOption { Value = "06", Label = "One Time Pickup (06)" },
                    new SelectOption { Value = "19", Label = "Letter Center (19)" },
                    new SelectOption { Value = "20", Label = "Air Service Center (20)" }
                ]
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.CustomerClassification,
                Label = "Customer Classification (US Origins)",
                Description = "Rate classification for US origin shipments (optional; defaults to UPS account setting)",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "",
                Options =
                [
                    new SelectOption { Value = "", Label = "UPS Default" },
                    new SelectOption { Value = "00", Label = "Rates Associated with Shipper Number (00)" },
                    new SelectOption { Value = "01", Label = "Daily Rates (01)" },
                    new SelectOption { Value = "04", Label = "Retail Rates (04)" },
                    new SelectOption { Value = "05", Label = "Regional Rates (05)" },
                    new SelectOption { Value = "06", Label = "General List Rates (06)" },
                    new SelectOption { Value = "53", Label = "Standard List Rates (53)" }
                ]
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.ResidentialDelivery,
                Label = "Residential Delivery",
                Description = "Mark destinations as residential addresses (applies residential surcharges and Saturday delivery transit rules)",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
            }
        ]);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Service type selection is handled via GetSupportedServiceTypesAsync - the UI generates
    /// the dropdown from that list. This method only returns additional configuration fields.
    /// </remarks>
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
                Placeholder = "e.g., UPS Ground"
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.Markup,
                Label = "Markup %",
                Description = "Percentage to add to UPS rates (e.g., 10 for 10%)",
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

        UpsRuntimeConfig? newConfig = null;

        if (configuration?.SettingsJson != null)
        {
            try
            {
                var settings = ParseSettings(configuration.SettingsJson);
                if (settings != null)
                {
                    var clientId = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ClientId)?.Trim();
                    var clientSecret = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ClientSecret)?.Trim();
                    var accountNumber = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.AccountNumber)?.Trim();
                    var environment = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.Environment)?.Trim()
                        ?? Constants.ShippingProviders.Environments.Sandbox;
                    var useNegotiatedRates = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.UseNegotiatedRates)
                        ?.Equals("true", StringComparison.OrdinalIgnoreCase) ?? false;
                    var pickupType = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.PickupType)?.Trim();
                    var customerClassification = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.CustomerClassification)?.Trim();
                    var residentialDelivery = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ResidentialDelivery)
                        ?.Equals("true", StringComparison.OrdinalIgnoreCase) ?? false;

                    if (!string.IsNullOrEmpty(clientId) &&
                        !string.IsNullOrEmpty(clientSecret) &&
                        !string.IsNullOrEmpty(accountNumber))
                    {
                        var useSandbox = environment.Equals(Constants.ShippingProviders.Environments.Sandbox, StringComparison.OrdinalIgnoreCase);

                        var apiClient = _httpClientFactory != null
                            ? new UpsApiClient(
                                _httpClientFactory.CreateClient("UPS"),
                                clientId,
                                clientSecret,
                                accountNumber,
                                useSandbox,
                                useNegotiatedRates)
                            : new UpsApiClient(
                                clientId,
                                clientSecret,
                                accountNumber,
                                useSandbox,
                                useNegotiatedRates);

                        newConfig = new UpsRuntimeConfig(
                            apiClient,
                            string.IsNullOrWhiteSpace(pickupType) ? null : pickupType,
                            string.IsNullOrWhiteSpace(customerClassification) ? null : customerClassification,
                            residentialDelivery);
                    }
                }
            }
            catch (JsonException)
            {
                // Configuration JSON is malformed - provider will remain unconfigured
                newConfig = null;
            }
        }

        UpsRuntimeConfig? previousConfig;
        lock (_configLock)
        {
            if (Volatile.Read(ref _disposed) != 0 && newConfig != null)
            {
                newConfig.ApiClient.Dispose();
                return;
            }

            previousConfig = _runtimeConfig;
            _runtimeConfig = newConfig;
        }

        previousConfig?.ApiClient.Dispose();
    }

    /// <inheritdoc />
    public override bool IsAvailableFor(ShippingQuoteRequest request)
    {
        // UPS requires full address for accurate rates
        if (request.IsEstimateMode)
            return false;

        // Must be configured
        if (_runtimeConfig == null)
            return false;

        // Must have shippable items with weight, or pre-built packages (warehouse-level quotes)
        return request.Items.Any(i => i.IsShippable && (i.TotalWeightKg ?? 0) > 0)
            || request.Packages.Any(p => p.WeightKg > 0);
    }

    /// <inheritdoc />
    public override async Task<ShippingRateQuote?> GetRatesAsync(
        ShippingQuoteRequest request,
        CancellationToken cancellationToken = default)
    {
        var runtime = _runtimeConfig;
        if (request.IsEstimateMode || runtime == null)
            return null;

        if (!request.Items.Any(i => i.IsShippable && (i.TotalWeightKg ?? 0) > 0) &&
            !request.Packages.Any(p => p.WeightKg > 0))
            return null;

        try
        {
            var storeCurrency = _storeSettingsService != null
                ? (await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode
                : _settings.StoreCurrencyCode;
            var requestCurrency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
                ? request.CurrencyCode.Trim().ToUpperInvariant()
                : storeCurrency;
            List<string> errors = [];

            var origin = BuildUpsAddress(request.OriginAddress, residential: false);
            var destination = BuildUpsAddress(request.DestinationAddress, request, runtime.ResidentialDelivery);
            var packages = BuildPackages(request, origin.CountryCode, destination.CountryCode);

            var shipperName = TruncateField(request.OriginAddress?.Company ?? request.OriginAddress?.Name);
            var recipientName = TruncateField(request.DestinationAddress?.Company ?? request.DestinationAddress?.Name);

            var rateRequest = runtime.ApiClient.BuildRateRequest(
                origin,
                destination,
                packages,
                includeTimeInTransit: true,
                pickupType: runtime.PickupType,
                customerClassification: runtime.CustomerClassification,
                declaredValue: request.ItemsSubtotal,
                currencyCode: requestCurrency,
                shipperName: shipperName,
                recipientName: recipientName);

            var response = await runtime.ApiClient.GetRatesAsync(rateRequest, cancellationToken);

            if (response.RateResponse?.Response?.ResponseStatus?.Code != "1")
            {
                var alerts = response.RateResponse?.Response?.Alert;
                if (alerts?.Count > 0)
                {
                    return new ShippingRateQuote
                    {
                        ProviderKey = Metadata.Key,
                        ProviderName = Metadata.DisplayName,
                        Metadata = Metadata,
                        ServiceLevels = [],
                        Errors = alerts.Select(a => $"{a.Code}: {a.Description}").ToList(),
                        Outage = response.Outage
                    };
                }
            }

            Dictionary<string, ShippingServiceLevel> serviceLevelsByCode = new(StringComparer.OrdinalIgnoreCase);

            if (response.RateResponse?.RatedShipment != null)
            {
                var rateLookup = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);
                var missingCurrencyErrors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var rated in response.RateResponse.RatedShipment)
                {
                    var serviceCode = rated.Service?.Code;
                    if (string.IsNullOrWhiteSpace(serviceCode)) continue;

                    // Prefer negotiated rates when returned, otherwise fall back to published TotalCharges
                    var charges = rated.NegotiatedRateCharges?.TotalCharge ?? rated.TotalCharges;
                    if (charges?.MonetaryValue == null) continue;

                    if (!decimal.TryParse(charges.MonetaryValue, NumberStyles.Number, CultureInfo.InvariantCulture, out var totalCost) ||
                        totalCost < 0m)
                        continue;

                    var rateCurrency = !string.IsNullOrWhiteSpace(charges.CurrencyCode)
                        ? charges.CurrencyCode
                        : rated.TotalCharges?.CurrencyCode ?? "USD";

                    // Convert to request currency if needed; fail closed if exchange rate is missing or invalid
                    if (!string.Equals(rateCurrency, requestCurrency, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!rateLookup.TryGetValue(rateCurrency, out var conversionRate))
                        {
                            conversionRate = await _exchangeRateCache.GetRateAsync(rateCurrency, requestCurrency, cancellationToken);
                            rateLookup[rateCurrency] = conversionRate;
                        }

                        if (!conversionRate.HasValue || conversionRate.Value <= 0m)
                        {
                            if (missingCurrencyErrors.Add(rateCurrency))
                            {
                                errors.Add($"No exchange rate available to convert UPS rates from {rateCurrency} to {requestCurrency}.");
                            }

                            continue;
                        }

                        totalCost = _currencyService.Round(totalCost * conversionRate.Value, requestCurrency);
                    }
                    else
                    {
                        totalCost = _currencyService.Round(totalCost, requestCurrency);
                    }

                    var (transitTime, estimatedDelivery) = ParseTransitInfo(rated);
                    var serviceType = ServiceTypeLookup.GetValueOrDefault(serviceCode);
                    var extendedProps = new Dictionary<string, string>
                    {
                        ["trackingUrlTemplate"] = TrackingUrlTemplate
                    };

                    if (!string.IsNullOrWhiteSpace(rated.Zone))
                    {
                        extendedProps["zone"] = rated.Zone;
                    }

                    var candidate = new ShippingServiceLevel
                    {
                        ServiceCode = serviceCode,
                        ServiceName = serviceType?.DisplayName ?? rated.Service?.Description ?? serviceCode,
                        TotalCost = totalCost,
                        CurrencyCode = requestCurrency,
                        TransitTime = transitTime,
                        EstimatedDeliveryDate = estimatedDelivery,
                        Description = BuildTransitDescription(rated),
                        ServiceType = serviceType ?? new ShippingServiceType
                        {
                            Code = serviceCode,
                            DisplayName = rated.Service?.Description ?? serviceCode,
                            ProviderKey = Metadata.Key
                        },
                        ExtendedProperties = extendedProps
                    };

                    // Keep cheapest quote if UPS returns duplicate entries for the same service code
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
                Errors = [$"UPS API error: {ex.Message}"],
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
                Errors = [$"Error getting UPS rates: {ex.Message}"],
                Outage = CarrierFailure.ReadOutage(ex)
            };
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Overrides the base implementation to filter UPS results by service type
    /// and apply per-method markup from ProviderSettings.
    /// </remarks>
    public override async Task<ShippingRateQuote?> GetRatesForServicesAsync(
        ShippingQuoteRequest request,
        IReadOnlyList<string> serviceTypes,
        IReadOnlyList<ShippingOptionSnapshot> shippingOptions,
        CancellationToken cancellationToken = default)
    {
        var quote = await GetRatesAsync(request, cancellationToken);
        if (quote == null)
            return null;

        var optionsByServiceType = shippingOptions
            .Where(o => !string.IsNullOrEmpty(o.ServiceType))
            .GroupBy(o => o.ServiceType!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var serviceTypeSet = new HashSet<string>(serviceTypes, StringComparer.OrdinalIgnoreCase);
        List<ShippingServiceLevel> filteredLevels = [];

        foreach (var sl in quote.ServiceLevels)
        {
            var upsType = sl.ServiceType?.Code;
            if (upsType is null || !serviceTypeSet.Contains(upsType))
                continue;

            var totalCost = sl.TotalCost;
            var serviceName = sl.ServiceName;
            var extendedProps = sl.ExtendedProperties != null
                ? new Dictionary<string, string>(sl.ExtendedProperties)
                : new Dictionary<string, string>();

            if (optionsByServiceType.TryGetValue(upsType, out var option))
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
            Metadata = quote.Metadata ?? Metadata,
            ServiceLevels = filteredLevels,
            IsFallbackRate = quote.IsFallbackRate,
            FallbackReason = quote.FallbackReason,
            Errors = quote.Errors,
            Outage = quote.Outage
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// UPS Rating API uses <c>Shoptimeintransit</c> which returns all available services for the route
    /// at rate-fetching time, so static supported service types are returned for configuration discovery.
    /// </remarks>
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
            Metadata = quote.Metadata ?? Metadata,
            ServiceLevels = filteredLevels,
            IsFallbackRate = quote.IsFallbackRate,
            FallbackReason = quote.FallbackReason,
            Errors = quote.Errors,
            Outage = quote.Outage
        };
    }

    private static (TimeSpan? TransitTime, DateTime? EstimatedDeliveryDate) ParseTransitInfo(UpsRatedShipment rated)
    {
        TimeSpan? transitTime = null;
        DateTime? estimatedDelivery = null;

        var estimatedArrival = rated.TimeInTransit?.ServiceSummary?.EstimatedArrival;

        // 1. Prefer TimeInTransit.ServiceSummary.EstimatedArrival.BusinessDaysInTransit (covers Ground + Air),
        //    then GuaranteedDelivery.BusinessDaysInTransit, then TotalTransitDays.
        if (TryParsePositiveDays(estimatedArrival?.BusinessDaysInTransit, out var transitDays) ||
            TryParsePositiveDays(rated.GuaranteedDelivery?.BusinessDaysInTransit, out transitDays) ||
            TryParsePositiveDays(estimatedArrival?.TotalTransitDays, out transitDays))
        {
            transitTime = TimeSpan.FromDays(transitDays);
        }

        // 2. Parse arrival date from TimeInTransit first, falling back to GuaranteedDelivery.ScheduledDeliveryDate.
        if (!TryParseUpsDate(estimatedArrival?.Arrival?.Date, out var arrivalDate))
        {
            TryParseUpsDate(rated.GuaranteedDelivery?.ScheduledDeliveryDate, out arrivalDate);
        }

        if (arrivalDate.HasValue)
        {
            estimatedDelivery = arrivalDate.Value;
        }

        return (transitTime, estimatedDelivery);
    }

    private static bool TryParsePositiveDays(string? raw, out int days)
    {
        days = 0;
        return !string.IsNullOrWhiteSpace(raw) &&
            int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out days) &&
            days > 0;
    }

    private static bool TryParseUpsDate(string? raw, out DateTime? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (DateTime.TryParseExact(trimmed, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ||
            DateTime.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
        {
            parsed = dt;
            return true;
        }

        return false;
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
        if (string.IsNullOrEmpty(providerSettingsJson))
        {
            return 0;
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

        return 0;
    }

    private static UpsAddress BuildUpsAddress(
        Address? address,
        ShippingQuoteRequest? request = null,
        bool residential = false)
    {
        if (address != null)
        {
            List<string> addressLines = [];
            if (!string.IsNullOrWhiteSpace(address.AddressOne))
                addressLines.Add(TruncateField(address.AddressOne)!);
            if (!string.IsNullOrWhiteSpace(address.AddressTwo))
                addressLines.Add(TruncateField(address.AddressTwo)!);

            var stateCode = address.CountyState?.RegionCode;

            return new UpsAddress
            {
                AddressLine = addressLines.Count > 0 ? addressLines : null,
                City = TruncateField(address.TownCity),
                StateProvinceCode = string.IsNullOrWhiteSpace(stateCode) ? null : stateCode.Trim(),
                PostalCode = string.IsNullOrWhiteSpace(address.PostalCode) ? null : address.PostalCode.Trim(),
                CountryCode = !string.IsNullOrWhiteSpace(address.CountryCode) ? address.CountryCode.Trim().ToUpperInvariant() : "US",
                ResidentialAddressIndicator = residential ? "Y" : null
            };
        }

        if (request != null)
        {
            return new UpsAddress
            {
                City = TruncateField(request.City),
                StateProvinceCode = string.IsNullOrWhiteSpace(request.RegionCode) ? null : request.RegionCode.Trim(),
                PostalCode = string.IsNullOrWhiteSpace(request.PostalCode) ? null : request.PostalCode.Trim(),
                CountryCode = !string.IsNullOrWhiteSpace(request.CountryCode) ? request.CountryCode.Trim().ToUpperInvariant() : "US",
                ResidentialAddressIndicator = residential ? "Y" : null
            };
        }

        return new UpsAddress
        {
            CountryCode = "US",
            ResidentialAddressIndicator = residential ? "Y" : null
        };
    }

    private static List<UpsPackage> BuildPackages(
        ShippingQuoteRequest request,
        string originCountryCode,
        string destinationCountryCode)
    {
        // UPS requires LBS/IN for US and Puerto Rico origins (error 111057 otherwise), KGS/CM for other origins.
        var useImperial = string.Equals(originCountryCode, "US", StringComparison.OrdinalIgnoreCase)
            || string.Equals(originCountryCode, "PR", StringComparison.OrdinalIgnoreCase);

        // UPS requires package dimensions for GB->GB and PL->PL domestic quotes.
        var requiresDimensions = string.Equals(originCountryCode, destinationCountryCode, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(originCountryCode, "GB", StringComparison.OrdinalIgnoreCase)
                || string.Equals(originCountryCode, "PL", StringComparison.OrdinalIgnoreCase));

        if (request.Packages.Count > 0)
        {
            return request.Packages.Select(p => CreateUpsPackage(
                p.WeightKg,
                p.LengthCm,
                p.WidthCm,
                p.HeightCm,
                useImperial,
                requiresDimensions)).ToList();
        }

        var totalWeight = request.Items
            .Where(i => i.IsShippable)
            .Sum(i => i.TotalWeightKg ?? 0);

        if (totalWeight <= 0)
            totalWeight = 0.5m;

        return [CreateUpsPackage(totalWeight, null, null, null, useImperial, requiresDimensions)];
    }

    private static UpsPackage CreateUpsPackage(
        decimal weightKg,
        decimal? lengthCm,
        decimal? widthCm,
        decimal? heightCm,
        bool useImperial,
        bool requiresDimensions)
    {
        var effectiveWeightKg = weightKg > 0m ? weightKg : 0.5m;
        var weightValue = useImperial
            ? Math.Max(0.1m, Math.Round(effectiveWeightKg * KgToLbs, 2, MidpointRounding.AwayFromZero))
            : Math.Max(0.1m, Math.Round(effectiveWeightKg, 2, MidpointRounding.AwayFromZero));

        UpsDimensions? dimensions = null;
        if (lengthCm.HasValue && widthCm.HasValue && heightCm.HasValue &&
            lengthCm.Value > 0m && widthCm.Value > 0m && heightCm.Value > 0m)
        {
            dimensions = BuildDimensions(lengthCm.Value, widthCm.Value, heightCm.Value, useImperial);
        }
        else if (requiresDimensions)
        {
            dimensions = BuildDimensions(10m, 10m, 10m, useImperial);
        }

        return new UpsPackage
        {
            PackagingType = new UpsPackagingType
            {
                Code = "02",
                Description = "Customer Supplied Package"
            },
            PackageWeight = new UpsPackageWeight
            {
                UnitOfMeasurement = new UpsUnitOfMeasurement
                {
                    Code = useImperial ? "LBS" : "KGS",
                    Description = useImperial ? "Pounds" : "Kilograms"
                },
                Weight = weightValue.ToString("F2", CultureInfo.InvariantCulture)
            },
            Dimensions = dimensions
        };
    }

    private static UpsDimensions BuildDimensions(decimal lengthCm, decimal widthCm, decimal heightCm, bool useImperial)
    {
        var length = useImperial ? Math.Max(1m, Math.Ceiling(lengthCm * CmToInches)) : Math.Max(1m, Math.Ceiling(lengthCm));
        var width = useImperial ? Math.Max(1m, Math.Ceiling(widthCm * CmToInches)) : Math.Max(1m, Math.Ceiling(widthCm));
        var height = useImperial ? Math.Max(1m, Math.Ceiling(heightCm * CmToInches)) : Math.Max(1m, Math.Ceiling(heightCm));

        return new UpsDimensions
        {
            UnitOfMeasurement = new UpsUnitOfMeasurement
            {
                Code = useImperial ? "IN" : "CM",
                Description = useImperial ? "Inches" : "Centimeters"
            },
            Length = length.ToString(CultureInfo.InvariantCulture),
            Width = width.ToString(CultureInfo.InvariantCulture),
            Height = height.ToString(CultureInfo.InvariantCulture)
        };
    }

    private static string? TruncateField(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        return trimmed.Length <= MaxUpsFieldLength ? trimmed : trimmed[..MaxUpsFieldLength];
    }

    private static string? BuildTransitDescription(UpsRatedShipment rated)
    {
        var businessDays = rated.TimeInTransit?.ServiceSummary?.EstimatedArrival?.BusinessDaysInTransit
            ?? rated.GuaranteedDelivery?.BusinessDaysInTransit;

        if (!string.IsNullOrWhiteSpace(businessDays))
        {
            var time = rated.GuaranteedDelivery?.DeliveryByTime
                ?? rated.TimeInTransit?.ServiceSummary?.EstimatedArrival?.Arrival?.Time;

            if (!string.IsNullOrWhiteSpace(time))
            {
                return $"Estimated {businessDays} business day(s), by {time}";
            }

            return $"Estimated {businessDays} business day(s)";
        }

        return null;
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
    /// Disposes resources.
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (disposing)
        {
            UpsRuntimeConfig? existing;
            lock (_configLock)
            {
                existing = _runtimeConfig;
                _runtimeConfig = null;
            }

            existing?.ApiClient.Dispose();
        }
    }
}
