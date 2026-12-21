namespace Merchello.Core.Seo.Dtos;

public class UpdateUrlRedirectDto
{
    public string SourcePath { get; set; } = string.Empty;
    public string TargetPath { get; set; } = string.Empty;
    public int StatusCode { get; set; } = 301;
    public string? Culture { get; set; }
    public Guid? ProductRootId { get; set; }
}
