namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// What an imported order line takes from the product it is linked to.
/// </summary>
internal sealed record OrderProduct(Guid ProductId, string? Sku, decimal CostOfGoods, Guid TaxGroupId);
