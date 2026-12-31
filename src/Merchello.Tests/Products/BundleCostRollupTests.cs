using System.Data.Common;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// The stored cost of an exploded bundle is the sum of its components, also after a change deeper in the bundle. Orders
/// copy the stored cost, so a stale cost gives a wrong margin.
/// </summary>
[Collection("Integration Tests")]
public class BundleCostRollupTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly BundleTestCatalog _catalog;

    public BundleCostRollupTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _catalog = new BundleTestCatalog(fixture);
    }

    [Fact]
    public async Task ChangingTheComponentsOfANestedBundle_ReachesTheBundlesAroundIt()
    {
        var (mug, inner, middle, outer) = await CreateAsync();
        await _catalog.SaveBundleAsync(inner, (mug, 2));
        await _catalog.SaveBundleAsync(middle, (inner, 3));
        await _catalog.SaveBundleAsync(outer, (middle, 1), (mug, 1));
        (await _catalog.GetCostsAsync(inner, middle, outer)).ShouldBe([8m, 24m, 28m]);

        await _catalog.SaveBundleAsync(inner, (mug, 5));

        (await _catalog.GetCostsAsync(inner, middle, outer)).ShouldBe([20m, 60m, 64m]);
    }

    [Fact]
    public async Task SavingAComponentCost_UpdatesEveryBundleThatContainsIt()
    {
        var (mug, inner, middle, outer) = await CreateAsync();
        await _catalog.SaveBundleAsync(inner, (mug, 2));
        await _catalog.SaveBundleAsync(middle, (inner, 3));
        await _catalog.SaveBundleAsync(outer, (middle, 1), (inner, 1), (mug, 1));

        await _catalog.SaveCostAsync(mug, 6m);

        (await _catalog.GetCostsAsync(mug, inner, middle, outer)).ShouldBe([6m, 12m, 36m, 54m]);
    }

    [Fact]
    public async Task SavingAComponentCost_LeavesAPrePackedBundleAndAnOptionalComponentAlone()
    {
        var (mug, prePacked, withOptional, around) = await CreateAsync();
        await _catalog.SaveCostAsync(prePacked, 50m);
        await _catalog.SaveBundleAsync(prePacked, BundleFulfilmentMode.PrePacked, (mug, 2, false));
        await _catalog.SaveBundleAsync(withOptional, BundleFulfilmentMode.ExplodeComponents, (prePacked, 1, false), (mug, 1, true));
        await _catalog.SaveBundleAsync(around, (prePacked, 2));

        await _catalog.SaveCostAsync(mug, 6m);
        (await _catalog.GetCostsAsync(prePacked, withOptional, around)).ShouldBe([50m, 50m, 100m]);

        // Staff type the cost of a pre-packed bundle. It is kept, and counts in the bundles around it.
        await _catalog.SaveCostAsync(prePacked, 55m);
        (await _catalog.GetCostsAsync(prePacked, withOptional, around)).ShouldBe([55m, 55m, 110m]);
    }

    [Fact]
    public async Task ACostTypedOnAnExplodedBundle_IsReplacedByTheSum()
    {
        var (mug, inner, middle, empty) = await CreateAsync();
        await _catalog.SaveBundleAsync(inner, (mug, 2));
        await _catalog.SaveBundleAsync(middle, (inner, 3));
        await _catalog.SaveBundleAsync(empty, BundleFulfilmentMode.ExplodeComponents, (mug, 1, true));

        await _catalog.SaveCostAsync(inner, 1m);
        await _catalog.SaveCostAsync(empty, 7m);

        // Without fixed components there is no sum, so the typed cost stays.
        (await _catalog.GetCostsAsync(inner, middle, empty)).ShouldBe([8m, 24m, 7m]);
    }

    [Fact]
    public async Task BundlesThatWereStaleBeforeTheUpgrade_AreCorrected_WhenAnyComponentCostChanges()
    {
        var (mug, inner, middle, outer) = await CreateAsync();
        var spoon = await _catalog.CreateProductAsync("Spoon", 1m);
        await _catalog.SaveBundleAsync(inner, (mug, 2), (spoon, 1));
        await _catalog.SaveBundleAsync(middle, (inner, 1));
        await _catalog.SaveBundleAsync(outer, (middle, 2));
        await _catalog.WriteStaleCostAsync(mug, 6m); // The earlier release changed the mug and left the bundles at 9, 9 and 18.

        await _catalog.SaveCostAsync(spoon, 2m);

        (await _catalog.GetCostsAsync(inner, middle, outer)).ShouldBe([14m, 14m, 28m]);
    }

    [Fact]
    public async Task SavingAComponentCost_DoesNotChangeTheCostOnAnOrder_AndANewOrderLineGetsTheNewCost()
    {
        var (mug, inner, _, _) = await CreateAsync();
        await _catalog.SaveBundleAsync(inner, (mug, 2));
        var builder = _fixture.CreateDataBuilder();
        var order = builder.CreateOrder(builder.CreateInvoice());
        var line = builder.CreateLineItem(order, name: "Gift set");
        line.ProductId = inner.Id;
        line.Cost = 8m;
        await builder.SaveChangesAsync();

        await _catalog.SaveCostAsync(mug, 6m);

        await using var db = _fixture.CreateDbContext();
        (await db.LineItems.AsNoTracking().SingleAsync(l => l.Id == line.Id)).Cost.ShouldBe(8m);
        var bundle = await db.Products.AsNoTracking().Include(p => p.ProductRoot).ThenInclude(r => r.TaxGroup).SingleAsync(p => p.Id == inner.Id);
        _fixture.GetService<LineItemFactory>().CreateFromProduct(bundle, 1).Cost.ShouldBe(12m);
    }

    [Fact]
    public async Task WhenABundleCannotBeUpdated_TheComponentKeepsItsOldCost()
    {
        var (mug, inner, _, _) = await CreateAsync();
        await _catalog.SaveBundleAsync(inner, (mug, 2));
        var service = CreateProductService(new FailOnSecondProductUpdate());

        await Should.ThrowAsync<Exception>(() =>
            service.UpdateVariant(mug.ProductRootId, mug.Id, new UpdateVariantDto { CostOfGoods = 6m }));

        (await _catalog.GetCostsAsync(mug, inner)).ShouldBe([4m, 8m]);
    }

    [Fact]
    public async Task Queries_NoneForAnOrdinarySave_AndTheSameNumberForManyBundlesAsForOne()
    {
        var (mug, inner, loose, _) = await CreateAsync();
        await _catalog.SaveBundleAsync(inner, (mug, 2));

        var withoutCost = await CountQueriesAsync(mug, new UpdateVariantDto { Name = "Cup" });
        (await CountQueriesAsync(mug, new UpdateVariantDto { Name = "Mug", CostOfGoods = 4m })).ShouldBe(withoutCost);
        var notInABundle = await CountQueriesAsync(loose, new UpdateVariantDto { CostOfGoods = 5m });
        var inOneBundle = await CountQueriesAsync(mug, new UpdateVariantDto { CostOfGoods = 5m });
        for (var i = 0; i < 10; i++)
        {
            await _catalog.SaveBundleAsync(await _catalog.CreateProductAsync($"Set {i}"), (mug, 1));
        }

        (await CountQueriesAsync(mug, new UpdateVariantDto { CostOfGoods = 6m })).ShouldBe(inOneBundle);
        if (_fixture.DbContext.Database.IsSqlite())
        {
            (notInABundle - withoutCost).ShouldBe(2);
            (inOneBundle - withoutCost).ShouldBe(5);
        }
    }

    private async Task<int> CountQueriesAsync(Product product, UpdateVariantDto request)
    {
        var counter = new QueryCountingInterceptor();
        var service = CreateProductService(counter);
        (await service.UpdateVariant(product.ProductRootId, product.Id, request)).Success.ShouldBeTrue();
        return counter.Count;
    }

    private ProductService CreateProductService(IInterceptor interceptor) =>
        ActivatorUtilities.CreateInstance<ProductService>(_fixture.GetService<IServiceProvider>(), _fixture.CreateScopeProvider(interceptor));

    private async Task<(Product Mug, Product Inner, Product Middle, Product Outer)> CreateAsync() =>
        (await _catalog.CreateProductAsync("Mug", 4m),
         await _catalog.CreateProductAsync("Inner"),
         await _catalog.CreateProductAsync("Middle"),
         await _catalog.CreateProductAsync("Outer"));

    /// <summary>Lets the cost of the component through and fails the update of the bundle.</summary>
    private sealed class FailOnSecondProductUpdate : DbCommandInterceptor
    {
        private int _updates;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        private void Check(DbCommand command)
        {
            if (command.CommandText.Contains("\"CostOfGoods\" =", StringComparison.Ordinal) ||
                command.CommandText.Contains("[CostOfGoods] =", StringComparison.Ordinal))
            {
                if (++_updates == 2)
                {
                    throw new InvalidOperationException("The bundle could not be saved.");
                }
            }
        }
    }
}
