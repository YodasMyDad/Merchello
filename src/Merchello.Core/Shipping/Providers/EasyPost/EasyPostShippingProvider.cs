using System.Globalization;
using System.Text.Json;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.EasyPost.Models;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Shipping.Providers.EasyPost;

/// <summary>
/// EasyPost multi-carrier shipping provider with real-time rate quotes via EasyPost API v2.
/// </summary>
public class EasyPostShippingProvider(
    IOptions<MerchelloSettings> settings,
    IExchangeRateCache exchangeRateCache,
    ICurrencyService currencyService,
    IHttpClientFactory? httpClientFactory = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : ShippingProviderBase(currencyService), IDisposable
{
    private const decimal OuncesPerKilogram = 35.27396195m;
    private const decimal CentimetersPerInch = 2.54m;
    private const decimal MinParcelWeightOz = 0.1m;
    private const decimal FallbackTotalWeightKg = 0.5m;

    private const string RateTypeAccount = "rate";
    private const string RateTypeList = "list_rate";
    private const string RateTypeRetail = "retail_rate";

    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IExchangeRateCache _exchangeRateCache = exchangeRateCache;
    private readonly ICurrencyService _currencyService = currencyService;
    private readonly IHttpClientFactory? _httpClientFactory = httpClientFactory;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;
    private readonly Lock _configLock = new();

    private volatile EasyPostConfig? _config;
    private int _disposed;

    /// <inheritdoc />
    public override ShippingProviderMetadata Metadata => new()
    {
        Key = "easypost",
        DisplayName = "EasyPost",
        Icon = Constants.ShippingProviders.Icons.Truck,
        IconSvg = ProviderBrandLogoCatalog.EasyPost,
        Description = "Multi-carrier real-time shipping rates via EasyPost API v2 (USPS, UPS, FedEx, DHL, and 100+ carriers)",
        SupportsRealTimeRates = true,
        SupportsTracking = true,
        SupportsLabelGeneration = false,
        SupportsDeliveryDateSelection = false,
        SupportsInternational = true,
        RequiresFullAddress = true,
        RatesIncludeTax = false,
        SetupInstructions = """
            ## EasyPost API Setup Instructions

            ### 1. Create an EasyPost Account

            1. Go to [easypost.com](https://www.easypost.com) and create an account
            2. Connect the shipping carriers you want to quote under **Account Settings → Carrier Accounts**

            ### 2. Get Your API Key

            1. Navigate to **Account Settings → API Keys**
            2. Copy your **Test API Key** (`EZTK...`) for testing or your **Production API Key** (`EZAK...`) for live rates
            3. EasyPost uses the same API endpoint for both test and live keys; the key prefix determines the mode

            ### 3. Configure Optional Settings

            - **Rate Type**: Choose between your negotiated/account `rate` (default), `list_rate`, or `retail_rate`
            - **Carrier Account IDs**: Optionally restrict rate lookups to specific carrier accounts (comma-separated, e.g., `ca_1234,ca_5678`)
            - **Residential Delivery**: Marks destination addresses as residential (`to_address.residential = true`) for carriers that apply residential surcharges

            ### 4. Multi-Package Support

            - Single-package quotes use `POST /v2/shipments`
            - Multi-package quotes automatically use `POST /v2/orders` to return combined multi-parcel rates
            - Metric weights and dimensions are automatically converted to ounces and inches
            - Duplicate carrier/service quotes across multiple carrier accounts are deduplicated automatically (cheapest rate kept)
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
        new ShippingServiceType { Code = "USPS:GroundAdvantage", DisplayName = "USPS Ground Advantage", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "USPS:Priority", DisplayName = "USPS Priority", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "USPS:Express", DisplayName = "USPS Priority Mail Express", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "UPS:Ground", DisplayName = "UPS Ground", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "UPS:3DaySelect", DisplayName = "UPS 3 Day Select", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "UPS:2ndDayAir", DisplayName = "UPS 2nd Day Air", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "UPS:NextDayAir", DisplayName = "UPS Next Day Air", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "UPS:WorldwideExpress", DisplayName = "UPS Worldwide Express", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "UPS:WorldwideExpedited", DisplayName = "UPS Worldwide Expedited", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "FedEx:FEDEX_GROUND", DisplayName = "FedEx Ground", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "FedEx:FEDEX_2_DAY", DisplayName = "FedEx 2Day", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "FedEx:STANDARD_OVERNIGHT", DisplayName = "FedEx Standard Overnight", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "FedEx:PRIORITY_OVERNIGHT", DisplayName = "FedEx Priority Overnight", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "DHLExpress:ExpressWorldwideNonDoc", DisplayName = "DHL Express Worldwide", ProviderKey = "easypost" },
        new ShippingServiceType { Code = "CanadaPost:ExpeditedParcel", DisplayName = "Canada Post Expedited Parcel", ProviderKey = "easypost" }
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
                Description = "Your EasyPost API Key (EZTK... for test mode or EZAK... for production)",
                FieldType = ConfigurationFieldType.Password,
                IsSensitive = true,
                IsRequired = true,
                Placeholder = "EZTK..."
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.RateType,
                Label = "Rate Type",
                Description = "EasyPost rate price tier to use for quotes (falls back to Account Rate if unavailable)",
                FieldType = ConfigurationFieldType.Select,
                IsRequired = false,
                DefaultValue = RateTypeAccount,
                Options =
                [
                    new SelectOption { Value = RateTypeAccount, Label = "Account Rate (rate)" },
                    new SelectOption { Value = RateTypeList, Label = "List Rate (list_rate)" },
                    new SelectOption { Value = RateTypeRetail, Label = "Retail Rate (retail_rate)" }
                ]
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.CarrierAccountIds,
                Label = "Carrier Account IDs (Optional)",
                Description = "Optional comma-separated EasyPost carrier account IDs to restrict rate quotes (e.g., ca_xxx,ca_yyy)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "ca_xxx,ca_yyy"
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.ResidentialDelivery,
                Label = "Residential Delivery",
                Description = "Mark destination addresses as residential for carriers that apply residential surcharges",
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
                Description = "Display name shown to customers (optional, defaults to carrier service name)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "e.g., USPS Priority Mail"
            },
            new ProviderConfigurationField
            {
                Key = Constants.ShippingProviders.ConfigKeys.Markup,
                Label = "Markup %",
                Description = "Percentage to add to EasyPost rates (e.g., 10 for 10%)",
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

        EasyPostConfig? newConfig = null;

        if (!string.IsNullOrWhiteSpace(configuration?.SettingsJson))
        {
            try
            {
                var settings = ParseSettings(configuration.SettingsJson);
                var apiKey = settings?.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ApiKey)?.Trim();
                if (settings != null && !string.IsNullOrWhiteSpace(apiKey))
                {
                    var configuredRateType = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.RateType)?.Trim().ToLowerInvariant();
                    var rateType = configuredRateType is RateTypeList or RateTypeRetail
                        ? configuredRateType
                        : RateTypeAccount;

                    var carrierAccountIdsRaw = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.CarrierAccountIds);
                    var carrierAccountIds = ParseCommaSeparatedList(carrierAccountIdsRaw);
                    var residentialDelivery = settings.GetValueOrDefault(Constants.ShippingProviders.ConfigKeys.ResidentialDelivery)
                        ?.Equals("true", StringComparison.OrdinalIgnoreCase) ?? false;

                    var apiClient = _httpClientFactory != null
                        ? new EasyPostApiClient(_httpClientFactory.CreateClient("EasyPost"), apiKey, carrierAccountIds)
                        : new EasyPostApiClient(apiKey, carrierAccountIds);

                    newConfig = new EasyPostConfig(apiClient, rateType, residentialDelivery);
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
                Errors = ["EasyPost provider is not configured. Please add an API key."]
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

            var fromAddress = BuildFromAddress(request.OriginAddress);
            var toAddress = BuildToAddress(request.DestinationAddress, request, config.ResidentialDelivery);
            var parcels = BuildParcels(request);

            var response = parcels.Count == 1
                ? await config.ApiClient.GetShipmentRatesAsync(fromAddress, toAddress, parcels[0], cancellationToken, requestCurrency)
                : await config.ApiClient.GetOrderRatesAsync(fromAddress, toAddress, parcels, cancellationToken, requestCurrency);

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

            if (response.Rates != null)
            {
                var rateLookup = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);
                var missingCurrencyErrors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var rate in response.Rates)
                {
                    if (string.IsNullOrWhiteSpace(rate.Carrier) || string.IsNullOrWhiteSpace(rate.Service))
                    {
                        continue;
                    }

                    if (!TryResolveRateAmount(rate, config.RateType, out var totalCost, out var carrierCurrency))
                    {
                        continue;
                    }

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
                                    $"No exchange rate available to convert EasyPost rates from {carrierCurrency} to {requestCurrency}.");
                            }

                            continue;
                        }

                        totalCost = _currencyService.Round(totalCost * conversionRate.Value, requestCurrency);
                    }
                    else
                    {
                        totalCost = _currencyService.Round(totalCost, requestCurrency);
                    }

                    var carrier = rate.Carrier.Trim();
                    var service = rate.Service.Trim();
                    var serviceCode = $"{carrier}:{service}";
                    var knownServiceType = ServiceTypeLookup.GetValueOrDefault(serviceCode);
                    var serviceName = knownServiceType?.DisplayName ?? $"{carrier} {service}";

                    var deliveryDays = rate.DeliveryDays ?? rate.EstDeliveryDays;
                    TimeSpan? transitTime = deliveryDays is > 0
                        ? TimeSpan.FromDays(deliveryDays.Value)
                        : null;

                    DateTime? estimatedDelivery = null;
                    if (!string.IsNullOrWhiteSpace(rate.DeliveryDate) &&
                        DateTime.TryParse(
                            rate.DeliveryDate,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind,
                            out var parsedDeliveryDate))
                    {
                        estimatedDelivery = parsedDeliveryDate;
                    }
                    else if (transitTime.HasValue)
                    {
                        estimatedDelivery = DateTime.UtcNow.Date.AddDays(transitTime.Value.TotalDays);
                    }

                    var extendedProperties = new Dictionary<string, string>
                    {
                        ["carrier"] = carrier
                    };

                    if (!string.IsNullOrWhiteSpace(rate.Id))
                    {
                        extendedProperties["rateId"] = rate.Id.Trim();
                    }

                    if (!string.IsNullOrWhiteSpace(rate.CarrierAccountId))
                    {
                        extendedProperties["carrierAccountId"] = rate.CarrierAccountId.Trim();
                    }

                    if (rate.DeliveryDateGuaranteed.HasValue)
                    {
                        extendedProperties["deliveryDateGuaranteed"] = rate.DeliveryDateGuaranteed.Value ? "true" : "false";
                    }

                    var trackingUrlTemplate = ResolveTrackingUrlTemplate(carrier);
                    if (!string.IsNullOrWhiteSpace(trackingUrlTemplate))
                    {
                        extendedProperties["trackingUrlTemplate"] = trackingUrlTemplate;
                    }

                    var serviceType = knownServiceType ?? new ShippingServiceType
                    {
                        Code = serviceCode,
                        DisplayName = serviceName,
                        ProviderKey = Metadata.Key
                    };

                    var candidate = new ShippingServiceLevel
                    {
                        ServiceCode = serviceCode,
                        ServiceName = serviceName,
                        TotalCost = totalCost,
                        CurrencyCode = requestCurrency,
                        TransitTime = transitTime,
                        EstimatedDeliveryDate = estimatedDelivery,
                        Description = BuildTransitDescription(deliveryDays, estimatedDelivery),
                        ServiceType = serviceType,
                        ExtendedProperties = extendedProperties
                    };

                    // Keep cheapest quote when multiple carrier accounts return the same Carrier:Service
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

            if (serviceLevels.Count == 0 && errors.Count == 0)
            {
                var diagnosticMessages = CollectDiagnosticMessages(response);
                foreach (var msg in diagnosticMessages)
                {
                    var prefix = !string.IsNullOrWhiteSpace(msg.Carrier) ? $"{msg.Carrier}: " : string.Empty;
                    errors.Add($"{prefix}{msg.Message!.Trim()}");
                }
            }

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
                Errors = [$"EasyPost API error: {ex.Message}"],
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
                Errors = [$"Error getting EasyPost rates: {ex.Message}"],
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

    private static bool TryResolveRateAmount(
        EasyPostRate rate,
        string rateType,
        out decimal amount,
        out string currency)
    {
        if (string.Equals(rateType, RateTypeList, StringComparison.OrdinalIgnoreCase) &&
            TryParseNonNegativeDecimal(rate.ListRate, out amount))
        {
            currency = NormalizeCurrency(rate.ListCurrency, rate.Currency);
            return true;
        }

        if (string.Equals(rateType, RateTypeRetail, StringComparison.OrdinalIgnoreCase) &&
            TryParseNonNegativeDecimal(rate.RetailRate, out amount))
        {
            currency = NormalizeCurrency(rate.RetailCurrency, rate.Currency);
            return true;
        }

        if (TryParseNonNegativeDecimal(rate.Rate, out amount))
        {
            currency = NormalizeCurrency(rate.Currency, null);
            return true;
        }

        amount = 0m;
        currency = "USD";
        return false;
    }

    private static bool TryParseNonNegativeDecimal(string? raw, out decimal value)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            decimal.TryParse(raw.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out value) &&
            value >= 0m)
        {
            return true;
        }

        value = 0m;
        return false;
    }

    private static string NormalizeCurrency(string? preferred, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            return preferred.Trim().ToUpperInvariant();
        }

        if (!string.IsNullOrWhiteSpace(fallback))
        {
            return fallback.Trim().ToUpperInvariant();
        }

        return "USD";
    }

    private static EasyPostAddress BuildFromAddress(Address? origin)
    {
        return new EasyPostAddress
        {
            Name = TrimOrNull(origin?.Name),
            Company = TrimOrNull(origin?.Company),
            Street1 = TrimOrNull(origin?.AddressOne),
            Street2 = TrimOrNull(origin?.AddressTwo),
            City = TrimOrNull(origin?.TownCity),
            State = TrimOrNull(origin?.CountyState?.RegionCode),
            Zip = TrimOrNull(origin?.PostalCode),
            Country = !string.IsNullOrWhiteSpace(origin?.CountryCode)
                ? origin.CountryCode.Trim().ToUpperInvariant()
                : "US",
            Phone = TrimOrNull(origin?.Phone),
            Email = TrimOrNull(origin?.Email)
        };
    }

    private static IEnumerable<EasyPostMessage> CollectDiagnosticMessages(EasyPostRateResponse response)
    {
        if (response.Messages is { Count: > 0 })
        {
            return response.Messages.Where(m => !string.IsNullOrWhiteSpace(m.Message));
        }

        if (response.Shipments is { Count: > 0 })
        {
            return response.Shipments
                .Where(s => s.Messages is { Count: > 0 })
                .SelectMany(s => s.Messages!)
                .Where(m => !string.IsNullOrWhiteSpace(m.Message));
        }

        return [];
    }

    private static string? ResolveTrackingUrlTemplate(string carrier)
    {
        return carrier.Trim().ToLowerInvariant() switch
        {
            "usps" => "https://tools.usps.com/go/TrackConfirmAction?tLabels={trackingNumber}",
            "ups" or "upsdap" or "upsmailinnovations" => "https://www.ups.com/track?tracknum={trackingNumber}",
            "fedex" or "fedexdefault" or "fedexsmartpost" => "https://www.fedex.com/fedextrack/?trknbr={trackingNumber}",
            "dhlexpress" or "dhl" or "dhlecommerce" => "https://www.dhl.com/en/express/tracking.html?AWB={trackingNumber}",
            "canadapost" => "https://www.canadapost-postescanada.ca/track-reperage/en#/search?searchFor={trackingNumber}",
            "royalmail" => "https://www.royalmail.com/track-your-item#/tracking-results/{trackingNumber}",
            "dpd" or "dpduk" => "https://track.dpd.co.uk/parcels/{trackingNumber}",
            "australiapost" => "https://auspost.com.au/mypost/track/#/details/{trackingNumber}",
            "purolator" => "https://www.purolator.com/en/shipping/tracker?pin={trackingNumber}",
            "ontrac" or "lasership" => "https://www.ontrac.com/tracking/?number={trackingNumber}",
            "evri" or "hermes" => "https://www.evri.com/track/parcel/{trackingNumber}",
            "gls" => "https://gls-group.com/GROUP/en/parcel-tracking?match={trackingNumber}",
            _ => null
        };
    }

    private static EasyPostAddress BuildToAddress(
        Address? destination,
        ShippingQuoteRequest request,
        bool residentialDelivery)
    {
        var countryCode = !string.IsNullOrWhiteSpace(destination?.CountryCode)
            ? destination.CountryCode
            : request.CountryCode;

        return new EasyPostAddress
        {
            Name = TrimOrNull(destination?.Name),
            Company = TrimOrNull(destination?.Company),
            Street1 = TrimOrNull(destination?.AddressOne),
            Street2 = TrimOrNull(destination?.AddressTwo),
            City = TrimOrNull(destination?.TownCity ?? request.City),
            State = TrimOrNull(destination?.CountyState?.RegionCode ?? request.RegionCode),
            Zip = TrimOrNull(destination?.PostalCode ?? request.PostalCode),
            Country = !string.IsNullOrWhiteSpace(countryCode)
                ? countryCode.Trim().ToUpperInvariant()
                : null,
            Phone = TrimOrNull(destination?.Phone),
            Email = TrimOrNull(destination?.Email),
            Residential = residentialDelivery ? true : null
        };
    }

    private static List<EasyPostParcel> BuildParcels(ShippingQuoteRequest request)
    {
        if (request.Packages.Count > 0)
        {
            return request.Packages.Select(pkg =>
            {
                var weightOz = Math.Max(MinParcelWeightOz, Math.Round(pkg.WeightKg * OuncesPerKilogram, 2));
                var hasDimensions = pkg.LengthCm.HasValue && pkg.WidthCm.HasValue && pkg.HeightCm.HasValue
                    && pkg.LengthCm.Value > 0m && pkg.WidthCm.Value > 0m && pkg.HeightCm.Value > 0m;

                return new EasyPostParcel
                {
                    Weight = weightOz,
                    Length = hasDimensions ? Math.Round(pkg.LengthCm!.Value / CentimetersPerInch, 2) : null,
                    Width = hasDimensions ? Math.Round(pkg.WidthCm!.Value / CentimetersPerInch, 2) : null,
                    Height = hasDimensions ? Math.Round(pkg.HeightCm!.Value / CentimetersPerInch, 2) : null
                };
            }).ToList();
        }

        var totalWeightKg = request.Items
            .Where(i => i.IsShippable)
            .Sum(i => i.TotalWeightKg ?? 0m);

        var fallbackWeightKg = Math.Max(FallbackTotalWeightKg, totalWeightKg);

        return
        [
            new EasyPostParcel
            {
                Weight = Math.Max(MinParcelWeightOz, Math.Round(fallbackWeightKg * OuncesPerKilogram, 2))
            }
        ];
    }

    private static string? BuildTransitDescription(int? deliveryDays, DateTime? estimatedDelivery)
    {
        if (deliveryDays is > 0)
        {
            return $"Estimated {deliveryDays.Value} business day(s)";
        }

        if (estimatedDelivery.HasValue)
        {
            return $"Estimated delivery: {estimatedDelivery.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        }

        return null;
    }

    private static IReadOnlyList<string> ParseCommaSeparatedList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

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

    private void ReplaceConfig(EasyPostConfig? newConfig)
    {
        EasyPostConfig? previousConfig;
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

    private sealed record EasyPostConfig(
        EasyPostApiClient ApiClient,
        string RateType,
        bool ResidentialDelivery);
}
