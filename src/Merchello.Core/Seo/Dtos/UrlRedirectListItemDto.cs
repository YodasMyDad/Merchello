namespace Merchello.Core.Seo.Dtos;

public class UrlRedirectListItemDto
{
    public Guid Id { get; set; }
    public Guid? StoreId { get; set; }
    public string? Culture { get; set; }
    public string SourcePath { get; set; } = string.Empty;
    public string TargetPath { get; set; } = string.Empty;
    public int StatusCode { get; set; } = 301;
    public Guid? ProductRootId { get; set; }
    public string? ProductName { get; set; }
    public bool IsFromHistory { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime DateCreatedUtc { get; set; }
    public DateTime DateUpdatedUtc { get; set; }
}
