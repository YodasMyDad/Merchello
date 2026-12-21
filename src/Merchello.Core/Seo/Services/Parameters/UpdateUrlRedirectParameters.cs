namespace Merchello.Core.Seo.Services.Parameters;

public class UpdateUrlRedirectParameters
{
    public Guid Id { get; init; }
    public string SourcePath { get; init; } = string.Empty;
    public string TargetPath { get; init; } = string.Empty;
    public int StatusCode { get; init; } = 301;
    public string? Culture { get; init; }
    public Guid? ProductRootId { get; init; }
}
