namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// A "Price / market" column of the file and the price list it belongs to.
/// </summary>
internal sealed record ProductMarketPriceColumn(string PriceHeader, string? CompareAtHeader, Guid PriceListId, string CurrencyCode);
