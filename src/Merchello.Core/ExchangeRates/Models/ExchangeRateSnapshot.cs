namespace Merchello.Core.ExchangeRates.Models;

public record ExchangeRateSnapshot(
    string ProviderAlias,
    string BaseCurrency,
    Dictionary<string, decimal> Rates,
    DateTime TimestampUtc)
{
    /// <summary>
    /// When the rates of this base currency were fetched. Null when that is unknown. Not the same as
    /// <see cref="TimestampUtc"/>, which is the provider's own time.
    /// </summary>
    public DateTime? FetchedAtUtc { get; init; }
}

