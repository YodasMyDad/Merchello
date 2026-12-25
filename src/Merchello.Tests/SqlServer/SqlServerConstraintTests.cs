using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Paired filtered unique indexes: one for Global rows (no store) and one for rows that belong to a store.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerConstraintTests(SqlServerFixture fixture)
{
    private const int DuplicateKey = 2601;

    [SqlServerFact]
    public async Task InvoiceNumber_IsUniqueInsideOneStoreAndInsideGlobal_ButNotAcrossThem()
    {
        var services = fixture.ResetServices();
        var storeA = Guid.NewGuid();
        var storeB = Guid.NewGuid();

        await AddInvoiceAsync(services, null);
        await AddInvoiceAsync(services, storeA);
        await AddInvoiceAsync(services, storeB);

        await ShouldBeRejectedAsync(() => AddInvoiceAsync(services, null));
        await ShouldBeRejectedAsync(() => AddInvoiceAsync(services, storeA));
    }

    [SqlServerFact]
    public async Task TaxGroupRate_IsUniqueForACountry_WithAndWithoutARegion()
    {
        var services = fixture.ResetServices();
        var data = services.CreateDataBuilder();
        var taxGroup = data.CreateTaxGroup();
        await data.SaveChangesAsync();

        await AddRateAsync(null);
        await AddRateAsync("CA");
        await AddRateAsync("NY");

        await ShouldBeRejectedAsync(() => AddRateAsync(null));
        await ShouldBeRejectedAsync(() => AddRateAsync("CA"));

        async Task AddRateAsync(string? regionCode)
        {
            await using var db = services.CreateDbContext();
            db.TaxGroupRates.Add(new TaxGroupRate { Id = Guid.NewGuid(), TaxGroupId = taxGroup.Id, CountryCode = "US", RegionCode = regionCode, TaxPercentage = 5m });
            await db.SaveChangesAsync();
        }
    }

    private static async Task AddInvoiceAsync(ServiceTestFixture services, Guid? storeId)
    {
        await using var db = services.CreateDbContext();
        var data = new TestDataBuilder(db, services.GetService<Core.Shared.Services.Interfaces.ICurrencyService>());
        var invoice = data.CreateInvoice();
        invoice.InvoiceNumber = "INV-0001";
        invoice.StoreId = storeId;
        await db.SaveChangesAsync();
    }

    private static async Task ShouldBeRejectedAsync(Func<Task> insert)
    {
        var exception = await Should.ThrowAsync<DbUpdateException>(insert);
        exception.InnerException.ShouldBeOfType<SqlException>().Number.ShouldBe(DuplicateKey);
    }
}
