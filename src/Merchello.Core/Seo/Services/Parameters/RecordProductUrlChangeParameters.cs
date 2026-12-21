using Merchello.Core.Seo.Models;

namespace Merchello.Core.Seo.Services.Parameters;

public class RecordProductUrlChangeParameters
{
    public Guid ProductRootId { get; init; }
    public Guid? ProductId { get; init; }
    public string? Culture { get; init; }
    public string PreviousPath { get; init; } = string.Empty;
    public string NewPath { get; init; } = string.Empty;
    public ProductUrlChangeKind ChangeKind { get; init; } = ProductUrlChangeKind.RootUrl;
    public string? ChangedBy { get; init; }
}
