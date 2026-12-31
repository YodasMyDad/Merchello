using Merchello.Core.DataSync.Models;
using Merchello.Tests.TestInfrastructure;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Products take as long as all other types together, so the single cells are in <see cref="ProductCellsBlankCellMatrixTests"/>.
/// </summary>
public class ProductColumnsBlankCellMatrixTests(ServiceTestFixture fixture) : BlankCellMatrixTestBase(fixture)
{
    internal static readonly BlankCellSource Products =
        new(DataSyncEntityType.Products, "Handle", (fixture, copies) => new ProductImportSafetyTests(fixture).SeedAwkwardCatalogAsync(copies), Copies: 8);

    private protected override BlankCellSource Source => Products;

    private protected override Task CheckAsync(BlankCellMatrix matrix) => matrix.CheckColumnsAsync();
}
