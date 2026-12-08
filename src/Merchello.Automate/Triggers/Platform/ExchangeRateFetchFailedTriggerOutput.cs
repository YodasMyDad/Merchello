namespace Merchello.Automate.Triggers.Platform;

public sealed class ExchangeRateFetchFailedTriggerOutput
{
    public string ProviderAlias { get; init; } = string.Empty;
    public string BaseCurrency { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }
    public int ConsecutiveFailureCount { get; init; }
    public DateTime OccurredAtUtc { get; init; }
}
