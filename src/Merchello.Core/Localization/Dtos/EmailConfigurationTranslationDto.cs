namespace Merchello.Core.Localization.Dtos;

public class EmailConfigurationTranslationDto
{
    public Guid EmailConfigurationId { get; set; }
    public string Culture { get; set; } = string.Empty;
    public string? SubjectExpression { get; set; }
    public string? TemplatePath { get; set; }
    public string? BodyTemplate { get; set; }
}
