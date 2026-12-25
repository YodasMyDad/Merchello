using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Returns;

/// <summary>
/// The restocked count and the stock change together or not at all.
/// </summary>
[Collection("Integration Tests")]
public class ReturnRestockTests : IClassFixture<ServiceTestFixture>
{
    private static readonly (string, decimal)[] Paid = [("manual", 60m)];

    private readonly ServiceTestFixture _fixture;

    public ReturnRestockTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task RestockItems_WhenTheDatabaseFailsHalfWay_ChangesNothing_AndARetryRestocksOnce(int failingStockWrite)
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(60m, Paid, quantities: [1, 2, 3]);
        var service = CreateService(new FailingCommandInterceptor("merchelloProductWarehouse", failingStockWrite, () => throw new TimeoutException("The database did not answer.")));

        await Should.ThrowAsync<Exception>(() => service.RestockItemsAsync(new RestockReturnItemsParameters { ReturnId = scenario.ReturnId }));

        await ShouldHaveRestockedAsync(scenario, 0, 0, 0);

        (await scenario.Returns.RestockItemsAsync(new RestockReturnItemsParameters { ReturnId = scenario.ReturnId })).Success.ShouldBeTrue();
        await ShouldHaveRestockedAsync(scenario, 1, 2, 3);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RestockItems_WhenTheRequestIsCancelledHalfWay_NeverLosesStock(int cancelAtStockWrite)
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(60m, Paid, quantities: [1, 2, 3]);
        using var request = new CancellationTokenSource();
        var service = CreateService(new FailingCommandInterceptor("merchelloProductWarehouse", cancelAtStockWrite, request.Cancel));

        await Record.ExceptionAsync(() => service.RestockItemsAsync(
            new RestockReturnItemsParameters { ReturnId = scenario.ReturnId }, request.Token));

        for (var i = 0; i < 3; i++)
        {
            (await scenario.GetStockAsync(i)).ShouldBe(10 + await scenario.GetRestockedAsync(i));
        }

