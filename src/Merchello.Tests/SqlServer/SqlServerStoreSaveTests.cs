using System.Data.Common;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Settings;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Everything that assigns products to stores locks the store row first. A deadlock with other code is saved again.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerStoreSaveTests(SqlServerFixture fixture)
{
    /// <summary>
    /// Another save locks the store just before this one adds its row, and then reads the products. That was a deadlock
    /// when this save had not locked the store: SQL Server reads the store row to check the new row.
    /// </summary>
    [SqlServerTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProductAssignment_AndAnotherSaveOfTheStore_NeverBlockEachOther(bool isNewProduct)
    {
        var services = fixture.ResetServices();
        var (storeId, productId) = await SeedAsync(services);
        await using var other = services.CreateDbContext();
        await using var transaction = await other.Database.BeginTransactionAsync();
        Task<int>? otherSave = null;
        var commands = new ProductAssignmentCommands
        {
            BeforeFirstInsert = () => otherSave = Task.Run(async () =>
            {
                await other.MerchelloStores.Where(s => s.Id == storeId).ExecuteUpdateAsync(x => x.SetProperty(s => s.SortOrder, 7));
                await Task.Delay(1000);
                var products = await other.MerchelloStoreProducts.CountAsync(x => x.StoreId == storeId);
                await transaction.CommitAsync();
                return products;
            })
        };
        var service = CreateService(services, commands);

        var result = isNewProduct
            ? await service.AssignProductToStoreAsync(storeId, productId)
            : await service.ChangeProductStoresAsync(new ChangeProductStoresParameters { ProductRootId = productId, AddStoreIds = [storeId] });

        result.Success.ShouldBeTrue();
        (await otherSave!).ShouldBe(1, "the other save must wait until this one is finished");
        commands.Inserts.ShouldBe(1);
    }

    [SqlServerFact]
    public async Task ProductsSave_ThatLosesARealDeadlock_IsSavedOnce()
    {
        var services = fixture.ResetServices();
        var (storeId, productId) = await SeedAsync(services);
        await using var other = services.CreateDbContext();
        await using var transaction = await other.Database.BeginTransactionAsync();
        await other.Database.ExecuteSqlRawAsync("SET DEADLOCK_PRIORITY HIGH");
        other.MerchelloStoreProducts.Add(new MerchelloStoreFactory().CreateStoreProduct(storeId, productId));
        await other.SaveChangesAsync();
        Task? otherSave = null;
        var commands = new ProductAssignmentCommands
        {
            // The save has locked the store and is about to wait for the new row. The other one now waits for the store.
            BeforeFirstRead = () => otherSave = Task.Run(async () =>
            {
                await other.MerchelloStores.Where(s => s.Id == storeId).ExecuteUpdateAsync(x => x.SetProperty(s => s.SortOrder, 7));
                await transaction.CommitAsync();
            })
        };
        var service = CreateService(services, commands);

        var result = await service.SetStoreProductsAsync(storeId, false, []);

        result.Success.ShouldBeTrue();
        await otherSave!;
        commands.Reads.ShouldBe(2);
        (await service.GetStoreProductIdsAsync(storeId)).ShouldBeEmpty();
        var store = await services.DbContext.MerchelloStores.AsNoTracking().SingleAsync(s => s.Id == storeId);
        store.SortOrder.ShouldBe(7);
        store.RestrictCatalogToAssignedProducts.ShouldBeFalse();
    }

    private static async Task<(Guid StoreId, Guid ProductId)> SeedAsync(ServiceTestFixture services)
    {
        var data = services.CreateDataBuilder();
        var product = data.CreateProductRoot("Product", data.CreateTaxGroup("Standard", 20m), data.CreateProductType("Shoes"));
        var store = new MerchelloStore
        {
            StoreKey = "b", DisplayName = "b", StoreName = "b", StoreCurrencyCode = "GBP", IsActive = true, RestrictCatalogToAssignedProducts = true
        };
        services.DbContext.MerchelloStores.Add(store);
        await services.DbContext.SaveChangesAsync();
        services.DbContext.ChangeTracker.Clear();
        return (store.Id, product.Id);
    }

    private static MerchelloMultiStoreService CreateService(ServiceTestFixture services, IInterceptor interceptor) => new(
        InterceptedScopeProviderFactory.Create(services, interceptor),
        new MerchelloStoreFactory(),
        new StoreSettingsTestServer(services, "unused").Cache,
        Mock.Of<IOptionsMonitor<MerchelloSettings>>(x => x.CurrentValue == new MerchelloSettings()),
        NullLogger<MerchelloMultiStoreService>.Instance);

    private sealed class ProductAssignmentCommands : DbCommandInterceptor
    {
        public int Inserts { get; private set; }

        /// <summary>Reads of a store's assignments with the date, as a save does.</summary>
        public int Reads { get; private set; }

        public Action? BeforeFirstRead { get; init; }

        public Action? BeforeFirstInsert { get; init; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await CountAsync(command.CommandText);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await CountAsync(command.CommandText);
            return result;
        }

        private async Task CountAsync(string sql)
        {
            Action? action = null;
            if (sql.Contains("INSERT INTO [merchelloStoreProducts]") && ++Inserts == 1) action = BeforeFirstInsert;
            if (IsRead(sql) && ++Reads == 1) action = BeforeFirstRead;
            if (action != null)
            {
                action();
                // Time for the other save to reach its lock
                await Task.Delay(500);
            }
        }

        private static bool IsRead(string sql) => sql.Contains("[DateCreatedUtc]") && sql.Contains("FROM [merchelloStoreProducts]");
    }
}
