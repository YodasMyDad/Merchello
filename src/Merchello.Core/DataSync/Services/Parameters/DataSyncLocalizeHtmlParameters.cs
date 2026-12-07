using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Parameters;

public class DataSyncLocalizeHtmlParameters
{
    public required Guid RunId { get; init; }
    public required string Handle { get; init; }
    public string? RawHtml { get; init; }
    public bool LocalizeShopifyCdnImages { get; init; } = true;
    public required int ParentMediaId { get; init; }
    public bool ContinueOnFailure { get; init; } = true;
    public required List<DataSyncIssue> Issues { get; init; }
    public required Dictionary<string, Guid?> SessionCache { get; init; }
}
