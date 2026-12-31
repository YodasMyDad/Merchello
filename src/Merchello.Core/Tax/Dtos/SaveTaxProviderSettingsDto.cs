namespace Merchello.Core.Tax.Dtos;

/// <summary>
/// DTO for saving tax provider configuration.
/// </summary>
public class SaveTaxProviderSettingsDto
{
    public Dictionary<string, string> Configuration { get; set; } = [];

    /// <summary>
    /// In a store: true uses the global settings, false uses the submitted ones, null decides from what was submitted.
    /// A store never mixes its own settings with the global ones
    /// </summary>
    public bool? UseGlobalConfiguration { get; set; }
}
