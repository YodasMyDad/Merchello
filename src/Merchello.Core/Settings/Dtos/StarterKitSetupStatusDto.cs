namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Describes a detected starter storefront kit that can be installed from the setup wizard
/// or the Getting Started checklist on the Overview dashboard.
/// </summary>
public class StarterKitSetupStatusDto
{
    /// <summary>
    /// Unique identifier for the starter kit (e.g., "merchello-starter-site").
    /// </summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// Friendly display name shown in the setup wizard and Getting Started checklist.
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// Summary of what installing the starter kit creates (document types, templates, pages, media).
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// True when the starter storefront content has already been imported into Umbraco.
    /// </summary>
    public bool IsInstalled { get; set; }

    /// <summary>
    /// True when the starter kit can be installed automatically in one click from the setup wizard.
    /// </summary>
    public bool CanInstallAutomatically { get; set; }

    /// <summary>
    /// True when the starter storefront works best with sample products and collections seeded first.
    /// </summary>
    public bool RecommendsSampleData { get; set; }

    /// <summary>
    /// Storefront URL to open once the starter kit is installed (e.g., "/").
    /// </summary>
    public string? StorefrontUrl { get; set; }

    /// <summary>
    /// Optional manual instructions displayed if automatic installation is unavailable or skipped.
    /// </summary>
    public string? ManualInstructions { get; set; }
}
