namespace Merchello.Core.Localization.Dtos;

public class SimpleEntityTranslationDto
{
    public Guid EntityId { get; set; }
    public string Culture { get; set; } = string.Empty;
    public string? Name { get; set; }
}
