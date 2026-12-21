namespace Merchello.Core.Seo.Services.Parameters;

public class ActivateRedirectFromHistoryParameters
{
    public Guid HistoryId { get; init; }
    public int StatusCode { get; init; } = 301;
    public string? TargetPathOverride { get; init; }
    public string? ActorName { get; init; }
}
