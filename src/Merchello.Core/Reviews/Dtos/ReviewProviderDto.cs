namespace Merchello.Core.Reviews.Dtos;

public class ReviewProviderDto
{
    public string Alias { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string? Icon { get; set; }

    public string? IconSvg { get; set; }

    public string? Description { get; set; }

    public bool SupportsNativeReviews { get; set; }

    public bool SupportsProductReviews { get; set; }

    public bool SupportsStoreReviews { get; set; }

    public bool SupportsInvitations { get; set; }

    public bool SupportsPhotoUploads { get; set; }

    public string? SetupInstructions { get; set; }

    public bool IsActive { get; set; }

    public bool IsConfigured { get; set; }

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

    public Dictionary<string, string>? Configuration { get; set; }
}
