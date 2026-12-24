using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services;

/// <summary>
/// What decides whether a variant can be bought, and which variant of a product is the default. Used for the real
/// change and to tell the reviewer of an AI proposal about it beforehand.
/// </summary>
internal sealed record DefaultVariantCandidate(
    Guid Id,
    bool IsDefault,
    bool IsForSale,
    bool SellsWithoutOwnStock,
    decimal Price,
    IReadOnlyList<VariantStockFigures> Stock)
{
    public static DefaultVariantCandidate From(Product variant, DateTime nowUtc) => new(
        variant.Id,
        variant.Default,
        variant.AvailableForPurchase && variant.CanPurchase,
        ProductService.SellsWithoutOwnStock(variant),
        variant.GetEffectiveSalePricing(nowUtc).EffectivePrice,
        (variant.ProductWarehouses ?? []).Select(VariantStockFigures.From).ToList());

    /// <summary>
    /// Whether the variant can be bought, based on its availability flags and the stock checkout would find: one of the
    /// product's warehouses must be untracked, or have stock or backorder capacity.
    /// </summary>
    /// <param name="productWarehouseIds">The warehouses of the product.</param>
    public bool CanBeBought(IReadOnlySet<Guid> productWarehouseIds)
    {
        if (!IsForSale)
        {
            return false;
        }

        if (SellsWithoutOwnStock || (productWarehouseIds.Count == 0 && Stock.Count == 0))
        {
            return true;
        }

        return Stock.Any(s =>
            (productWarehouseIds.Count == 0 || productWarehouseIds.Contains(s.WarehouseId)) &&
            (!s.TrackStock ||
             s.Stock - s.ReservedStock > 0 ||
             (s.AllowBackorder && (!s.BackorderLimit.HasValue || (long)s.Stock + s.BackorderLimit.Value - s.ReservedStock > 0))));
    }

    /// <summary>
    /// The variant that becomes the default when the current default cannot be bought: the cheapest one that can.
    /// <see langword="null"/> when the default stays.
    /// </summary>
    public static DefaultVariantCandidate? FindReplacement(
        IReadOnlyCollection<DefaultVariantCandidate> variants,
        IReadOnlySet<Guid> productWarehouseIds)
    {
        var current = variants.FirstOrDefault(v => v.IsDefault);
        return current == null || current.CanBeBought(productWarehouseIds)
            ? null
            : variants
                .Where(v => v.Id != current.Id && v.CanBeBought(productWarehouseIds))
                .OrderBy(v => v.Price)
                .ThenBy(v => v.Id)
                .FirstOrDefault();
    }
}
