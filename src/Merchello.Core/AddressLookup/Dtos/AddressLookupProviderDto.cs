namespace Merchello.Core.AddressLookup.Dtos;

/// <summary>
/// DTO for address lookup provider information.
/// </summary>
public class AddressLookupProviderDto
{
    public required string Alias { get; init; }

    public required string DisplayName { get; init; }

    public string? Icon { get; init; }

    public string? IconSvg { get; init; }

    public string? Description { get; init; }

    public bool RequiresApiCredentials { get; init; }

    public string? SetupInstructions { get; init; }

    public IReadOnlyCollection<string>? SupportedCountries { get; init; }

    public bool IsActive { get; init; }

    public bool IsStoreOverride { get; init; }

    public bool InheritsGlobal { get; init; }

    /// <summary>
    /// True when the current store runs this provider on the global settings
    /// </summary>
    public bool UsesGlobalConfiguration { get; init; }

    /// <summary>The stored settings cannot be read. A provider that needs credentials is off until they are entered again.</summary>
    public bool HasUnreadableConfiguration { get; init; }

    /// <summary>
    /// The store has no settings and runs on the provider's defaults, while the global settings are different. Staff can
    /// choose the global settings, or save this store's own.
    /// </summary>
    public bool NeedsSettingsChoice { get; init; }

    /// <summary>
    /// True when there are global settings that the current store can use instead of its own
    /// </summary>
    public bool HasGlobalConfiguration { get; init; }

    /// <summary>
    /// Keys of the fields that the global settings fill in. The values are never sent to a store
    /// </summary>
    public List<string> GlobalConfigurationKeys { get; init; } = [];

    /// <summary>
    /// Labels of the required fields that are missing from the store's own settings
    /// </summary>
    public List<string> MissingConfigurationFields { get; init; } = [];

    public bool IsConfigured { get; init; }

    public Dictionary<string, string>? Configuration { get; init; }
}
