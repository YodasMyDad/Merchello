namespace Merchello.Core.Localization.Dtos;

public class LanguagesOverviewDto
{
    public bool IsMultiLanguage { get; set; }
    public string DefaultCulture { get; set; } = "en-US";
    public List<ConfiguredLanguageDto> Languages { get; set; } = [];
}
