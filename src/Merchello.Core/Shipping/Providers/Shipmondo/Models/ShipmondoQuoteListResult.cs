namespace Merchello.Core.Shipping.Providers.Shipmondo.Models;

/// <summary>
/// Internal result wrapper for Shipmondo POST /quotes/list responses.
/// </summary>
public class ShipmondoQuoteListResult
{
    public List<ShipmondoQuote> Quotes { get; set; } = [];

    public List<string> Errors { get; set; } = [];
}
