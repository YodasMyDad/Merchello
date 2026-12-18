namespace Merchello.Core.Seo.Models;

/// <summary>
/// Runtime match returned when a request path matches an active <see cref="UrlRedirect"/>.
/// </summary>
public sealed class ResolvedUrlRedirect
{
    public required string TargetPath { get; init; }
    public int StatusCode { get; init; } = 301;
    public Guid? ProductRootId { get; init; }
}
