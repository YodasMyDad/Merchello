namespace Merchello.Core.ExchangeRates.Dtos;

/// <summary>
/// Request to save exchange rate provider settings
/// </summary>
public class SaveExchangeRateProviderSettingsDto
{
    /// <summary>
    /// Configuration values (API keys, etc.)
    /// </summary>
    public Dictionary<string, string> Configuration { get; set; } = new();

    /// <summary>
    /// In a store: true uses the global settings, false uses the submitted ones, null decides from what was submitted.
    /// A store never mixes its own settings with the global ones
    /// </summary>
    public bool? UseGlobalConfiguration { get; set; }
}
