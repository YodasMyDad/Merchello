namespace Merchello.Core.Email.Dtos;

/// <summary>
/// DTO for email template information.
/// </summary>
public class EmailTemplateDto
{
    public string Path { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? FullPath { get; set; }
    public DateTime LastModified { get; set; }
    public string Source { get; set; } = "SiteCustom";
    public bool IsHostOverride { get; set; }
    public string? ModelTypeName { get; set; }
    public List<string> CompatibleTopics { get; set; } = [];
}
