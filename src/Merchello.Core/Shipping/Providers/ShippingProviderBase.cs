using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Shipping.Providers;

/// <summary>
/// Base class for shipping providers with default implementations for optional methods.
/// </summary>
public abstract class ShippingProviderBase : IShippingProvider
{
    protected ShippingProviderBase(ICurrencyService currencyService)
    {
        CurrencyService = currencyService;
    }

    protected ICurrencyService CurrencyService { get; }

    /// <summary>
    /// Stored configuration after ConfigureAsync is called.
    /// </summary>
    protected ShippingProviderConfiguration? Configuration { get; private set; }

    /// <inheritdoc />
    public abstract ShippingProviderMetadata Metadata { get; }

    /// <inheritdoc />
    public virtual ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult(Enumerable.Empty<ProviderConfigurationField>());
    }

    /// <inheritdoc />
    public virtual ValueTask<IEnumerable<ProviderConfigurationField>> GetMethodConfigFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult(Enumerable.Empty<ProviderConfigurationField>());
    }

    /// <inheritdoc />
    /// <remarks>
    /// Default implementation returns an empty list for providers without service types (e.g., flat-rate).
    /// External providers (FedEx, UPS) should override to return their supported service types.
    /// </remarks>
    public virtual ValueTask<IReadOnlyList<ShippingServiceType>> GetSupportedServiceTypesAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IReadOnlyList<ShippingServiceType>>(Array.Empty<ShippingServiceType>());
    }

    /// <inheritdoc />
    public virtual ValueTask ConfigureAsync(ShippingProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        Configuration = configuration;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public abstract bool IsAvailableFor(ShippingQuoteRequest request);

    /// <inheritdoc />
    public abstract Task<ShippingRateQuote?> GetRatesAsync(ShippingQuoteRequest request,
        CancellationToken cancellationToken = default);

    /// <inheritdoc />
    /// <remarks>
    /// Default implementation calls GetRatesAsync and filters results by service type.
    /// External providers should override to filter at the API level for efficiency.
    /// </remarks>
    public virtual async Task<ShippingRateQuote?> GetRatesForServicesAsync(
        ShippingQuoteRequest request,
        IReadOnlyList<string> serviceTypes,
        IReadOnlyList<ShippingOptionSnapshot> shippingOptions,
        CancellationToken cancellationToken = default)
    {
        // Default: get all rates and filter
        var quote = await GetRatesAsync(request, cancellationToken);
        if (quote == null)
            return null;

        // Filter to only requested service types using the concrete ServiceType property
        var serviceTypeSet = new HashSet<string>(serviceTypes, StringComparer.OrdinalIgnoreCase);
        var filteredLevels = quote.ServiceLevels
            .Where(sl =>
            {
                // Primary: use the concrete ServiceType property
                if (sl.ServiceType?.Code is not null && serviceTypeSet.Contains(sl.ServiceType.Code))
                {
                    return true;
                }

                // Fallback for flat-rate providers without service types: match ServiceCode directly
                return serviceTypeSet.Contains(sl.ServiceCode);
            })
            .ToList();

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
    /// <remarks>
    /// Default implementation returns null, signalling that this provider does not support
    /// dynamic service discovery. Override in external providers (FedEx, UPS) to query
    /// carrier APIs for available services on a route.
    /// </remarks>
    public virtual Task<IReadOnlyList<ShippingServiceType>?> GetAvailableServicesAsync(
        string originCountryCode,
        string originPostalCode,
        string destinationCountryCode,
        string? destinationPostalCode = null,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<ShippingServiceType>?>(null);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Default implementation calls GetRatesAsync, then applies warehouse config
    /// (exclusions and markup). External providers should override for efficiency
    /// if they can filter at the API level.
    /// </remarks>
    public virtual async Task<ShippingRateQuote?> GetRatesForAllServicesAsync(
        ShippingQuoteRequest request,
        WarehouseProviderConfig warehouseConfig,
        CancellationToken cancellationToken = default)
    {
        var quote = await GetRatesAsync(request, cancellationToken);
        if (quote == null)
        {
            return null;
        }

        // Apply warehouse config: exclusions and markup
        var filteredLevels = quote.ServiceLevels
            .Where(sl => !warehouseConfig.IsServiceExcluded(sl.ServiceType?.Code ?? sl.ServiceCode))
            .Select(sl => ApplyMarkup(sl, warehouseConfig, request.CurrencyCode))
            .ToList();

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

    /// <summary>
    /// Applies markup from warehouse config to a service level.
    /// </summary>
    protected ShippingServiceLevel ApplyMarkup(ShippingServiceLevel sl, WarehouseProviderConfig config, string? currencyCode = null)
    {
        var serviceCode = sl.ServiceType?.Code ?? sl.ServiceCode;
        var markupPercent = config.GetMarkupForService(serviceCode);

        if (markupPercent == 0m)
        {
            return sl;
        }

        var markedUpCost = Math.Max(0m, sl.TotalCost * (1 + (markupPercent / 100m)));
        var roundingCurrency = !string.IsNullOrWhiteSpace(sl.CurrencyCode)
            ? sl.CurrencyCode
            : currencyCode ?? string.Empty;
        return new ShippingServiceLevel
        {
            ServiceCode = sl.ServiceCode,
            ServiceName = sl.ServiceName,
            TotalCost = CurrencyService.Round(markedUpCost, roundingCurrency),
            CurrencyCode = sl.CurrencyCode,
            TransitTime = sl.TransitTime,
            EstimatedDeliveryDate = sl.EstimatedDeliveryDate,
            Description = sl.Description,
            ServiceType = sl.ServiceType,
            ExtendedProperties = sl.ExtendedProperties
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// Default implementation returns empty list (no delivery date selection).
    /// Override to provide available delivery dates.
    /// </remarks>
    public virtual Task<List<DateTime>> GetAvailableDeliveryDatesAsync(
        ShippingQuoteRequest request,
        ShippingServiceLevel serviceLevel,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<List<DateTime>>([]);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Default implementation returns 0 (no surcharge).
    /// Override to calculate date-specific surcharges.
    /// </remarks>
    public virtual Task<decimal> CalculateDeliveryDateSurchargeAsync(
        ShippingQuoteRequest request,
        ShippingServiceLevel serviceLevel,
        DateTime requestedDate,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(0m);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Default implementation returns true (all dates valid).
    /// Override to validate specific dates.
    /// </remarks>
    public virtual Task<bool> ValidateDeliveryDateAsync(
        ShippingQuoteRequest request,
        ShippingServiceLevel serviceLevel,
        DateTime requestedDate,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(true);
    }
}
