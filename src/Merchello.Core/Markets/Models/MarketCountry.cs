namespace Merchello.Core.Markets.Models;

/// <summary>
/// ISO-2 country membership row belonging to a <see cref="Market"/>.
/// </summary>
public class MarketCountry
{
    public Guid MarketId { get; set; }

    public string CountryCode { get; set; } = string.Empty;

    public Market? Market { get; set; }
}
