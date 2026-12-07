using System.Globalization;
using System.Text.Json;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.FedEx.Models;
using Merchello.Core.Shared.Providers;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Shipping.Providers.FedEx;

/// <summary>
/// FedEx shipping provider with real-time rate quotes via FedEx REST API.
/// </summary>
public class FedExShippingProvider(
    IOptions<MerchelloSettings> settings,
    IExchangeRateCache exchangeRateCache,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : ShippingProviderBase(currencyService), IDisposable
{
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IExchangeRateCache _exchangeRateCache = exchangeRateCache;
    private readonly ICurrencyService _currencyService = currencyService;
    private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private FedExApiClient? _apiClient;
    private bool _disposed;

    /// <inheritdoc />
    public override ShippingProviderMetadata Metadata => new()
    {
        Key = "fedex",
        DisplayName = "FedEx",
        Icon = Constants.ShippingProviders.Icons.Truck,
        IconSvg = ProviderBrandLogoCatalog.FedEx,
        Description = "Real-time FedEx shipping rates via FedEx REST API",
        SupportsRealTimeRates = true,
        SupportsTracking = true,
        SupportsLabelGeneration = false,
        SupportsDeliveryDateSelection = false,
        SupportsInternational = true,
        RequiresFullAddress = true,
        SetupInstructions = """
            ## FedEx API Setup Instructions

            ### 1. Create a FedEx Developer Account

            1. Go to [developer.fedex.com](https://developer.fedex.com)
            2. Click "Sign Up" and create an account
            3. Verify your email address

            ### 2. Create an API Project

            1. Log into the FedEx Developer Portal
            2. Go to "My Projects" → "Create a Project"
            3. Select the APIs you need:
               - **Rate API** (required for shipping quotes)
               - **Track API** (optional, for tracking)
            4. Complete the project setup

            ### 3. Get Your Credentials

            After project approval, you'll receive:
            - **API Key** (Client ID)
            - **Secret Key** (Client Secret)
            - **Account Number** (from your FedEx account)
            - Optional **Child Key/Child Secret** for CSP or parent-child OAuth setups

            ### 4. Testing

            Use the Sandbox environment for testing:
            - Use your own **API Key** and **Secret Key** from the Developer Portal
            - Use the FedEx test account number for sandbox requests:
              - **Test Account Number:** `740561073`
              - **Test Meter Number:** `118794267`
            - Test with sample addresses before going live

            > **Note:** Do not use your production account number in sandbox mode.
            > The test account number above is provided by FedEx for sandbox testing.

            ### 5. Going Live

            1. Complete FedEx production access requirements
            2. Switch to "Production" environment in settings
            3. Update credentials with production API keys
            4. Replace the test account number with your actual FedEx account number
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
    /// Static list of FedEx service types. Defined once and reused for both
    /// GetSupportedServiceTypesAsync and rate response mapping.
    /// </summary>
    private static readonly IReadOnlyList<ShippingServiceType> SupportedServiceTypes =
    [
        new ShippingServiceType { Code = "FEDEX_GROUND", DisplayName = "FedEx Ground", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "FEDEX_2_DAY", DisplayName = "FedEx 2Day", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "FEDEX_2_DAY_AM", DisplayName = "FedEx 2Day A.M.", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "STANDARD_OVERNIGHT", DisplayName = "FedEx Standard Overnight", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "PRIORITY_OVERNIGHT", DisplayName = "FedEx Priority Overnight", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "FIRST_OVERNIGHT", DisplayName = "FedEx First Overnight", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "INTERNATIONAL_ECONOMY", DisplayName = "FedEx International Economy", ProviderKey = "fedex" },
        new ShippingServiceType { Code = "INTERNATIONAL_PRIORITY", DisplayName = "FedEx International Priority", ProviderKey = "fedex" }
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
                Description = "Your FedEx Account Number",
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

        // Dispose existing resources before reconfiguring
        DisposeApiClient();

        if (configuration?.SettingsJson == null)
        {
            return;
        }

        try
        {
            var settings = JsonSerializer.Deserialize<Dictionary<string, string>>(configuration.SettingsJson);
            if (settings == null)
            {
                return;
            }

            var clientId = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ClientId);
            var clientSecret = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ClientSecret);
            var accountNumber = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.AccountNumber);
            var environment = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.Environment) ?? Constants.ShippingProviders.Environments.Sandbox;
            var childKey = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ChildKey);
            var childSecret = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ChildSecret);
            var configuredGrantType = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.GrantType);

            if (string.IsNullOrEmpty(clientId) ||
                string.IsNullOrEmpty(clientSecret) ||
                string.IsNullOrEmpty(accountNumber))
            {
                return;
            }

            var grantType = !string.IsNullOrWhiteSpace(configuredGrantType)
                ? configuredGrantType.Trim()
                : (!string.IsNullOrWhiteSpace(childKey) && !string.IsNullOrWhiteSpace(childSecret)
                    ? "csp_credentials"
                    : "client_credentials");

            var useSandbox = environment.Equals(Constants.ShippingProviders.Environments.Sandbox, StringComparison.OrdinalIgnoreCase);

            // Create API client using pooled named HttpClient when available
            _apiClient = _httpClientFactory != null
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
        }
        catch (JsonException)
        {
            // Configuration JSON is malformed - provider will remain unconfigured
            DisposeApiClient();
        }
    }

    private void DisposeApiClient()
    {
        _apiClient?.Dispose();
        _apiClient = null;
    }

    /// <inheritdoc />
    public override bool IsAvailableFor(ShippingQuoteRequest request)
    {
        // FedEx requires full address for accurate rates
        if (request.IsEstimateMode)
            return false;

        // Must be configured
        if (_apiClient == null)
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
        if (!IsAvailableFor(request))
            return null;

        if (_apiClient == null)
        {
            return new ShippingRateQuote
            {
                ProviderKey = Metadata.Key,
                ProviderName = Metadata.DisplayName,
                ServiceLevels = [],
                Errors = ["FedEx provider is not configured. Please add API credentials."]
            };
        }

        try
        {
            // Determine request currency for conversion
            var storeCurrency = _storeSettingsService != null
                ? (await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode
                : _settings.StoreCurrencyCode;
            var requestCurrency = !string.IsNullOrWhiteSpace(request.CurrencyCode)
                ? request.CurrencyCode
                : storeCurrency;
            List<string> errors = [];

            // Build origin address from warehouse
            var origin = new FedExAddress
            {
                StreetLines = BuildStreetLines(request.OriginAddress),
                City = request.OriginAddress?.TownCity,
                RegionCode = request.OriginAddress?.CountyState?.RegionCode,
                PostalCode = request.OriginAddress?.PostalCode ?? "",
                CountryCode = request.OriginAddress?.CountryCode ?? "US"
            };

            // Build destination address
            var destination = new FedExAddress
            {
                StreetLines = BuildStreetLines(request.DestinationAddress),
                City = request.DestinationAddress?.TownCity ?? request.City,
                RegionCode = request.DestinationAddress?.CountyState?.RegionCode ?? request.RegionCode,
                PostalCode = request.DestinationAddress?.PostalCode ?? request.PostalCode ?? "",
                CountryCode = request.DestinationAddress?.CountryCode ?? request.CountryCode
            };

            // Build packages from request
            var packages = BuildPackages(request);

            // Request rates for all services (no serviceType filter)
            var rateRequest = _apiClient.BuildRateRequest(origin, destination, packages);
            var response = await _apiClient.GetRatesAsync(rateRequest, cancellationToken);

            // Check for errors
            if (response.Errors?.Count > 0)
            {
                return new ShippingRateQuote
                {
                    ProviderKey = Metadata.Key,
                    ProviderName = Metadata.DisplayName,
                    ServiceLevels = [],
                    Errors = response.Errors.Select(FormatFedExError).ToList()
                };
            }

            // Build service levels from response
            List<ShippingServiceLevel> serviceLevels = [];

            if (response.Output?.RateReplyDetails != null)
            {
                var rateLookup = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);
                var missingCurrencyErrors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var detail in response.Output.RateReplyDetails)
                {
                    var ratedDetail = detail.RatedShipmentDetails?
                        .FirstOrDefault(r => r.RateType == "ACCOUNT")
                        ?? detail.RatedShipmentDetails?.FirstOrDefault();

                    if (ratedDetail == null)
                    {
                        continue;
                    }

                    var totalCost = ratedDetail.TotalNetCharge
                        ?? ratedDetail.ShipmentRateDetail?.TotalNetCharge
                        ?? 0m;

                    var fedexCurrency = ratedDetail.Currency
                        ?? ratedDetail.ShipmentRateDetail?.Currency
                        ?? "USD";

                    // Convert to request currency if needed; fail closed if exchange rate is missing or invalid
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

                    // Parse transit days
                    TimeSpan? transitTime = null;
                    if (int.TryParse(detail.Commit?.TransitDays, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days))
                    {
                        transitTime = TimeSpan.FromDays(days);
                    }

                    // Parse estimated delivery date from FedEx commit details
                    DateTime? estimatedDelivery = null;
                    if (DateTime.TryParse(detail.Commit?.DateDetail?.DayCxsFormat,
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
                    {
                        estimatedDelivery = parsedDate;
                    }
                    else if (transitTime.HasValue)
                    {
                        estimatedDelivery = DateTime.UtcNow.Date.AddDays(transitTime.Value.TotalDays);
                    }

                    // Resolve the concrete service type from our defined list
                    var serviceType = ServiceTypeLookup.GetValueOrDefault(detail.ServiceType);

                    serviceLevels.Add(new ShippingServiceLevel
                    {
                        ServiceCode = detail.ServiceType,
                        ServiceName = serviceType?.DisplayName ?? detail.ServiceName ?? detail.ServiceType,
                        TotalCost = totalCost,
                        CurrencyCode = requestCurrency,
                        TransitTime = transitTime,
                        EstimatedDeliveryDate = estimatedDelivery,
                        Description = BuildTransitDescription(detail),
                        ServiceType = serviceType ?? new ShippingServiceType
                        {
                            Code = detail.ServiceType,
                            DisplayName = detail.ServiceName ?? detail.ServiceType,
                            ProviderKey = Metadata.Key
                        },
                        ExtendedProperties = new Dictionary<string, string>
                        {
                            ["trackingUrlTemplate"] = "https://www.fedex.com/fedextrack/?trknbr={trackingNumber}"
                        }
                    });
                }
            }

            // Sort by cost
            serviceLevels = serviceLevels.OrderBy(s => s.TotalCost).ToList();

            return new ShippingRateQuote
            {
                ProviderKey = Metadata.Key,
                ProviderName = Metadata.DisplayName,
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
                ServiceLevels = [],
                Errors = [$"FedEx API error: {ex.Message}"]
            };
        }
        catch (Exception ex)
        {
            return new ShippingRateQuote
            {
                ProviderKey = Metadata.Key,
                ProviderName = Metadata.DisplayName,
                ServiceLevels = [],
                Errors = [$"Error getting FedEx rates: {ex.Message}"]
            };
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Overrides the base implementation to filter FedEx results by service type
    /// and apply per-method markup from ProviderSettings.
    /// </remarks>
    public override async Task<ShippingRateQuote?> GetRatesForServicesAsync(
        ShippingQuoteRequest request,
        IReadOnlyList<string> serviceTypes,
        IReadOnlyList<ShippingOptionSnapshot> shippingOptions,
        CancellationToken cancellationToken = default)
    {
        // Get all FedEx rates
        var quote = await GetRatesAsync(request, cancellationToken);
        if (quote == null)
            return null;

        // Build lookup for service type -> shipping option (deduplicated for multi-item baskets)
        var optionsByServiceType = shippingOptions
            .Where(o => !string.IsNullOrEmpty(o.ServiceType))
            .GroupBy(o => o.ServiceType!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // Filter to only requested service types and apply markup
        var serviceTypeSet = new HashSet<string>(serviceTypes, StringComparer.OrdinalIgnoreCase);
        List<ShippingServiceLevel> filteredLevels = [];

        foreach (var sl in quote.ServiceLevels)
        {
            // Get the FedEx service type from the concrete ServiceType property
            var fedexType = sl.ServiceType?.Code;
            if (fedexType is null || !serviceTypeSet.Contains(fedexType))
                continue;

            var totalCost = sl.TotalCost;
            var serviceName = sl.ServiceName;
            var extendedProps = sl.ExtendedProperties != null
                ? new Dictionary<string, string>(sl.ExtendedProperties)
                : new Dictionary<string, string>();

            // Apply markup if configured for this service type
            if (optionsByServiceType.TryGetValue(fedexType, out var option))
            {
                var markup = GetMarkupFromSettings(option.ProviderSettings);
                if (markup != 0m)
                {
                    totalCost = Math.Max(0m, sl.TotalCost * (1m + markup / 100m));
                    totalCost = _currencyService.Round(totalCost, sl.CurrencyCode);
                }

                // Use custom name from ShippingOption if provided
                if (!string.IsNullOrEmpty(option.Name))
                {
                    serviceName = option.Name;
                }

                // Add ShippingOptionId for downstream per-warehouse config lookups.
                // Keep lowercase key for backward compatibility with any existing consumers.
                var optionId = option.Id.ToString();
                extendedProps["ShippingOptionId"] = optionId;
                extendedProps["shippingOptionId"] = optionId;
            }

            // Create new service level with potentially modified values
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

        // Sort by cost
        filteredLevels = filteredLevels.OrderBy(s => s.TotalCost).ToList();

        return new ShippingRateQuote
        {
            ProviderKey = quote.ProviderKey,
            ProviderName = quote.ProviderName,
            ServiceLevels = filteredLevels,
            Errors = quote.Errors
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// FedEx approach: returns static supported service types as a fallback.
    /// The FedEx Rate API already returns only services available for the route,
    /// so dynamic filtering happens at the rate-fetching level.
    /// </remarks>
    public override Task<IReadOnlyList<ShippingServiceType>?> GetAvailableServicesAsync(
        string originCountryCode,
        string originPostalCode,
        string destinationCountryCode,
        string? destinationPostalCode = null,
        CancellationToken cancellationToken = default)
    {
        // FedEx Rate API handles service availability filtering inherently -
        // it only returns services available for the given route.
        // Return the full static list here; actual availability is determined
        // when GetRatesForAllServicesAsync calls the Rate API.
        return Task.FromResult<IReadOnlyList<ShippingServiceType>?>(SupportedServiceTypes);
    }

    /// <inheritdoc />
    /// <remarks>
    /// FedEx dynamic: gets all rates from the Rate API, then applies warehouse config
    /// (exclusions and markup). The Rate API already filters to available services for the route.
    /// </remarks>
    public override async Task<ShippingRateQuote?> GetRatesForAllServicesAsync(
        ShippingQuoteRequest request,
        WarehouseProviderConfig warehouseConfig,
        CancellationToken cancellationToken = default)
    {
        // Get all available rates from FedEx
        var quote = await GetRatesAsync(request, cancellationToken);
        if (quote == null)
        {
            return null;
        }

        // Apply warehouse config: exclusions and per-service markup
        List<ShippingServiceLevel> filteredLevels = [];

        foreach (var sl in quote.ServiceLevels)
        {
            var serviceCode = sl.ServiceType?.Code ?? sl.ServiceCode;

            // Skip excluded services
            if (warehouseConfig.IsServiceExcluded(serviceCode))
            {
                continue;
            }

            // Apply markup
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

        // Sort by cost
        filteredLevels = filteredLevels.OrderBy(s => s.TotalCost).ToList();

        return new ShippingRateQuote
        {
            ProviderKey = quote.ProviderKey,
            ProviderName = quote.ProviderName,
            ServiceLevels = filteredLevels,
            IsFallbackRate = quote.IsFallbackRate,
            FallbackReason = quote.FallbackReason,
            Errors = quote.Errors
        };
    }

    private static decimal GetMarkupFromSettings(string? providerSettingsJson)
    {
        if (string.IsNullOrEmpty(providerSettingsJson))
            return 0;

        try
        {
            var settings = JsonSerializer.Deserialize<Dictionary<string, string>>(providerSettingsJson);
            if (settings?.TryGetValue("markup", out var markupStr) == true &&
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

    private static List<FedExPackageLineItem> BuildPackages(ShippingQuoteRequest request)
    {
        // If pre-built packages exist, use them
        if (request.Packages.Count > 0)
        {
            return request.Packages.Select(p => new FedExPackageLineItem
            {
                Weight = new FedExWeight
                {
                    Units = "KG",
                    Value = p.WeightKg
                },
                Dimensions = p.LengthCm.HasValue && p.WidthCm.HasValue && p.HeightCm.HasValue
                             && p.LengthCm.Value > 0 && p.WidthCm.Value > 0 && p.HeightCm.Value > 0
                    ? new FedExDimensions
                    {
                        Length = (int)Math.Ceiling(p.LengthCm.Value),
                        Width = (int)Math.Ceiling(p.WidthCm.Value),
                        Height = (int)Math.Ceiling(p.HeightCm.Value),
                        Units = "CM"
                    }
                    : null
            }).ToList();
        }

        // Otherwise, create a single package from total weight
        var totalWeight = request.Items
            .Where(i => i.IsShippable)
            .Sum(i => i.TotalWeightKg ?? 0);

        if (totalWeight <= 0)
            totalWeight = 0.5m; // Minimum weight

        return
        [
            new FedExPackageLineItem
            {
                Weight = new FedExWeight
                {
                    Units = "KG",
                    Value = totalWeight
                }
            }
        ];
    }

    private static string? BuildTransitDescription(FedExRateReplyDetail detail)
    {
        if (detail.Commit?.TransitDays != null)
        {
            return $"Estimated {detail.Commit.TransitDays} business day(s)";
        }

        if (detail.Commit?.DateDetail?.DayCxsFormat != null)
        {
            return $"Delivery by {detail.Commit.DateDetail.DayCxsFormat}";
        }

        return null;
    }

    private static string FormatFedExError(FedExError error)
    {
        var message = error.Message ?? error.Code ?? "Unknown error";

        // Include parameter details if available (helps debugging)
        if (error.ParameterList?.Count > 0)
        {
            var parameters = string.Join(", ", error.ParameterList
                .Where(p => !string.IsNullOrEmpty(p.Key))
                .Select(p => $"{p.Key}: {p.Value}"));

            if (!string.IsNullOrEmpty(parameters))
            {
                message += $" ({parameters})";
            }
        }

        return message;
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
        if (_disposed) return;

        if (disposing)
        {
            DisposeApiClient();
        }

        _disposed = true;
    }
}
