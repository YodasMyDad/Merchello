using Merchello.Tests.TestInfrastructure;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// A test on the real Shopify exports in src/Merchello.Site/App_Data/ProductSync/jitsunami. The folder is git-ignored, so the
/// test is skipped, with the reason, on every other computer and in CI.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class LocalShopifyExportsFactAttribute : FactAttribute
{
    private static readonly string[] Files = ["products_export_1.csv", "inventory_export_1.csv", "customers_export.csv", "orders_export_1.csv"];

    public LocalShopifyExportsFactAttribute() => Skip = Folder == null ? "Needs the real Shopify exports, which are not in the repository." : null;

    /// <summary>The folder with the four files, or null when one is missing.</summary>
    internal static string? Folder { get; } = Find();

    private static string? Find()
    {
        var folder = Path.Combine(RepositoryRoot.Path, "src", "Merchello.Site", "App_Data", "ProductSync", "jitsunami");
        return Files.All(f => File.Exists(Path.Combine(folder, f))) ? folder : null;
    }
}
