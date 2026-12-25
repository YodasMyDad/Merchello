using System.Globalization;
using System.Text.Json;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.FedEx.Models;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Shipping.Providers.FedEx;

/// <summary>
/// FedEx shipping provider with real-time rate quotes via FedEx Rates and Transit Times REST API v1.
/// </summary>
public class FedExShippingProvider(
    IOptions<MerchelloSettings> settings,
    IExchangeRateCache exchangeRateCache,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : ShippingProviderBase(currencyService), IDisposable
{
    private const decimal PoundsPerKilogram = 2.20462262m;
    private const decimal CentimetersPerInch = 2.54m;
    private const decimal MinWeight = 0.1m;
    private const decimal FallbackTotalWeightKg = 0.5m;
    private const string RatePreferenceAccount = "account";
    private const string RatePreferenceList = "list";
    private const string DefaultPickupType = "DROPOFF_AT_FEDEX_LOCATION";
    private const string TrackingUrlTemplate = "https://www.fedex.com/fedextrack/?trknbr={trackingNumber}";

    private static readonly Dictionary<string, int> TransitTimeWordMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SAME_DAY"] = 1,
        ["ONE_DAY"] = 1,
        ["TWO_DAYS"] = 2,
        ["THREE_DAYS"] = 3,
        ["FOUR_DAYS"] = 4,
        ["FIVE_DAYS"] = 5,
        ["SIX_DAYS"] = 6,
        ["SEVEN_DAYS"] = 7,
        ["EIGHT_DAYS"] = 8,
        ["NINE_DAYS"] = 9,
        ["TEN_DAYS"] = 10,
        ["ELEVEN_DAYS"] = 11,
        ["TWELVE_DAYS"] = 12,
        ["THIRTEEN_DAYS"] = 13,
        ["FOURTEEN_DAYS"] = 14,
        ["FIFTEEN_DAYS"] = 15,
        ["SIXTEEN_DAYS"] = 16,
        ["SEVENTEEN_DAYS"] = 17,
        ["EIGHTEEN_DAYS"] = 18,
        ["NINETEEN_DAYS"] = 19,
        ["TWENTY_DAYS"] = 20
    };

    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IExchangeRateCache _exchangeRateCache = exchangeRateCache;
    private readonly ICurrencyService _currencyService = currencyService;
    private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;
    private readonly Lock _configLock = new();

    private volatile FedExConfig? _config;
    private int _disposed;

    /// <inheritdoc />
    public override ShippingProviderMetadata Metadata => new()
    {
        Key = "fedex",
        DisplayName = "FedEx",
        Icon = Constants.ShippingProviders.Icons.Truck,
        IconSvg = ProviderBrandLogoCatalog.FedEx,
        Description = "Real-time FedEx shipping rates and transit times via FedEx REST API v1",
        SupportsRealTimeRates = true,
        SupportsTracking = true,
        SupportsLabelGeneration = false,
        SupportsDeliveryDateSelection = false,
        SupportsInternational = true,
        RequiresFullAddress = true,
        RatesIncludeTax = false,
        SetupInstructions = """
            ## FedEx REST API v1 Setup Instructions

            ### 1. Create a FedEx Developer Account

            1. Go to [developer.fedex.com](https://developer.fedex.com)
            2. Sign in or create a developer organization
            3. Link your FedEx shipping account number

            ### 2. Create an API Project

            1. Go to **My Projects** → **Create a Project**
            2. Select the **Rates and Transit Times API** (required for live shipping quotes)
            3. Complete project setup to generate your OAuth 2.0 credentials

            ### 3. Get Your Credentials

            Copy the following from your project page:
            - **API Key** (Client ID)
            - **Secret Key** (Client Secret)
            - **Account Number** (9-digit FedEx shipper account number)
            - Optional **Child Key / Child Secret** for CSP or parent-child OAuth setups (`csp_credentials` / `client_pc_credentials`)

            ### 4. Configure Options

            - **Environment**: Start with **Sandbox** (`apis-sandbox.fedex.com`) before switching to **Production** (`apis.fedex.com`)
            - **Pickup Type**: Match how packages are tendered (`DROPOFF_AT_FEDEX_LOCATION`, `USE_SCHEDULED_PICKUP`, or `CONTACT_FEDEX_TO_SCHEDULE`)
            - **Residential Delivery**: Enable for B2C storefronts so FedEx quotes `GROUND_HOME_DELIVERY` and residential surcharges accurately
            - **Rate Preference**: Choose your negotiated **Account Rates** (default) or published **List Rates**

            ### 5. Testing & Going Live

            - Use FedEx Sandbox credentials with the FedEx sandbox test account number (`740561073`); never send a production account number to Sandbox
            - US origin warehouses automatically send `LB`/`IN`; non-US warehouses send `KG`/`CM`
            - When ready for production, switch **Environment** to **Production**, enter your production API Key/Secret, and replace the test account number with your live FedEx account number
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
    /// Static list of canonical FedEx REST API v1 service types.
    /// </summary>
    private static readonly IReadOnlyList<ShippingServiceType> SupportedServiceTypes =
    [
        // Domestic Services
        new ShippingServiceType { Code = "FEDEX_GROUND", DisplayName = "FedEx Ground", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "GROUND_HOME_DELIVERY", DisplayName = "FedEx Home Delivery", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "FEDEX_EXPRESS_SAVER", DisplayName = "FedEx Express Saver", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "FEDEX_2_DAY", DisplayName = "FedEx 2Day", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "FEDEX_2_DAY_AM", DisplayName = "FedEx 2Day A.M.", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "STANDARD_OVERNIGHT", DisplayName = "FedEx Standard Overnight", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "PRIORITY_OVERNIGHT", DisplayName = "FedEx Priority Overnight", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "FIRST_OVERNIGHT", DisplayName = "FedEx First Overnight", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "SMART_POST", DisplayName = "FedEx Ground Economy", ProviderKey = "fedex" },
        // International Services
        new ShippingServiceType { Code = "FEDEX_INTERNATIONAL_CONNECT_PLUS", DisplayName = "FedEx International Connect Plus", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "INTERNATIONAL_ECONOMY", DisplayName = "FedEx International Economy", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "INTERNATIONAL_PRIORITY", DisplayName = "FedEx International Priority", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "FEDEX_INTERNATIONAL_PRIORITY", DisplayName = "FedEx International Priority", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "FEDEX_INTERNATIONAL_PRIORITY_EXPRESS", DisplayName = "FedEx International Priority Express", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "INTERNATIONAL_FIRST", DisplayName = "FedEx International First", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "FEDEX_REGIONAL_ECONOMY", DisplayName = "FedEx Regional Economy", ProviderKey = "fedex" }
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
                Key = Constants.ShippingProviders.ConfigKeys.ClientId,
                Label = "API Key (Client ID)",
                Description = "Your FedEx API Key from the Developer Portal",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = true,
                Placeholder = "l7xx..."
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.ClientSecret,
                Label = "Secret Key",
                Description = "Your FedEx Secret Key from the Developer Portal",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.AccountNumber,
                Label = "Account Number",
                Description = "Your 9-digit FedEx Account Number",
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
                Key = Constants.ShippingProviders.ConfigKeys.PickupType,
                Label = "Pickup Type",
                Description = "How shipments are tendered to FedEx",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = DefaultPickupType,
                Options =
                [
                    new SelectOption { Value = "DROPOFF_AT_FEDEX_LOCATION", Label = "Dropoff at FedEx Location" },
                    new SelectOption { Value = "USE_SCHEDULED_PICKUP", Label = "Use Scheduled Pickup" },
                    new SelectOption { Value = "CONTACT_FEDEX_TO_SCHEDULE", Label = "Contact FedEx to Schedule" }
                ]
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.RateType,
                Label = "Rate Preference",
                Description = "Prefer negotiated account rates (default) or published list rates",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = RatePreferenceAccount,
                Options =
                [
                    new SelectOption { Value = RatePreferenceAccount, Label = "Account Rates (Negotiated)" },
                    new SelectOption { Value = RatePreferenceList, Label = "List Rates (Published)" }
                ]
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.ResidentialDelivery,
                Label = "Residential Delivery",
                Description = "Flag recipient addresses as residential (returns FedEx Home Delivery and residential surcharges)",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.GrantType,
                Label = "OAuth Grant Type",
                Description = "FedEx OAuth grant type (default: client_credentials)",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = "client_credentials",
                Options =
                [
                    new SelectOption { Value = "client_credentials", Label = "client_credentials" },
                    new SelectOption { Value = "csp_credentials", Label = "csp_credentials" },
                    new SelectOption { Value = "client_pc_credentials", Label = "client_pc_credentials" }
                ]
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.ChildKey,
                Label = "Child Key (Optional)",
                Description = "Optional child key for parent-child/CSP auth flows",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.ChildSecret,
                Label = "Child Secret (Optional)",
                Description = "Optional child secret for parent-child/CSP auth flows",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = false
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
                Placeholder = "e.g., FedEx Ground"
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.Markup,
                Label = "Markup %",
                Description = "Percentage to add to FedEx rates (e.g., 10 for 10%)",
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

        FedExConfig? newConfig = null;

        if (!string.IsNullOrWhiteSpace(configuration?.SettingsJson))
        {
            try
            {
                var settings = ParseSettings(configuration.SettingsJson);
                if (settings != null)
                {
                    var clientId = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ClientId)?.Trim();
                    var clientSecret = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ClientSecret);
                    var accountNumber = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.AccountNumber)?.Trim();
                    var environment = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.Environment)?.Trim()
                        ?? Constants.ShippingProviders.Environments.Sandbox;
                    var childKey = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ChildKey)?.Trim();
                    var childSecret = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ChildSecret);
                    var configuredGrantType = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.GrantType);
                    var pickupType = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.PickupType)?.Trim();
                    if (string.IsNullOrWhiteSpace(pickupType))
                    {
                        pickupType = DefaultPickupType;
                    }

                    var configuredRateType = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.RateType)?.Trim().ToLowerInvariant();
                    var ratePreference = configuredRateType == RatePreferenceList
                        ? RatePreferenceList
                        : RatePreferenceAccount;

                    var residentialDelivery = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ResidentialDelivery)
                        ?.Equals("true", StringComparison.OrdinalIgnoreCase) ?? false;

                    if (!string.IsNullOrWhiteSpace(clientId) &&
                        !string.IsNullOrWhiteSpace(clientSecret) &&
                        !string.IsNullOrWhiteSpace(accountNumber))
                    {
                        var grantType = !string.IsNullOrWhiteSpace(configuredGrantType)
                            ? configuredGrantType.Trim()
                            : (!string.IsNullOrWhiteSpace(childKey) && !string.IsNullOrWhiteSpace(childSecret)
                                ? "csp_credentials"
                                : "client_credentials");

                        var useSandbox = environment.Equals(
                            Constants.ShippingProviders.Environments.Sandbox,
                            StringComparison.OrdinalIgnoreCase);

                        var apiClient = _httpClientFactory != null
                            ? new FedExApiClient(
                                _httpClientFactory.CreateClient("FedEx"),
                                clientId,
                                clientSecret,
                                accountNumber,
                                grantType,
                                childKey,
                                childSecret,
                                useSandbox)
                            : new FedExApiClient(
                                clientId,
                                clientSecret,
                                accountNumber,
                                grantType,
                                childKey,
                                childSecret,
                                useSandbox);

                        newConfig = new FedExConfig(apiClient, pickupType, ratePreference, residentialDelivery);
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
            return new ShippingRateQuote
            {
                ProviderKey = Metadata.Key,
                ProviderName = Metadata.DisplayName,
                Metadata = Metadata,
                ServiceLevels = [],
                Errors = ["FedEx provider is not configured. Please add API credentials."]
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

            var originCountry = !string.IsNullOrWhiteSpace(request.OriginAddress?.CountryCode)
                ? request.OriginAddress.CountryCode.Trim().ToUpperInvariant()
                : "US";

            var origin = new FedExAddress
            {
                StreetLines = BuildStreetLines(request.OriginAddress),
                City = TrimOrNull(request.OriginAddress?.TownCity),
                RegionCode = NormalizeStateCode(request.OriginAddress?.CountyState?.RegionCode),
                PostalCode = request.OriginAddress?.PostalCode?.Trim() ?? string.Empty,
                CountryCode = originCountry
            };

            var destCountry = !string.IsNullOrWhiteSpace(request.DestinationAddress?.CountryCode)
                ? request.DestinationAddress.CountryCode.Trim().ToUpperInvariant()
                : (request.CountryCode?.Trim().ToUpperInvariant() ?? string.Empty);

            var destination = new FedExAddress
            {
                StreetLines = BuildStreetLines(request.DestinationAddress),
                City = TrimOrNull(request.DestinationAddress?.TownCity ?? request.City),
                RegionCode = NormalizeStateCode(request.DestinationAddress?.CountyState?.RegionCode ?? request.RegionCode),
                PostalCode = (request.DestinationAddress?.PostalCode ?? request.PostalCode)?.Trim() ?? string.Empty,
                CountryCode = destCountry,
                Residential = config.ResidentialDelivery ? true : null
            };

            var useImperial = string.Equals(originCountry, "US", StringComparison.OrdinalIgnoreCase);
            var packages = BuildPackages(request, useImperial);

            var rateRequest = config.ApiClient.BuildRateRequest(
                origin,
                destination,
                packages,
                serviceType: null,
                pickupType: config.PickupType,
                preferredCurrency: requestCurrency,
                declaredValue: request.ItemsSubtotal);
            var response = await config.ApiClient.GetRatesAsync(rateRequest, cancellationToken);

            if (response.Errors?.Count > 0)
            {
                return new ShippingRateQuote
                {
                    ProviderKey = Metadata.Key,
                    ProviderName = Metadata.DisplayName,
                    Metadata = Metadata,
                    ServiceLevels = [],
                    Errors = response.Errors.Select(FormatFedExError).ToList(),
                    Outage = response.Outage
                };
            }

            Dictionary<string, ShippingServiceLevel> serviceLevelsByCode = new(StringComparer.OrdinalIgnoreCase);

            if (response.Output?.RateReplyDetails != null)
            {
                var rateLookup = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);
                var missingCurrencyErrors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var detail in response.Output.RateReplyDetails)
                {
                    if (string.IsNullOrWhiteSpace(detail.ServiceType))
                    {
                        continue;
                    }

                    var ratedDetail = SelectBestRatedDetail(detail.RatedShipmentDetails, config.RatePreference, requestCurrency);
                    if (ratedDetail == null)
                    {
                        continue;
                    }

                    var rawCost = ratedDetail.TotalNetCharge
                        ?? ratedDetail.TotalNetFedExCharge
                        ?? ratedDetail.ShipmentRateDetail?.TotalNetCharge;

                    if (!rawCost.HasValue || rawCost.Value <= 0m)
                    {
                        continue;
                    }

                    var totalCost = rawCost.Value;
                    var fedexCurrency = !string.IsNullOrWhiteSpace(ratedDetail.Currency)
                        ? ratedDetail.Currency.Trim().ToUpperInvariant()
                        : (!string.IsNullOrWhiteSpace(ratedDetail.ShipmentRateDetail?.Currency)
                            ? ratedDetail.ShipmentRateDetail.Currency.Trim().ToUpperInvariant()
                            : "USD");

                    if (!string.Equals(fedexCurrency, requestCurrency, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!rateLookup.TryGetValue(fedexCurrency, out var conversionRate))
                        {
                            conversionRate = await _exchangeRateCache.GetRateAsync(fedexCurrency, requestCurrency, cancellationToken);
                            rateLookup[fedexCurrency] = conversionRate;
                        }

                        if (!conversionRate.HasValue || conversionRate.Value <= 0m)
                        {
                            if (missingCurrencyErrors.Add(fedexCurrency))
                            {
                                errors.Add($"No exchange rate available to convert FedEx rates from {fedexCurrency} to {requestCurrency}.");
                            }

                            continue;
                        }

                        totalCost = _currencyService.Round(totalCost * conversionRate.Value, requestCurrency);
                    }
                    else
                    {
                        totalCost = _currencyService.Round(totalCost, requestCurrency);
                    }

                    var estimatedDelivery = ParseEstimatedDeliveryDate(detail);
                    var transitDays = ParseTransitDays(detail, estimatedDelivery);
                    TimeSpan? transitTime = transitDays is > 0
                        ? TimeSpan.FromDays(transitDays.Value)
                        : null;

                    if (!estimatedDelivery.HasValue && transitTime.HasValue)
                    {
                        estimatedDelivery = DateTime.UtcNow.Date.AddDays(transitTime.Value.TotalDays);
                    }

                    var serviceCode = detail.ServiceType.Trim();
                    var serviceType = ServiceTypeLookup.GetValueOrDefault(serviceCode);
                    var serviceName = serviceType?.DisplayName
                        ?? (!string.IsNullOrWhiteSpace(detail.ServiceName) ? detail.ServiceName.Trim() : serviceCode);

                    var candidate = new ShippingServiceLevel
                    {
                        ServiceCode = serviceCode,
                        ServiceName = serviceName,
                        TotalCost = totalCost,
                        CurrencyCode = requestCurrency,
                        TransitTime = transitTime,
                        EstimatedDeliveryDate = estimatedDelivery,
                        Description = BuildTransitDescription(detail, transitDays, estimatedDelivery),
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
                Errors = [$"FedEx API error: {ex.Message}"],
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
                Errors = [$"Error getting FedEx rates: {ex.Message}"],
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
            var fedexType = sl.ServiceType?.Code ?? sl.ServiceCode;
            if (string.IsNullOrEmpty(fedexType) || !serviceTypeSet.Contains(fedexType))
            {
                continue;
            }

            var totalCost = sl.TotalCost;
            var serviceName = sl.ServiceName;
            var extendedProps = sl.ExtendedProperties != null
                ? new Dictionary<string, string>(sl.ExtendedProperties)
                : new Dictionary<string, string>();

            if (optionsByServiceType.TryGetValue(fedexType, out var option))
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

    private static FedExRatedShipmentDetail? SelectBestRatedDetail(
        List<FedExRatedShipmentDetail>? details,
        string ratePreference,
        string requestCurrency)
    {
        if (details is not { Count: > 0 })
        {
            return null;
        }

        if (string.Equals(ratePreference, RatePreferenceList, StringComparison.OrdinalIgnoreCase))
        {
            return details.FirstOrDefault(r =>
                       string.Equals(r.RateType, "LIST", StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(r.Currency ?? r.ShipmentRateDetail?.Currency, requestCurrency, StringComparison.OrdinalIgnoreCase))
                   ?? details.FirstOrDefault(r =>
                       string.Equals(r.RateType, "LIST", StringComparison.OrdinalIgnoreCase))
                   ?? details.FirstOrDefault(r =>
                       string.Equals(r.RateType, "PREFERRED_CURRENCY", StringComparison.OrdinalIgnoreCase))
                   ?? details.FirstOrDefault(r =>
                       string.Equals(r.RateType, "ACCOUNT", StringComparison.OrdinalIgnoreCase))
                   ?? details[0];
        }

        return details.FirstOrDefault(r =>
                   string.Equals(r.RateType, "ACCOUNT", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(r.Currency ?? r.ShipmentRateDetail?.Currency, requestCurrency, StringComparison.OrdinalIgnoreCase))
               ?? details.FirstOrDefault(r =>
                   string.Equals(r.RateType, "PREFERRED_CURRENCY", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(r.Currency ?? r.ShipmentRateDetail?.Currency, requestCurrency, StringComparison.OrdinalIgnoreCase))
               ?? details.FirstOrDefault(r =>
                   string.Equals(r.RateType, "ACCOUNT", StringComparison.OrdinalIgnoreCase))
               ?? details.FirstOrDefault(r =>
                   string.Equals(r.RateType, "PREFERRED_CURRENCY", StringComparison.OrdinalIgnoreCase))
               ?? details.FirstOrDefault(r =>
                   string.Equals(r.RateType, "LIST", StringComparison.OrdinalIgnoreCase))
               ?? details[0];
    }

    private static DateTime? ParseEstimatedDeliveryDate(FedExRateReplyDetail detail)
    {
        var candidates = new[]
        {
            detail.Commit?.DateDetail?.DayFormat,
            detail.Commit?.DateDetail?.DayCxsFormat,
            detail.OperationalDetail?.CommitDate
        };

        foreach (var raw in candidates)
        {
            if (!string.IsNullOrWhiteSpace(raw) &&
                DateTime.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static int? ParseTransitDays(FedExRateReplyDetail detail, DateTime? estimatedDelivery)
    {
        var candidates = new[]
        {
            detail.Commit?.TransitDays?.MinimumTransitTime,
            detail.Commit?.TransitDays?.MaximumTransitTime,
            detail.Commit?.TransitTime,
            detail.OperationalDetail?.TransitTime,
            detail.Commit?.TransitDays?.Description
        };

        foreach (var candidate in candidates)
        {
            if (TryParseTransitDayValue(candidate, out var days))
            {
                return days;
            }
        }

        if (estimatedDelivery.HasValue)
        {
            var today = DateTime.UtcNow.Date;
            var target = estimatedDelivery.Value.Date;
            if (target > today)
            {
                var businessDays = 0;
                for (var cursor = today.AddDays(1); cursor <= target; cursor = cursor.AddDays(1))
                {
                    if (cursor.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                    {
                        businessDays++;
                    }
                }

                return Math.Max(1, businessDays);
            }
        }

        return null;
    }

    private static bool TryParseTransitDayValue(string? raw, out int days)
    {
        days = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out days) && days > 0)
        {
            return true;
        }

        if (TransitTimeWordMap.TryGetValue(trimmed, out days))
        {
            return true;
        }

        // Handle descriptive strings like "3 Business Days"
        var firstToken = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (!string.IsNullOrEmpty(firstToken) &&
            int.TryParse(firstToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out days) &&
            days > 0)
        {
            return true;
        }

        return false;
    }

    private static string? BuildTransitDescription(FedExRateReplyDetail detail, int? transitDays, DateTime? estimatedDelivery)
    {
        if (!string.IsNullOrWhiteSpace(detail.Commit?.TransitDays?.Description) &&
            !TransitTimeWordMap.ContainsKey(detail.Commit.TransitDays.Description.Trim()) &&
            !int.TryParse(detail.Commit.TransitDays.Description.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return detail.Commit.TransitDays.Description.Trim();
        }

        if (transitDays is > 0)
        {
            return $"Estimated {transitDays.Value} business day(s)";
        }

        if (detail.Commit?.DateDetail?.DayOfWeek != null && estimatedDelivery.HasValue)
        {
            return $"Estimated delivery: {detail.Commit.DateDetail.DayOfWeek}, {estimatedDelivery.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        }

        if (estimatedDelivery.HasValue)
        {
            return $"Estimated delivery: {estimatedDelivery.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        }

        return null;
    }

    private static List<FedExPackageLineItem> BuildPackages(ShippingQuoteRequest request, bool useImperial)
    {
        var weightUnits = useImperial ? "LB" : "KG";
        var dimUnits = useImperial ? "IN" : "CM";

        if (request.Packages.Count > 0)
        {
            return request.Packages.Select(p =>
            {
                var convertedWeight = useImperial ? p.WeightKg * PoundsPerKilogram : p.WeightKg;
                var weight = Math.Max(MinWeight, Math.Round(convertedWeight, 2, MidpointRounding.AwayFromZero));

                var hasDimensions = p.LengthCm.HasValue && p.WidthCm.HasValue && p.HeightCm.HasValue
                    && p.LengthCm.Value > 0 && p.WidthCm.Value > 0 && p.HeightCm.Value > 0;

                FedExDimensions? dimensions = null;
                if (hasDimensions)
                {
                    var length = useImperial ? p.LengthCm!.Value / CentimetersPerInch : p.LengthCm!.Value;
                    var width = useImperial ? p.WidthCm!.Value / CentimetersPerInch : p.WidthCm!.Value;
                    var height = useImperial ? p.HeightCm!.Value / CentimetersPerInch : p.HeightCm!.Value;

                    dimensions = new FedExDimensions
                    {
                        Length = Math.Max(1, (int)Math.Ceiling(length)),
                        Width = Math.Max(1, (int)Math.Ceiling(width)),
                        Height = Math.Max(1, (int)Math.Ceiling(height)),
                        Units = dimUnits
                    };
                }

                return new FedExPackageLineItem
                {
                    GroupPackageCount = 1,
                    Weight = new FedExWeight
                    {
                        Units = weightUnits,
                        Value = weight
                    },
                    Dimensions = dimensions
                };
            }).ToList();
        }

        var totalWeightKg = request.Items
            .Where(i => i.IsShippable)
            .Sum(i => i.TotalWeightKg ?? 0m);

        var fallbackWeightKg = Math.Max(FallbackTotalWeightKg, totalWeightKg);
        var fallbackWeight = useImperial ? fallbackWeightKg * PoundsPerKilogram : fallbackWeightKg;

        return
        [
            new FedExPackageLineItem
            {
                GroupPackageCount = 1,
                Weight = new FedExWeight
                {
                    Units = weightUnits,
                    Value = Math.Max(MinWeight, Math.Round(fallbackWeight, 2, MidpointRounding.AwayFromZero))
                }
            }
        ];
    }

    private static List<string>? BuildStreetLines(Locality.Models.Address? address)
    {
        if (address == null)
        {
            return null;
        }

        List<string> lines = [];
        if (!string.IsNullOrWhiteSpace(address.AddressOne))
        {
            lines.Add(address.AddressOne.Trim());
        }

        if (!string.IsNullOrWhiteSpace(address.AddressTwo))
        {
            lines.Add(address.AddressTwo.Trim());
        }

        return lines.Count > 0 ? lines : null;
    }

    private static string? NormalizeStateCode(string? regionCode)
    {
        if (string.IsNullOrWhiteSpace(regionCode))
        {
            return null;
        }

        var trimmed = regionCode.Trim().ToUpperInvariant();
        return trimmed.Length > 2 ? trimmed[..2] : trimmed;
    }

    private static string? TrimOrNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string FormatFedExError(FedExError error)
    {
        var code = string.IsNullOrWhiteSpace(error.Code) ? "FEDEX_ERROR" : error.Code.Trim();
        var message = string.IsNullOrWhiteSpace(error.Message) ? "Unknown FedEx error" : error.Message.Trim();
        return $"{code}: {message}";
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

    private void ReplaceConfig(FedExConfig? newConfig)
    {
        FedExConfig? previousConfig;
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

    private sealed record FedExConfig(
        FedExApiClient ApiClient,
        string PickupType,
        string RatePreference,
        bool ResidentialDelivery);
}
