using Merchello.Automate.Actions.Discounts;
using Merchello.Automate.Actions.GiftCards;
using Merchello.Automate.Actions.Inventory;
using Merchello.Automate.Configuration;
using Merchello.Core.Settings.Factories;
using Merchello.Tests.Automate.Engine;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Testing.Builders;
using WorkflowCore.Models;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// Runs automations through the real Umbraco Automate engine and the real services. Each loop round issues its own gift
/// card, discount code or stock change, also when two loops share the step. When a step fails after its work was saved, the retry finds that work.
/// </summary>
[Collection("Integration Tests")]
public class AutomationLoopRecordTests(ServiceTestFixture fixture) : IAsyncLifetime
{
    private const int RoundsPerLoop = 3;

    public async Task InitializeAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        fixture.DbContext.MerchelloStores.Add(
            new MerchelloStoreFactory().CreateStore("default", "Default Store", "GBP", "GB", isDefault: true));
        await fixture.DbContext.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task IssueGiftCard_IssuesOnePerRound(bool stepFailsAfterItsWork, bool twoLoopsShareTheStep)
    {
        var step = CreateStep(MerchelloAutomateConstants.ActionAliases.IssueGiftCard)
            .WithSetting("initialBalance", 25)
            .WithSetting("activateImmediately", true)
            .Build();

        var rounds = await RunInLoopAsync(step, stepFailsAfterItsWork, twoLoopsShareTheStep);

        var cards = await fixture.DbContext.GiftCards.AsNoTracking().Include(c => c.Transactions).ToListAsync();
        cards.Count.ShouldBe(rounds);
        cards.Select(c => c.Code).Distinct().Count().ShouldBe(rounds);
        cards.ShouldAllBe(c => c.CurrentBalance == 25m && c.Transactions!.Count == 1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CreateDiscountCode_CreatesOnePerRound(bool stepFailsAfterItsWork, bool twoLoopsShareTheStep)
    {
        var step = CreateStep(MerchelloAutomateConstants.ActionAliases.CreateUniqueDiscountCode)
            .WithSetting("name", "Win-back")
            .WithSetting("value", "10")
            .Build();

        var rounds = await RunInLoopAsync(step, stepFailsAfterItsWork, twoLoopsShareTheStep);

        var codes = await fixture.DbContext.Discounts.AsNoTracking().Select(d => d.Code).ToListAsync();
        codes.Count.ShouldBe(rounds);
        codes.Distinct().Count().ShouldBe(rounds);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AdjustStock_ChangesTheStockOncePerRound(bool stepFailsAfterItsWork, bool twoLoopsShareTheStep)
    {
        var data = fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Warehouse", "GB");
        var product = data.CreateProduct();
        data.CreateProductWarehouse(product, warehouse, 10);
        await data.SaveChangesAsync();
        var step = CreateStep(MerchelloAutomateConstants.ActionAliases.AdjustStock)
            .WithSetting("productId", product.Id.ToString())
            .WithSetting("warehouseId", warehouse.Id.ToString())
            .WithSetting("mode", "AdjustDelta")
            .WithSetting("quantity", "5")
            .Build();

        var rounds = await RunInLoopAsync(step, stepFailsAfterItsWork, twoLoopsShareTheStep);

        var db = fixture.DbContext;
        (await db.ProductWarehouses.AsNoTracking().SingleAsync(w => w.ProductId == product.Id)).Stock.ShouldBe(10 + 5 * rounds);
        (await db.InventoryMovements.AsNoTracking().CountAsync(m => m.ProductId == product.Id)).ShouldBe(rounds);
    }

    private static StepConfigurationBuilder CreateStep(string alias) =>
        new StepConfigurationBuilder().WithActionAlias(alias).WithName("Work").WithErrorBehavior(StepErrorBehavior.Retry);

    private async Task<int> RunInLoopAsync(StepConfiguration step, bool stepFailsAfterItsWork, bool twoLoopsShareTheStep)
    {
        var first = CreateLoop();
        var second = CreateLoop();
        var other = CreateStep("umbracoAutomate.parallel").Build();
        var builder = new AutomationBuilder()
            .AddStep(first).AddStep(step)
            .WithTriggerConnection(first.Id)
            .WithConnection(first.Id, step.Id, sourceHandle: ContainerHandles.Body);
        if (twoLoopsShareTheStep)
        {
            builder.AddStep(second).AddStep(other)
                .WithConnection(first.Id, other.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(first.Id, second.Id, sourceHandle: ContainerHandles.Done)
                .WithConnection(second.Id, step.Id, sourceHandle: ContainerHandles.Body);
        }

        var rounds = twoLoopsShareTheStep ? 2 * RoundsPerLoop : RoundsPerLoop;
        var visit = string.Empty;
        var failOnce = new FailAfterSuccessMiddleware(_ => visit);
        var scopes = fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        await using var harness = new AutomationEngineHarness(
            infrastructure =>
            [
                new IssueGiftCardAction(infrastructure, scopes),
                new CreateUniqueDiscountCodeAction(infrastructure, scopes),
                new AdjustStockAction(infrastructure, scopes)
            ],
            stepFailsAfterItsWork ? [failOnce] : []);

        harness.OnStep = running => visit = running.ExecutionPointer.Id;
        var workflow = await harness.RunAsync(builder.Build(), new() { ["items"] = new List<object?> { "a", "b", "c" } });

        workflow.Status.ShouldBe(WorkflowStatus.Complete, string.Join(" | ", harness.FailureMessages));
        failOnce.FailureCount.ShouldBe(stepFailsAfterItsWork ? rounds : 0);
        fixture.DbContext.ChangeTracker.Clear();
        return rounds;
    }

    private static StepConfiguration CreateLoop() =>
        new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.forEach")
            .WithName("For each")
            .WithSetting("collection", "${trigger.items}")
            .Build();
}
