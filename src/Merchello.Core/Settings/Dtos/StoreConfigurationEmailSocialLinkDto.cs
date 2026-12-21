namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// DTO for a store email footer social link.
/// </summary>
public class StoreConfigurationEmailSocialLinkDto
{
    public string Platform { get; set; } = string.Empty;

    public string? Label { get; set; }

    public string Url { get; set; } = string.Empty;
}
