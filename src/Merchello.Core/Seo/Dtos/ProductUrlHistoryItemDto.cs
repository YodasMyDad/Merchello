using Merchello.Core.Seo.Models;

namespace Merchello.Core.Seo.Dtos;

public class ProductUrlHistoryItemDto
{
    public Guid Id { get; set; }
    public Guid ProductRootId { get; set; }
    public string? ProductName { get; set; }
    public string? CurrentRootUrl { get; set; }
    public Guid? ProductId { get; set; }
    public string? Culture { get; set; }
    public string PreviousPath { get; set; } = string.Empty;
    public string NewPath { get; set; } = string.Empty;
    public ProductUrlChangeKind ChangeKind { get; set; }
    public string ChangeKindLabel { get; set; } = string.Empty;
    public ProductUrlChangeResolution Resolution { get; set; }
    public string ResolutionLabel { get; set; } = string.Empty;
    public string ResolutionCssClass { get; set; } = string.Empty;
    public Guid? UrlRedirectId { get; set; }
    public int? ActiveRedirectStatusCode { get; set; }
    public string? ActiveRedirectTargetPath { get; set; }
    public string? ChangedBy { get; set; }
    public DateTime DateChangedUtc { get; set; }
    public DateTime? ResolvedAtUtc { get; set; }
    public string? ResolvedBy { get; set; }
}
