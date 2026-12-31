using Merchello.Core.DataSync.Models;
using Merchello.Core.Products.Dtos;

namespace Merchello.Core.DataSync.Services;

/// <summary>
/// Import files describe one parcel. A change is applied to the first package only, so the dimensions the file does not
/// mention and the other packages of the item stay as they are.
/// </summary>
internal static class DataSyncPackageChanges
{
    /// <summary>
    /// Returns the new package list of the variant, or null when nothing changes.
    /// </summary>
    public static List<ProductPackageDto>? Apply(
        IReadOnlyList<ProductPackageDto> variantPackages,
        IReadOnlyList<ProductPackageDto> rootPackages,
        DataSyncCellChange<decimal?> weightKg,
        DataSyncCellChange<decimal?> lengthCm,
        DataSyncCellChange<decimal?> widthCm,
        DataSyncCellChange<decimal?> heightCm)
    {
        if (!weightKg.IsChange && !lengthCm.IsChange && !widthCm.IsChange && !heightCm.IsChange)
        {
            return null;
        }

        var packages = (variantPackages.Count > 0 ? variantPackages : rootPackages).Select(Copy).ToList();
        if (packages.Count == 0)
        {
            packages.Add(new ProductPackageDto());
        }

        var first = packages[0];
        first.Weight = weightKg.Or(first.Weight > 0m ? first.Weight : rootPackages.FirstOrDefault()?.Weight) ?? 0m;
        first.LengthCm = lengthCm.Or(first.LengthCm);
        first.WidthCm = widthCm.Or(first.WidthCm);
        first.HeightCm = heightCm.Or(first.HeightCm);
        return packages;
    }

    public static ProductPackageDto? Effective(
        IReadOnlyList<ProductPackageDto> variantPackages,
        IReadOnlyList<ProductPackageDto> rootPackages) =>
        variantPackages.Count > 0 ? variantPackages[0] : rootPackages.FirstOrDefault();

    private static ProductPackageDto Copy(ProductPackageDto package) =>
        new()
        {
            Weight = package.Weight,
            LengthCm = package.LengthCm,
            WidthCm = package.WidthCm,
            HeightCm = package.HeightCm
        };
}
