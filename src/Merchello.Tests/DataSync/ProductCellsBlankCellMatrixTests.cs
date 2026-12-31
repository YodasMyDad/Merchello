using Merchello.Tests.TestInfrastructure;

namespace Merchello.Tests.DataSync;

/// <summary>
/// The other half of <see cref="ProductColumnsBlankCellMatrixTests"/>.
/// </summary>
public class ProductCellsBlankCellMatrixTests(ServiceTestFixture fixture) : BlankCellMatrixTestBase(fixture)
{
    private protected override BlankCellSource Source => ProductColumnsBlankCellMatrixTests.Products;

    private protected override Task CheckAsync(BlankCellMatrix matrix) => matrix.CheckCellsAsync();
}
