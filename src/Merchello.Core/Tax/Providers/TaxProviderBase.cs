using System.Text.Json;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;

namespace Merchello.Core.Tax.Providers;

/// <summary>
/// Base class for tax providers with common functionality.
/// </summary>
public abstract class TaxProviderBase : ITaxProvider
{
    private volatile TaxProviderConfiguration? _configuration;
    private volatile IReadOnlyDictionary<string, string>? _taxGroupMappings;

    protected TaxProviderConfiguration? Configuration => _configuration;

    /// <inheritdoc />
    public abstract TaxProviderMetadata Metadata { get; }

    /// <inheritdoc />
    public virtual ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>([]);
    }

    /// <inheritdoc />
    public virtual ValueTask ConfigureAsync(
        TaxProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        _configuration = configuration;
        _taxGroupMappings = ParseTaxGroupMappings(configuration?.GetValue("taxGroupMappings"));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public abstract Task<TaxCalculationResult> CalculateOrderTaxAsync(
        TaxCalculationRequest request,
        CancellationToken cancellationToken = default);

    /// <inheritdoc />
    public virtual Task<TaxProviderValidationResult> ValidateConfigurationAsync(
        CancellationToken cancellationToken = default)
    {
        // Default implementation - always valid for providers without API credentials
        return Task.FromResult(TaxProviderValidationResult.Valid());
    }

    /// <inheritdoc />
    public virtual Task<ShippingTaxConfigurationResult> GetShippingTaxConfigurationAsync(
        string countryCode,
        string? stateCode,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(ShippingTaxConfigurationResult.ProviderCalculated());
    }

    /// <summary>
    /// Gets a configuration value by key.
    /// </summary>
    protected string? GetConfigValue(string key) => Configuration?.GetValue(key);

    /// <summary>
    /// Gets a required configuration value by key.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when the configuration value is missing.</exception>
    protected string GetRequiredConfigValue(string key)
    {
        var value = Configuration?.GetValue(key);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                $"Required configuration value '{key}' is missing for tax provider '{Metadata.Alias}'.");
        }
        return value;
    }

    /// <summary>
    /// Gets a configuration value as boolean (defaults to false).
    /// </summary>
    protected bool GetConfigBool(string key, bool defaultValue = false)
    {
        var value = Configuration?.GetValue(key);
        return bool.TryParse(value, out var result) ? result : defaultValue;
    }

    /// <summary>
    /// Gets a configuration value as integer.
    /// </summary>
    protected int GetConfigInt(string key, int defaultValue = 0)
    {
        var value = Configuration?.GetValue(key);
        return int.TryParse(value, out var result) ? result : defaultValue;
    }

    /// <summary>
    /// Gets the provider-specific tax code for a TaxGroup from configuration.
    /// </summary>
    /// <param name="taxGroupId">The TaxGroup ID to look up</param>
    /// <returns>The mapped tax code, or null if no mapping exists</returns>
    protected string? GetTaxCodeForTaxGroup(Guid? taxGroupId)
    {
        if (!taxGroupId.HasValue)
        {
            return null;
        }

        var mappings = _taxGroupMappings;
        if (mappings == null || mappings.Count == 0)
        {
            return null;
        }

        return mappings.GetValueOrDefault(taxGroupId.Value.ToString());
    }

    /// <summary>
    /// Parses a serialized <c>taxGroupMappings</c> JSON dictionary into an immutable case-insensitive lookup.
    /// </summary>
    protected static IReadOnlyDictionary<string, string> ParseTaxGroupMappings(string? mappingsJson)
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

    /// <summary>
    /// Gets the provider-specific shipping tax code from configuration.
    /// </summary>
    /// <returns>The configured shipping tax code, or null to use default</returns>
    protected string? GetShippingTaxCode()
    {
        var code = GetConfigValue("shippingTaxCode");
        return string.IsNullOrWhiteSpace(code) ? null : code.Trim();
    }
}
