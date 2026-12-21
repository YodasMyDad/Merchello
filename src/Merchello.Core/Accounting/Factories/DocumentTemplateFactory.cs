using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Accounting.Factories;

/// <summary>
/// Factory for creating <see cref="DocumentTemplate"/> entities.
/// </summary>
public class DocumentTemplateFactory
{
    public DocumentTemplate Create(
        string alias,
        string name,
        DocumentTemplateType templateType,
        DocumentEntityType entityType,
        DocumentOutputFormat outputFormat,
        string? description = null,
        string? viewPath = null,
        string? templateContent = null,
        bool isDefault = false,
        bool isEnabled = true,
        int sortOrder = 0,
        DocumentTemplatePdfSettings? pdfSettings = null)
    {
        var now = DateTime.UtcNow;
        return new DocumentTemplate
        {
            Id = GuidExtensions.NewSequentialGuid,
            Alias = alias.Trim().ToLowerInvariant(),
            Name = name.Trim(),
            Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
            TemplateType = templateType,
            EntityType = entityType,
            OutputFormat = outputFormat,
            ViewPath = string.IsNullOrWhiteSpace(viewPath) ? null : viewPath.Trim(),
            TemplateContent = string.IsNullOrWhiteSpace(templateContent) ? null : templateContent,
            PdfSettings = pdfSettings,
            IsDefault = isDefault,
            IsEnabled = isEnabled,
            SortOrder = sortOrder,
            DateCreated = now,
            DateUpdated = now
        };
    }
}
