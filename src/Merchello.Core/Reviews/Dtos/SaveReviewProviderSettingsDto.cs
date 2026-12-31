namespace Merchello.Core.Reviews.Dtos;

public class SaveReviewProviderSettingsDto
{
    public Dictionary<string, string> Configuration { get; set; } = [];

    /// <summary>
    /// In a store: true uses the global settings, false uses the submitted ones, null decides from what was submitted.
    /// A store never mixes its own settings with the global ones
    /// </summary>
    public bool? UseGlobalConfiguration { get; set; }
}
