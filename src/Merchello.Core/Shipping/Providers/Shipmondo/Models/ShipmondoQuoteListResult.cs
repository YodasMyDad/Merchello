namespace Merchello.Core.Shipping.Providers.Shipmondo.Models;

/// <summary>
/// Internal result wrapper for Shipmondo POST /quotes/list responses.
/// </summary>
public class ShipmondoQuoteListResult
{
    public List<ShipmondoQuote> Quotes { get; set; } = [];

    public List<string> Errors { get; set; } = [];

    /// <summary>
    /// Set when the answer means that the service itself has a problem.
    /// </summary>
    public CarrierOutageKind? Outage { get; set; }
}
