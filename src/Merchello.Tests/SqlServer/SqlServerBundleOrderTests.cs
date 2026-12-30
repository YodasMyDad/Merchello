using Merchello.Core.Accounting.Services;
using Merchello.Tests.Accounting.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerBundleOrderTests(SqlServerFixture fixture)
{
    /// <summary>
    /// The plate is only named in what the order wrote down about its bundle, which SQL Server has to search.
    /// </summary>
    [SqlServerFact]
    public async Task PartTakenOutOfABundle_IsStillFoundOnTheOpenOrder()
    {
        var services = fixture.ResetServices();
        var shop = await new BundleShop(services).OpenAsync();
        var order = await shop.OrderAsync(units: 2);
        await shop.ChangeSetAsync("other part");
        await using var db = services.CreateDbContext();
        var plateId = await db.Products.Where(p => p.Sku == "PLATE").Select(p => p.Id).SingleAsync();

        var reserved = await OrderStock.GetReservedAtProviderAsync(db, db.Orders, plateId, CancellationToken.None);

        reserved.ShouldContain(item => item.OrderId == order.Id && item.ProductId == plateId && item.Quantity == 2);
    }
}
