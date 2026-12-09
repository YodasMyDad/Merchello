using Merchello.Core.Email.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Localization.Models;

/// <summary>
/// Per-culture localized subject expression, template path, or inline body override for an <see cref="EmailConfiguration"/> (P4.3).
/// </summary>
public class EmailConfigurationTranslation
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid EmailConfigurationId { get; set; }

    public string Culture { get; set; } = string.Empty;

    public string? SubjectExpression { get; set; }

    public string? TemplatePath { get; set; }

    public string? BodyTemplate { get; set; }

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;

    public EmailConfiguration? EmailConfiguration { get; set; }
}
