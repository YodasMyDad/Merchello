using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Two people save the cost of two components of the same bundles at the same moment. Each save reads the cost of the
/// other component, so without a lock the bundles keep the sum of one old and one new cost.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerBundleCostTests(SqlServerFixture fixture)
{
    private const int Rounds = 40;

    [SqlServerTheory]
    [InlineData(false)]
    [InlineData(true)] // The way an MCP proposal saves
    public async Task TwoComponentsSavedAtOnce_TheBundlesHoldBothCosts(bool withCheck)
    {
        var services = fixture.ResetServices();
        var catalog = new BundleTestCatalog(services);
        var mug = await catalog.CreateProductAsync("Mug", 1m);
        var spoon = await catalog.CreateProductAsync("Spoon", 1m);
        var inner = await catalog.CreateProductAsync("Inner");
        var other = await catalog.CreateProductAsync("Other");
        var outer = await catalog.CreateProductAsync("Outer");
        await catalog.SaveBundleAsync(inner, (mug, 1), (spoon, 1));
        await catalog.SaveBundleAsync(other, (spoon, 1), (mug, 2));
        await catalog.SaveBundleAsync(outer, (inner, 2), (other, 1), (spoon, 1));
        using var deadlocks = new SqlServerDeadlockCounter();

        for (var round = 1; round <= Rounds; round++)
        {
            decimal mugCost = 1 + round, spoonCost = 1000 + round;

            await RunTogetherAsync(
                () => catalog.SaveCostAsync(mug, mugCost, withCheck ? _ => null : null),
                () => catalog.SaveCostAsync(spoon, spoonCost, withCheck ? _ => null : null));

            (await catalog.GetCostsAsync(inner, other, outer)).ShouldBe(
                [mugCost + spoonCost, spoonCost + (2 * mugCost), (4 * mugCost) + (4 * spoonCost)],
                $"round {round}");
        }

        deadlocks.Count.ShouldBe(0);
    }

    /// <summary>
    /// Here a deadlock can happen, because saving a bundle also reads it afterwards. It is tried again, so nobody sees it.
    /// </summary>
    [SqlServerFact]
    public async Task AComponentCostAndTheComponentsOfTheBundleSavedAtOnce_TheBundleHoldsBoth()
    {
        var services = fixture.ResetServices();
        var catalog = new BundleTestCatalog(services);
        var mug = await catalog.CreateProductAsync("Mug", 1m);
        var spoon = await catalog.CreateProductAsync("Spoon", 1m);
        var inner = await catalog.CreateProductAsync("Inner");
        var outer = await catalog.CreateProductAsync("Outer");
        await catalog.SaveBundleAsync(inner, (spoon, 1));
        await catalog.SaveBundleAsync(outer, (inner, 1));

        for (var round = 1; round <= Rounds; round++)
        {
            decimal cost = 1 + round;
            // The mug enters and leaves the bundle while its cost changes.
            var mugs = round % 2;

            await RunTogetherAsync(
                () => catalog.SaveCostAsync(mug, cost),
                () => mugs == 1 ? catalog.SaveBundleAsync(inner, (spoon, 1), (mug, 3)) : catalog.SaveBundleAsync(inner, (spoon, 1)));

            var expected = 1m + (mugs * 3 * cost);
            (await catalog.GetCostsAsync(inner, outer)).ShouldBe([expected, expected], $"round {round}");
        }
    }

    [SqlServerFact]
    public async Task ComponentCostsAndOrdinarySavesTogether_DoNotFail()
    {
        var services = fixture.ResetServices();
        var catalog = new BundleTestCatalog(services);
        var components = new List<Product>();
        for (var i = 0; i < 4; i++)
        {
            components.Add(await catalog.CreateProductAsync($"Part {i}", 1m));
        }

        var bundle = await catalog.CreateProductAsync("Set");
        await catalog.SaveBundleAsync(bundle, components.Select(c => (c, 1)).ToArray());

        for (var round = 1; round <= Rounds / 2; round++)
        {
            var cost = 1m + round;
            await RunTogetherAsync(
            [
                .. components.Select<Product, Func<Task>>(c => () => catalog.SaveCostAsync(c, cost)),
                () => SaveNameAsync(services, bundle, $"Set {round}")
            ]);

            (await catalog.GetCostsAsync(bundle)).ShouldBe([4 * cost], $"round {round}");
        }
    }

    private static async Task SaveNameAsync(ServiceTestFixture services, Product product, string name)
    {
        using var scope = services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IProductService>()
            .UpdateVariant(product.ProductRootId, product.Id, new UpdateVariantDto { Name = name })).Success.ShouldBeTrue();
    }

    private static async Task RunTogetherAsync(params Func<Task>[] saves)
    {
        using var start = new Barrier(saves.Length);
        await Task.WhenAll(saves.Select(save => Task.Run(async () =>
        {
            start.SignalAndWait();
            await save();
        })));
    }
}
