namespace Merchello.Core.Search.Dtos;

/// <summary>
/// Request payload to save settings for a search provider (P5.4).
/// </summary>
public class SaveSearchProviderSettingsDto
{
    public Dictionary<string, string?> Configuration { get; set; } = [];
}
