namespace Merchello.Core.Seo.Services.Parameters;

public class DismissProductUrlChangeParameters
{
    public Guid? HistoryId { get; init; }
    public Guid? ProductRootId { get; init; }
    public string? ResolvedBy { get; init; }
}
