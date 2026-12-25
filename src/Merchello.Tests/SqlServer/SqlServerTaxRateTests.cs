using Merchello.Core.Accounting.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Tax rates can have more than two decimals: 8.875% in New York City. SQLite keeps any decimal, SQL Server only what the
/// column holds.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerTaxRateTests(SqlServerFixture fixture)
{
    [SqlServerFact]
    public async Task RatesWithThreeDecimals_AreKept()
    {
        fixture.Services.ResetDatabase();
        var builder = fixture.Services.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("New York City", 8.875m);
        var order = builder.CreateOrder();
        var line = builder.CreateLineItem(order, taxRate: 8.875m);
        await builder.SaveChangesAsync();

        await using var db = fixture.Services.CreateDbContext();
        db.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "US", RegionCode = "NY", TaxPercentage = 8.875m });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await db.TaxGroups.SingleAsync(g => g.Id == taxGroup.Id)).TaxPercentage.ShouldBe(8.875m);
        (await db.TaxGroupRates.SingleAsync(r => r.TaxGroupId == taxGroup.Id)).TaxPercentage.ShouldBe(8.875m);
        (await db.LineItems.SingleAsync(l => l.Id == line.Id)).TaxRate.ShouldBe(8.875m);
    }
}
