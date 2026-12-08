namespace Merchello.Core.Accounting.Models;

/// <summary>
/// Rendered binary document or export output ready for download or attachment.
/// </summary>
public class RenderedDocumentResult
{
    public required byte[] Content { get; init; }
    public required string ContentType { get; init; }
    public required string FileName { get; init; }
}