        await scenario.Returns.RestockItemsAsync(new RestockReturnItemsParameters { ReturnId = scenario.ReturnId });
        await ShouldHaveRestockedAsync(scenario, 1, 2, 3);
    }

    [Fact]
    public async Task RestockItems_WhenAListenerFailsAfterTheStockWasSaved_KeepsBoth()
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(60m, Paid, quantities: [2]);
        var publisher = new ThrowingNotificationPublisher(_fixture.GetService<IMerchelloNotificationPublisher>(), typeof(StockAdjustedNotification));

        var result = await CreateService(publisher).RestockItemsAsync(new RestockReturnItemsParameters { ReturnId = scenario.ReturnId });

        result.Success.ShouldBeTrue();
        await ShouldHaveRestockedAsync(scenario, 2);
    }

    [Fact]
    public async Task RestockItems_ByTwoStaffMembersAtOnce_AddsTheStockOnce()
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(60m, Paid, quantities: [1, 2]);

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => scenario.InScopeAsync(
            returns => returns.RestockItemsAsync(new RestockReturnItemsParameters { ReturnId = scenario.ReturnId })))));

        await ShouldHaveRestockedAsync(scenario, 1, 2);
    }

    /// <summary>
    /// The return lock does not reach other servers. The first case is a colleague who only changed the return there, the
    /// second an older version that restocked the items without marking the return as changed.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restock_WhenTheReturnChangedOnAnotherServer_ChangesNothing(bool isMarkedAsChanged)
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(60m, Paid, quantities: [2]);
        var ret = await scenario.LoadAsync();
        var item = ret.LineItems!.Single();
        if (isMarkedAsChanged)
        {
            await _fixture.DbContext.Returns.Where(r => r.Id == ret.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.ConcurrencyStamp, "changed"));
        }
        else
        {
            await _fixture.DbContext.Set<ReturnLineItem>().Where(li => li.Id == item.Id).ExecuteUpdateAsync(s => s.SetProperty(li => li.QuantityRestocked, 1));
        }

        var restocker = new ReturnRestocker(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            NullLogger.Instance);

        (await restocker.RestockAsync(ret, [(item, 2, scenario.Warehouse.Id)], CancellationToken.None)).ShouldBeNull();

        (await scenario.GetStockAsync()).ShouldBe(10);
        (await scenario.GetRestockedAsync()).ShouldBe(isMarkedAsChanged ? 0 : 1);
        (await _fixture.DbContext.InventoryMovements.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task RestockItems_WhenOneProductWasDeleted_RestocksTheOthersAndSaysSo()
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(60m, Paid, quantities: [1, 2]);
        await scenario.DeleteProductAsync(0);

        var result = await scenario.Returns.RestockItemsAsync(new RestockReturnItemsParameters { ReturnId = scenario.ReturnId });

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        result.Messages.ShouldContain(m => m.Message!.Contains("Product 1"));
        (await scenario.GetRestockedAsync(0)).ShouldBe(0);
        (await scenario.GetRestockedAsync(1)).ShouldBe(2);
        (await scenario.GetStockAsync(1)).ShouldBe(12);
    }

    [Fact]
    public async Task ReceiveReturn_WhenTheProductWasDeleted_StillReceivesIt()
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(
            60m, Paid, quantities: [1], autoRestock: true, beforeReceiving: s => s.DeleteProductAsync(0));

        var ret = await scenario.LoadAsync();
        ret.Status.ShouldBe(ReturnStatus.Received);
        ret.LineItems!.Single().QuantityReceived.ShouldBe(1);
        ret.LineItems!.Single().QuantityRestocked.ShouldBe(0);
    }

    [Fact]
    public async Task RestockItems_OfAProductThatIsNoLongerTracked_CountsItAndLeavesTheStock()
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(60m, Paid, quantities: [2], stock: row => row.TrackStock = false);

        (await scenario.Returns.RestockItemsAsync(new RestockReturnItemsParameters { ReturnId = scenario.ReturnId })).Success.ShouldBeTrue();

        (await scenario.GetRestockedAsync()).ShouldBe(2);
        (await scenario.GetStockAsync()).ShouldBe(10);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task ReceiveReturn_WithAnUnknownConditionNumber_IsRefused(int quantity)
    {
        await new ReturnScenario(_fixture).ReceiveAsync(60m, Paid, quantities: [1], beforeReceiving: async scenario =>
        {
            var ret = await _fixture.DbContext.Returns.AsNoTracking().Include(r => r.LineItems).SingleAsync();
            var result = await scenario.Returns.ReceiveReturnAsync(new ReceiveReturnParameters
            {
                ReturnId = ret.Id,
                LineItems =
                [
                    new ReceiveReturnLineItemParameters
                    {
                        ReturnLineItemId = ret.LineItems!.Single().Id,
                        QuantityReceived = quantity,
                        Condition = (ReturnLineItemCondition)99
                    }
                ]
            });

            result.Success.ShouldBeFalse();
            result.Messages.Single().Message!.ShouldContain("99");
        });
    }

    [Fact]
    public async Task RestockItems_WhileCheckoutsReserveTheSameProducts_NeitherLosesStockNorDeadlocks()
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(60m, [("manual", 60m)], quantities: [6, 6, 6]);
        var ret = await scenario.LoadAsync();
        var lines = ret.LineItems!.ToList();
        var random = new Random(3);
        var restocks = Enumerable.Range(0, 6).Select(i => Task.Run(() => scenario.InScopeAsync(async r =>
        {
            for (var attempt = 0; attempt < 40; attempt++)
            {
                var result = await r.RestockItemsAsync(new RestockReturnItemsParameters
                {
                    ReturnId = scenario.ReturnId,
                    LineItems = (i % 2 == 0 ? lines : lines.AsEnumerable().Reverse()).Select(l => new RestockReturnLineItemParameters { ReturnLineItemId = l.Id, QuantityToRestock = 1 }).ToList()
                });
                if (result.Success)
                {
                    return true;
                }
            }

            return false;
        })));
        var reservations = Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
        {
            using var scope = _fixture.CreateScope();
            var inventory = scope.ServiceProvider.GetRequiredService<IInventoryService>();
            var product = scenario.Products[i % 3].Id;
            (await inventory.ReserveStockAsync(product, scenario.Warehouse.Id, 1)).Success.ShouldBeTrue();
            (await inventory.AllocateStockAsync(product, scenario.Warehouse.Id, 1)).Success.ShouldBeTrue();
            return true;
        }));

        (await Task.WhenAll(restocks.Concat(reservations)).WaitAsync(TimeSpan.FromMinutes(3))).ShouldAllBe(x => x);

        for (var i = 0; i < 3; i++)
        {
            (await scenario.GetRestockedAsync(i)).ShouldBe(6);
            (await scenario.GetStockAsync(i)).ShouldBe(10 + 6 - 4);
        }
    }

    private async Task ShouldHaveRestockedAsync(ReturnScenario scenario, params int[] quantities)
    {
        for (var i = 0; i < quantities.Length; i++)
        {
            (await scenario.GetRestockedAsync(i)).ShouldBe(quantities[i]);
            (await scenario.GetStockAsync(i)).ShouldBe(10 + quantities[i]);
        }

        (await _fixture.DbContext.InventoryMovements.CountAsync()).ShouldBe(quantities.Count(q => q > 0));
    }

    private IReturnService CreateService(params object[] replacements)
    {
        var interceptors = replacements.OfType<IInterceptor>().ToArray();
        var services = _fixture.GetService<IServiceProvider>();
        if (interceptors.Length == 0)
        {
            return ActivatorUtilities.CreateInstance<ReturnService>(
                services,
                [.. replacements, ActivatorUtilities.CreateInstance<Merchello.Core.Products.Services.InventoryService>(services, replacements)]);
        }

        var scopes = InterceptedScopeProviderFactory.Create(_fixture, interceptors);
        var inventory = ActivatorUtilities.CreateInstance<Merchello.Core.Products.Services.InventoryService>(services, scopes);
        return ActivatorUtilities.CreateInstance<ReturnService>(services, scopes, (IInventoryService)inventory);
    }
}
