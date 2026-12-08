namespace Merchello.Core.Markets.Models;

/// <summary>
/// Input request for <see cref="Services.Interfaces.IPriceResolutionService"/> (single source of truth for Market &amp; Price List pricing).
/// </summary>
public class PriceResolutionRequest
{
    public required Guid ProductId { get; init; }

    public required decimal BasePriceInStoreCurrency { get; init; }

    public decimal? CompareAtPriceInStoreCurrency { get; init; }

    public required string StoreCurrencyCode { get; init; }

    public required string TargetCurrencyCode { get; init; }

    public int Quantity { get; init; } = 1;

    public string? CountryCode { get; init; }

    public Guid? MarketId { get; init; }

    public Guid? CustomerId { get; init; }

    public IReadOnlyCollection<Guid>? CustomerSegmentIds { get; init; }

    public IReadOnlyCollection<Guid>? MemberGroupKeys { get; init; }

    public IReadOnlyCollection<string>? MemberGroupNames { get; init; }

    public bool StorePricesIncludeTax { get; init; }
}
