using Merchello.Core.Accounting.Models;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Markets.Models;
using Merchello.Core.Settings.Factories;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerConfigImportTests(SqlServerFixture sqlServer)
{
    /// <summary>With row versions, as on Azure SQL, an import does not see the default market that another server is adding.</summary>
    [SqlServerFact]
    public async Task Import_WaitsForTheMarketOfAnotherServerThatIsNotCommittedYet()
    {
        // Its own database, because the setting is for the whole database.
        using var services = new SqlServerServiceTestFixture();
        await using var otherServer = services.CreateDbContext();
        await otherServer.Database.ExecuteSqlRawAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE");
        var store = new MerchelloStoreFactory().CreateStore("default", "Shop", "EUR", "DE", isDefault: true);
        otherServer.MerchelloStores.Add(store);
        await otherServer.SaveChangesAsync();

        await using var transaction = await otherServer.Database.BeginTransactionAsync();
        await otherServer.Database.ExecuteSqlRawAsync(
            "EXEC sp_getapplock @Resource = 'merchello:markets', @LockMode = 'Exclusive', @LockOwner = 'Transaction'");
        otherServer.Markets.Add(new Market { StoreId = store.Id, Name = "First", Alias = "first", IsDefault = true });
        await otherServer.SaveChangesAsync();

        var import = Task.Run(() => ImportAsync(services, new StoreConfigSnapshotDto
        {
            StoreSettings = null,
            Markets = [new ConfigSyncMarketDto { Alias = "second", Name = "Second", CurrencyCode = "EUR", IsDefault = true }]
        }));
        await Task.WhenAny(import, Task.Delay(TimeSpan.FromSeconds(2)));
        import.IsCompleted.ShouldBeFalse("it has to wait for the other server");
        await transaction.CommitAsync();

        await import;
        await using var db = services.CreateDbContext();
        (await db.Markets.SingleAsync(m => m.IsDefault)).Name.ShouldBe("Second");
    }

    [SqlServerFact]
    public async Task Import_SaysWhenTheDatabaseKeepsFewerDecimals()
    {
        var services = sqlServer.ResetServices();
        await using (var db = services.CreateDbContext())
        {
            db.MerchelloStores.Add(new MerchelloStoreFactory().CreateStore("default", "Shop", "EUR", "DE", isDefault: true));
            db.TaxGroups.Add(new TaxGroup { Name = "Standard", TaxPercentage = 20m });
            await db.SaveChangesAsync();
        }

        var snapshot = new StoreConfigSnapshotDto
        {
            StoreSettings = null,
            TaxGroups = [new ConfigSyncTaxGroupDto { Name = "Standard", TaxPercentage = 19.25555m, Rates = null }]
        };

        (await ImportAsync(services, snapshot)).Warnings.Single().ShouldContain("19.25555 is stored as 19.2556");

        var second = await ImportAsync(services, snapshot);
        second.UpdateCount.ShouldBe(0);
        await using var check = services.CreateDbContext();
        (await check.TaxGroups.SingleAsync()).TaxPercentage.ShouldBe(19.2556m);
    }

    private static async Task<ConfigSyncDiffResultDto> ImportAsync(ServiceTestFixture services, StoreConfigSnapshotDto snapshot)
    {
        using var scope = services.CreateScope();
        var result = await ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider)
            .ImportAsync(new ConfigSyncImportRequestDto { Snapshot = snapshot, DryRun = false });
        result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
        return result.ResultObject!;
    }
}
