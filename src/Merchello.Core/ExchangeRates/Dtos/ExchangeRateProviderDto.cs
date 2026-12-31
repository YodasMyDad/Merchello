namespace Merchello.Core.ExchangeRates.Dtos;

/// <summary>
/// Exchange rate provider with metadata and active status
/// </summary>
public class ExchangeRateProviderDto
{
    public required string Alias { get; set; }
    public required string DisplayName { get; set; }
    public string? Icon { get; set; }
    public string? Description { get; set; }
    public bool SupportsHistoricalRates { get; set; }
    public string[] SupportedCurrencies { get; set; } = [];

    /// <summary>
    /// Whether this provider is the active exchange rate provider
    /// (only one provider can be active at a time)
    /// </summary>
    public bool IsActive { get; set; }

    public bool IsStoreOverride { get; set; }

    public bool InheritsGlobal { get; set; }

    /// <summary>
    /// True when the current store runs this provider on the global settings
    /// </summary>
    public bool UsesGlobalConfiguration { get; set; }

    /// <summary>The stored settings cannot be read. A provider that needs credentials is off until they are entered again.</summary>
    public bool HasUnreadableConfiguration { get; set; }

    /// <summary>
    /// The store has no settings and runs on the provider's defaults, while the global settings are different. Staff can
    /// choose the global settings, or save this store's own.
    /// </summary>
    public bool NeedsSettingsChoice { get; set; }

    /// <summary>
    /// True when there are global settings that the current store can use instead of its own
    /// </summary>
    public bool HasGlobalConfiguration { get; set; }

    /// <summary>
    /// Keys of the fields that the global settings fill in. The values are never sent to a store
    /// </summary>
    public List<string> GlobalConfigurationKeys { get; set; } = [];

    /// <summary>
    /// Labels of the required fields that are missing from the store's own settings
    /// </summary>
    public List<string> MissingConfigurationFields { get; set; } = [];

    /// <summary>
    /// When rates were last fetched from this provider
    /// </summary>
    public DateTime? LastFetchedAt { get; set; }

    /// <summary>
    /// Provider configuration (API keys, etc.) - sensitive values masked
    /// </summary>
    public Dictionary<string, string>? Configuration { get; set; }
}
