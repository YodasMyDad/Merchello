namespace Merchello.Core.Products.Models;

/// <summary>
/// Lightweight variant projection used for SQLite-safe in-memory smart collection rule evaluation.
/// </summary>
public class SmartCollectionVariantSnapshot
{
    public Guid VariantId { get; init; }

    public string? Sku { get; init; }

    public bool IsDefault { get; init; }

    public decimal Price { get; init; }

    public decimal? PreviousPrice { get; init; }

    public bool OnSale { get; init; }

    public bool AvailableForPurchase { get; init; }

    public bool CanPurchase { get; init; }

    public DateTime DateCreated { get; init; }

    public bool IsBundle { get; init; }

    public BundleFulfilmentMode BundleFulfilmentMode { get; init; }

    public bool HasRegularStock { get; init; }

    public string? PrimaryImage { get; init; }
}
