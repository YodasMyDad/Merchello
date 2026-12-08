namespace Merchello.Core.Localization.Dtos;

public class ConfiguredLanguageDto
{
    public string IsoCode { get; set; } = string.Empty;
    public string CultureName { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
}
