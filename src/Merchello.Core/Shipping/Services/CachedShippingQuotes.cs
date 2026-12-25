using Merchello.Core.Shipping.Providers;

namespace Merchello.Core.Shipping.Services;

/// <summary>
/// Quotes as they are kept in the cache. The cache is told how long to keep an entry before its content is known, so an
/// entry with a failed carrier in it carries its own, shorter time.
/// </summary>
internal sealed record CachedShippingQuotes(List<ShippingRateQuote> Quotes, DateTimeOffset UseUntil);
