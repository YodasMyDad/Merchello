namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// A product that a bundle consists of, and how many of it are in one bundle.
/// </summary>
internal sealed record BundlePart(Guid ProductId, string Sku, int Quantity);
