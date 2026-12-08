namespace Merchello.Core.Localization.Dtos;

public class ProductRootTranslationDto
{
    public Guid ProductRootId { get; set; }
    public string Culture { get; set; } = string.Empty;
    public string? RootName { get; set; }
    public string? RootUrl { get; set; }
    public string? PageTitle { get; set; }
    public string? MetaDescription { get; set; }
    public string? Description { get; set; }
    public string? ElementPropertyDataJson { get; set; }
    public List<OptionTranslationItemDto> OptionTranslations { get; set; } = [];
    public List<OptionValueTranslationItemDto> OptionValueTranslations { get; set; } = [];
}
