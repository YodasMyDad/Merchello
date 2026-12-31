using Merchello.Automate.Actions.Payments;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Factories;
using Merchello.Tests.Automate.Engine;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Cms.Core.Models.Membership;
using WorkflowCore.Models;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// Runs automations with loops through the real Umbraco Automate engine and the real payment service: each
/// loop round refunds once, and running the same round again never refunds a second time.
/// </summary>
[Collection("Integration Tests")]
public class AutomationLoopRefundTests(ServiceTestFixture fixture) : IAsyncLifetime
{
    private const string ForEachAlias = "umbracoAutomate.forEach";
    private const string WhileAlias = "umbracoAutomate.while";
    private const string ParallelAlias = "umbracoAutomate.parallel";

    /// <summary>
    /// The most that may be refunded in all, or null for no limit.
    /// </summary>
    private decimal? _refundCap;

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
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForEach_RefundsEveryRound(bool runParallel)
    {
        var first = await CreatePaymentAsync(100m);
        var second = await CreatePaymentAsync(100m);
        var refund = RefundStep("${loop.item}", 10);
        var loop = ForEachStep("${trigger.payments}", runParallel);

        await RunAsync(
            Loop(loop, refund),
            new() { ["payments"] = new List<object?> { first.ToString(), second.ToString() } });

        (await GetRefundsAsync(first)).ShouldBe([10m]);
        (await GetRefundsAsync(second)).ShouldBe([10m]);
    }

    [Fact]
    public async Task ForEach_RefundsTheSamePaymentOncePerRound()
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        var loop = ForEachStep("${trigger.items}");

        await RunAsync(Loop(loop, refund), new() { ["items"] = new List<object?> { "a", "b", "c" } });

        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m, 10m]);
    }

    [Fact]
    public async Task While_RefundsTheSamePaymentOncePerRound()
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        var loop = WhileStep(maxIterations: 3);

        await RunAsync(Loop(loop, refund));

        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m, 10m]);
    }

    [Fact]
    public async Task NestedLoops_RefundOnceForEachPairOfRounds()
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        var outer = ForEachStep("${trigger.items}");
        var inner = WhileStep(maxIterations: 2);

        var automation = new AutomationBuilder()
            .AddStep(outer).AddStep(inner).AddStep(refund)
            .WithTriggerConnection(outer.Id)
            .WithConnection(outer.Id, inner.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(inner.Id, refund.Id, sourceHandle: ContainerHandles.Body)
            .Build();
        await RunAsync(automation, new() { ["items"] = new List<object?> { "a", "b", "c" } });

        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m, 10m, 10m, 10m, 10m]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetriedRounds_DoNotRefundAgain(bool runParallel)
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        var loop = ForEachStep("${trigger.items}", runParallel);
        var failOnce = new FailAfterSuccessMiddleware(context =>
            ((IReadOnlyDictionary<string, object?>)context.BindingData!["loop"]!)["index"]!.ToString()!);

        await RunAsync(
            Loop(loop, refund),
            new() { ["items"] = new List<object?> { "a", "b", "c" } },
            failOnce);

        failOnce.FailureCount.ShouldBe(3);
        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m, 10m]);
    }

    /// <summary>
    /// Two loops, one after the other, use the same refund step. Round 1 of the second loop is other work than round 1
    /// of the first.
    /// </summary>
    [Fact]
    public async Task TwoLoopsThatShareOneRefund_RefundTheSamePaymentInBoth()
    {
        var payment = await CreatePaymentAsync(100m);

        await RunAsync(
            TwoLoops(RefundStep(payment.ToString(), 10)),
            new() { ["first"] = new List<object?> { "a", "b" }, ["second"] = new List<object?> { "c", "d" } });

        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m, 10m, 10m]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoLoopsThatShareOneRefund_RefundTheirOwnPayments(bool failsAfterEachRefund)
    {
        var first = await CreatePaymentAsync(100m);
        var second = await CreatePaymentAsync(100m);
        var middleware = failsAfterEachRefund
            ? new FailAfterSuccessMiddleware(context => ((ProcessRefundActionSettings)context.Settings!).PaymentId)
            : null;

        await RunAsync(
            TwoLoops(RefundStep("${loop.item}", 10)),
            new() { ["first"] = new List<object?> { first.ToString() }, ["second"] = new List<object?> { second.ToString() } },
            middleware);

        (await GetRefundsAsync(first)).ShouldBe([10m]);
        (await GetRefundsAsync(second)).ShouldBe([10m]);
    }

    [Fact]
    public async Task LoopsInParallelBranchesThatShareOneRefund_RefundInEachLoop()
    {
        var payment = await CreatePaymentAsync(100m);

        await RunAsync(MeetingBranches(WhileStep(maxIterations: 1), WhileStep(maxIterations: 1), RefundStep(payment.ToString(), 10)));

        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m]);
    }

    /// <summary>
    /// Umbraco Automate runs a step where branches meet inside each branch, and once more after them.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BranchesThatMeetAtOneRefund_RefundOnce(bool failsAfterTheRefund)
    {
        var payment = await CreatePaymentAsync(100m);

        await RunAsync(
            MeetingBranches(ParallelStep(), ParallelStep(), RefundStep(payment.ToString(), 10)),
            middleware: failsAfterTheRefund ? new FailAfterSuccessMiddleware(_ => "once") : null);

        (await GetRefundsAsync(payment)).ShouldBe([10m]);
    }

    [Fact]
    public async Task BranchesInALoopThatMeetAtOneRefund_RefundOncePerRound()
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        var loop = ForEachStep("${trigger.items}");
        var parallel = ParallelStep();
        var left = ParallelStep();
        var right = ParallelStep();

        await RunAsync(
            new AutomationBuilder()
                .AddStep(loop).AddStep(parallel).AddStep(left).AddStep(right).AddStep(refund)
                .WithTriggerConnection(loop.Id)
                .WithConnection(loop.Id, parallel.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(parallel.Id, left.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(parallel.Id, right.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(left.Id, refund.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(right.Id, refund.Id, sourceHandle: ContainerHandles.Body)
                .Build(),
            new() { ["items"] = new List<object?> { "a", "b", "c" } });

        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m, 10m]);
    }

    /// <summary>
    /// The merchant connected the refund twice: to the body of the loop and to its end.
    /// </summary>
    [Fact]
    public async Task RefundInALoopAndAfterIt_RefundsInEachRoundAndOnceMore()
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        var loop = ForEachStep("${trigger.items}");

        await RunAsync(
            new AutomationBuilder()
                .AddStep(loop).AddStep(refund)
                .WithTriggerConnection(loop.Id)
                .WithConnection(loop.Id, refund.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(loop.Id, refund.Id, sourceHandle: ContainerHandles.Done)
                .Build(),
            new() { ["items"] = new List<object?> { "a", "b" } });

        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m, 10m]);
    }

    /// <summary>Two loops share one refund step, and the first loop also starts another step in each round.</summary>
    [Fact]
    public async Task TwoLoopsThatShareOneRefund_WithAnotherStepInTheFirst_RefundTheSamePaymentInBoth()
    {
        var payment = await CreatePaymentAsync(100m);
        await using var harness = CreateHarness();
        var workflow = await harness.RunAsync(
            TwoLoopsWithExtraBodyStep(RefundStep(payment.ToString(), 10)),
            new() { ["first"] = new List<object?> { "a", "b" }, ["second"] = new List<object?> { "c", "d" } });

        workflow.Status.ShouldBe(WorkflowStatus.Complete, string.Join(" | ", harness.FailureMessages));
        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m, 10m, 10m], string.Join(" | ", harness.FailureMessages));
    }

    [Fact]
    public async Task TwoLoopsThatShareOneRefund_WithAnotherStepInTheFirst_RefundTheirOwnPayments()
    {
        var first = await CreatePaymentAsync(100m);
        var second = await CreatePaymentAsync(100m);
        await using var harness = CreateHarness();
        var workflow = await harness.RunAsync(
            TwoLoopsWithExtraBodyStep(RefundStep("${loop.item}", 10)),
            new() { ["first"] = new List<object?> { first.ToString() }, ["second"] = new List<object?> { second.ToString() } });

        var messages = string.Join(" | ", harness.FailureMessages);
        (await GetRefundsAsync(first)).ShouldBe([10m], messages);
        (await GetRefundsAsync(second)).ShouldBe([10m], messages);
        workflow.Status.ShouldBe(WorkflowStatus.Complete, messages);
    }

    /// <summary>As RefundInALoopAndAfterIt_RefundsInEachRoundAndOnceMore, with one more step in the body.</summary>
    [Fact]
    public async Task RefundInALoopWithAnotherStepAndAfterIt_RefundsInEachRoundAndOnceMore()
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        var loop = ForEachStep("${trigger.items}");
        var other = ParallelStep();
        await RunAsync(
            new AutomationBuilder()
                .AddStep(loop).AddStep(other).AddStep(refund)
                .WithTriggerConnection(loop.Id)
                .WithConnection(loop.Id, other.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(loop.Id, refund.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(loop.Id, refund.Id, sourceHandle: ContainerHandles.Done)
                .Build(),
            new() { ["items"] = new List<object?> { "a", "b" } });

        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m, 10m]);
    }

    /// <summary>A parallel block before the loop, that does not hold the refund, changes nothing.</summary>
    [Fact]
    public async Task ParallelBeforeTheLoop_RefundsInEachRound()
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        var parallel = ParallelStep();
        var left = ParallelStep();
        var right = ParallelStep();
        var loop = ForEachStep("${trigger.items}");
        await RunAsync(
            new AutomationBuilder()
                .AddStep(parallel).AddStep(left).AddStep(right).AddStep(loop).AddStep(refund)
                .WithTriggerConnection(parallel.Id)
                .WithConnection(parallel.Id, left.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(parallel.Id, right.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(parallel.Id, loop.Id, sourceHandle: ContainerHandles.Done)
                .WithConnection(loop.Id, refund.Id, sourceHandle: ContainerHandles.Body)
                .Build(),
            new() { ["items"] = new List<object?> { "a", "b", "c" } });

        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m, 10m]);
    }

    /// <summary>Branches of a loop round meet at the refund: once per round, not once more after the loop.</summary>
    [Fact]
    public async Task LoopWhoseBranchesMeetAtTheRefund_RefundsOncePerRound()
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        var loop = ForEachStep("${trigger.items}");
        var left = ParallelStep();
        var right = ParallelStep();
        await RunAsync(
            new AutomationBuilder()
                .AddStep(loop).AddStep(left).AddStep(right).AddStep(refund)
                .WithTriggerConnection(loop.Id)
                .WithConnection(loop.Id, left.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(loop.Id, right.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(left.Id, refund.Id, sourceHandle: ContainerHandles.Done)
                .WithConnection(right.Id, refund.Id, sourceHandle: ContainerHandles.Done)
                .Build(),
            new() { ["items"] = new List<object?> { "a", "b", "c" } });

        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m, 10m]);
    }

    /// <summary>
    /// The step where branches meet also follows the loop, so Umbraco Automate runs it once after a loop over nothing.
    /// </summary>
    [Fact]
    public async Task EmptyLoopWhoseBranchesMeetAtTheRefund_StillRefundsOnce()
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        var loop = ForEachStep("${trigger.items}");
        var left = ParallelStep();
        var right = ParallelStep();
        await RunAsync(
            new AutomationBuilder()
                .AddStep(loop).AddStep(left).AddStep(right).AddStep(refund)
                .WithTriggerConnection(loop.Id)
                .WithConnection(loop.Id, left.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(loop.Id, right.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(left.Id, refund.Id, sourceHandle: ContainerHandles.Done)
                .WithConnection(right.Id, refund.Id, sourceHandle: ContainerHandles.Done)
                .Build(),
            new() { ["items"] = new List<object?>() });

        (await GetRefundsAsync(payment)).ShouldBe([10m]);
    }

    /// <summary>Two rounds of a parallel loop refund different amounts of one payment.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AmountPerRound_IsRefundedOnce(bool runParallel)
    {
        var payment = await CreatePaymentAsync(100m);
        await RunAsync(
            Loop(ForEachStep("${trigger.items}", runParallel), RefundStep(payment.ToString(), "${loop.item}")),
            new() { ["items"] = new List<object?> { "5", "7.5", "11" } },
            new FailAfterSuccessMiddleware(context => ((ProcessRefundActionSettings)context.Settings!).Amount!));

        (await GetRefundsAsync(payment)).Order().ShouldBe([5m, 7.5m, 11m]);
    }

    /// <summary>
    /// A condition kept the first round away from the refund, and version 2.14.2 refunded in the second. The retry after
    /// the upgrade finds that refund.
    /// </summary>
    [Fact]
    public async Task RefundMadeByAnEarlierVersionInALaterRound_IsFoundByTheRetryAfterTheUpgrade()
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        var loop = ForEachStep("${trigger.items}");
        var decide = new StepConfigurationBuilder().WithActionAlias(ChooseOutcomeAction.ActionAlias).WithName("Decide").Build();
        var automation = new AutomationBuilder()
            .AddStep(loop).AddStep(decide).AddStep(refund)
            .WithTriggerConnection(loop.Id)
            .WithConnection(loop.Id, decide.Id, sourceHandle: ContainerHandles.Body)
            .Build();
        automation.Connections.Add(new StepConnection { SourceStepId = decide.Id, TargetStepId = refund.Id, Outcome = "refund" });
        var runId = Guid.NewGuid();
        (await fixture.GetService<IPaymentService>().RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = payment,
            Amount = 10m,
            Reason = "Damaged item",
            IdempotencyKey = $"automate-refund-{runId:N}-{refund.Id:N}"
        })).Success.ShouldBeTrue();

        await using var harness = CreateHarness();
        var workflow = await harness.RunAsync(automation, new() { ["items"] = new List<object?> { "a", "b", "c" } }, runId);

        workflow.Status.ShouldBe(WorkflowStatus.Complete, string.Join(" | ", harness.FailureMessages));
        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m]);
    }

    private static Automation TwoLoopsWithExtraBodyStep(StepConfiguration refund)
    {
        var first = ForEachStep("${trigger.first}");
        var second = ForEachStep("${trigger.second}");
        var other = ParallelStep();
        return new AutomationBuilder()
            .AddStep(first).AddStep(other).AddStep(second).AddStep(refund)
            .WithTriggerConnection(first.Id)
            .WithConnection(first.Id, other.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(first.Id, refund.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(first.Id, second.Id, sourceHandle: ContainerHandles.Done)
            .WithConnection(second.Id, refund.Id, sourceHandle: ContainerHandles.Body)
            .Build();
    }

    private static StepConfiguration ParallelStep() =>
        new StepConfigurationBuilder().WithActionAlias(ParallelAlias).WithName("Parallel").Build();

    private static Automation MeetingBranches(StepConfiguration left, StepConfiguration right, StepConfiguration refund)
    {
        var parallel = ParallelStep();

        return new AutomationBuilder()
            .AddStep(parallel).AddStep(left).AddStep(right).AddStep(refund)
            .WithTriggerConnection(parallel.Id)
            .WithConnection(parallel.Id, left.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(parallel.Id, right.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(left.Id, refund.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(right.Id, refund.Id, sourceHandle: ContainerHandles.Body)
            .Build();
    }

    private static Automation TwoLoops(StepConfiguration refund)
    {
        var first = ForEachStep("${trigger.first}");
        var second = ForEachStep("${trigger.second}");
        return new AutomationBuilder()
            .AddStep(first).AddStep(second).AddStep(refund)
            .WithTriggerConnection(first.Id)
            .WithConnection(first.Id, refund.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(first.Id, second.Id, sourceHandle: ContainerHandles.Done)
            .WithConnection(second.Id, refund.Id, sourceHandle: ContainerHandles.Body)
            .Build();
    }

    /// <summary>
    /// The refund was made, and then the step failed. The next attempt has to find it: nothing is left to refund, and
    /// the cap has no room for the same refund twice.
    /// </summary>
    [Theory]
    [InlineData(null, 100)]
    [InlineData("60", 60)]
    public async Task RefundThatUsedTheWholeCap_CompletesWhenTheStepRunsAgain(string? amount, decimal expected)
    {
        var payment = await CreatePaymentAsync(100m);
        _refundCap = expected;

        await RunAsync(SingleStep(RefundStep(payment.ToString(), amount)), middleware: new FailAfterSuccessMiddleware(_ => "once"));

        (await GetRefundsAsync(payment)).ShouldBe([expected]);
    }

    [Fact]
    public async Task NewRefundOverTheCap_IsStillRefused()
    {
        var payment = await CreatePaymentAsync(100m);
        _refundCap = 15m;
        await using var harness = CreateHarness(new FailAfterSuccessMiddleware(_ => "once"));

        var workflow = await harness.RunAsync(
            Loop(ForEachStep("${trigger.items}"), RefundStep(payment.ToString(), 10)),
            new() { ["items"] = new List<object?> { "a", "b" } });

        workflow.Status.ShouldBe(WorkflowStatus.Terminated);
        (await GetRefundsAsync(payment)).ShouldBe([10m]);
    }

    /// <summary>
    /// Version 2.14.2 gave every round the same key. A run that waited for a retry during the upgrade must find the
    /// refund it made before.
    /// </summary>
    [Fact]
    public async Task RefundMadeByAnEarlierVersion_IsFoundByTheRetryAfterTheUpgrade()
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        var runId = Guid.NewGuid();
        (await fixture.GetService<IPaymentService>().RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = payment,
            Amount = 10m,
            Reason = "Damaged item",
            IdempotencyKey = $"automate-refund-{runId:N}-{refund.Id:N}"
        })).Success.ShouldBeTrue();

        await using var harness = CreateHarness();
        var workflow = await harness.RunAsync(
            Loop(ForEachStep("${trigger.items}"), refund),
            new() { ["items"] = new List<object?> { "a", "b" } },
            runId);

        workflow.Status.ShouldBe(WorkflowStatus.Complete, string.Join(" | ", harness.FailureMessages));
        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m]);
    }

    /// <summary>
    /// The value comes from the configuration. An empty one does not mean "leave blank for a full refund".
    /// </summary>
    [Theory]
    [InlineData("", 0)]
    [InlineData("  ", 0)]
    [InlineData("ten", 0)]
    [InlineData("12.50", 12.5)]
    public async Task RefundAmountFromTheConfiguration_NeverRefundsEverything(string configured, decimal expected)
    {
        var payment = await CreatePaymentAsync(100m);
        await using var harness = CreateHarness();
        harness.Configuration["Umbraco:Automate:Variables:CourtesyRefund"] = configured;

        await harness.RunAsync(SingleStep(RefundStep(payment.ToString(), "$Umbraco:Automate:Variables:CourtesyRefund")));

        (await GetRefundsAsync(payment)).Sum().ShouldBe(expected, string.Join(" | ", harness.FailureMessages));
    }

    [Fact]
    public async Task ConnectionBackToAnEarlierStep_RefundsOncePerVisit()
    {
        var payment = await CreatePaymentAsync(30m);
        var refund = RefundStep(payment.ToString(), 10);
        refund.MaxRetries = 0;

        // The loop has no exit of its own: it ends when nothing is left to refund.
        var automation = new AutomationBuilder()
            .AddStep(refund)
            .WithTriggerConnection(refund.Id)
            .WithConnection(refund.Id, refund.Id)
            .Build();
        await using var harness = CreateHarness();
        var workflow = await harness.RunAsync(automation);

        workflow.Status.ShouldBe(WorkflowStatus.Terminated);
        (await GetRefundsAsync(payment)).ShouldBe([10m, 10m, 10m]);
    }

    [Fact]
    public async Task KeyEnteredByTheMerchant_IsUsedAsItIs()
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        refund.Settings["idempotencyKey"] = " courtesy-${trigger.items[0]} ";
        var loop = ForEachStep("${trigger.items}");

        await RunAsync(Loop(loop, refund), new() { ["items"] = new List<object?> { "a", "b" } });

        (await GetRefundsAsync(payment)).ShouldBe([10m]);
        var stored = await fixture.DbContext.Payments.AsNoTracking().SingleAsync(p => p.ParentPaymentId == payment);
        stored.IdempotencyKey.ShouldBe("courtesy-a");
    }

    [Fact]
    public async Task StepOutsideALoop_KeepsTheKeyOfEarlierVersions()
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), 10);
        var runId = Guid.NewGuid();

        await using var harness = CreateHarness();
        await harness.RunAsync(
            SingleStep(refund),
            runId: runId);

        var stored = await fixture.DbContext.Payments.AsNoTracking().SingleAsync(p => p.ParentPaymentId == payment);
        stored.IdempotencyKey.ShouldBe($"automate-refund-{runId:N}-{refund.Id:N}");
    }

    [Theory]
    [InlineData("${trigger.amount}", 12.5)]
    [InlineData("12.50", 12.5)]
    [InlineData(null, 100)]
    public async Task RefundAmount_AcceptsABindingANumberOrNothing(string? amount, decimal expectedRefund)
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), amount);

        await RunAsync(SingleStep(refund), new() { ["amount"] = 12.5m });

        (await GetRefundsAsync(payment)).ShouldBe([expectedRefund]);
    }

    [Theory]
    [InlineData("${trigger.missing}")]
    [InlineData("${trigger.words}")]
    public async Task RefundAmountThatDoesNotBecomeANumber_RefundsNothing(string amount)
    {
        var payment = await CreatePaymentAsync(100m);
        var refund = RefundStep(payment.ToString(), amount);

        await using var harness = CreateHarness();
        var workflow = await harness.RunAsync(SingleStep(refund), new() { ["words"] = "1,50" });

        workflow.Status.ShouldBe(WorkflowStatus.Terminated);
        (await GetRefundsAsync(payment)).ShouldBeEmpty();
    }

    private static Automation SingleStep(StepConfiguration step) =>
        new AutomationBuilder().AddStep(step).WithTriggerConnection(step.Id).Build();

    private static Automation Loop(StepConfiguration loop, StepConfiguration body) =>
        new AutomationBuilder()
            .AddStep(loop).AddStep(body)
            .WithTriggerConnection(loop.Id)
            .WithConnection(loop.Id, body.Id, sourceHandle: ContainerHandles.Body)
            .Build();

    private static StepConfiguration ForEachStep(string collection, bool runParallel = false) =>
        new StepConfigurationBuilder()
            .WithActionAlias(ForEachAlias)
            .WithName("For each")
            .WithSetting("collection", collection)
            .WithSetting("runParallel", runParallel)
            .Build();

    private static StepConfiguration WhileStep(int maxIterations) =>
        new StepConfigurationBuilder()
            .WithActionAlias(WhileAlias)
            .WithName("While")
            .WithSetting("maxIterations", maxIterations)
            .Build();

    private static StepConfiguration RefundStep(string paymentId, object? amount) =>
        new StepConfigurationBuilder()
            .WithActionAlias(MerchelloAutomateConstants.ActionAliases.ProcessRefund)
            .WithName("Refund")
            .WithErrorBehavior(StepErrorBehavior.Retry)
            .WithSetting("paymentId", paymentId)
            .WithSetting("amount", amount)
            .WithSetting("reason", "Damaged item")
            .WithSetting("isManualRefund", true)
            .Build();

    private async Task RunAsync(
        Automation automation,
        Dictionary<string, object?>? triggerOutput = null,
        FailAfterSuccessMiddleware? middleware = null)
    {
        await using var harness = CreateHarness(middleware);
        var workflow = await harness.RunAsync(automation, triggerOutput);
        workflow.Status.ShouldBe(WorkflowStatus.Complete, string.Join(" | ", harness.FailureMessages));
    }

    private AutomationEngineHarness CreateHarness(FailAfterSuccessMiddleware? middleware = null)
    {
        var authorizer = new Mock<IMerchelloAutomateAuthorizer>();
        authorizer
            .Setup(a => a.AuthorizeRefundAsync(It.IsAny<ActionContext>(), It.IsAny<Guid>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .Returns(async (ActionContext _, Guid paymentId, decimal? amount, CancellationToken _) => new RefundAuthorizationDecision
            {
                IsAllowed = _refundCap is null || (await GetRefundsAsync(paymentId)).Sum() + (amount ?? 100m) <= _refundCap,
                EffectiveCap = EffectiveRefundCap.Unlimited
            });
        authorizer
            .Setup(a => a.AuthorizeStoreAccessAsync(It.IsAny<IUser?>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Success);

        return new AutomationEngineHarness(
            infrastructure =>
            [
                new ProcessRefundAction(
                    infrastructure,
                    fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
                    authorizer.Object),
                new ChooseOutcomeAction(infrastructure, context =>
                    ((IReadOnlyDictionary<string, object?>)context.BindingData!["loop"]!)["index"] is 0 ? "skip" : "refund")
            ],
            middleware is null ? [] : [middleware]);
    }

    private async Task<Guid> CreatePaymentAsync(decimal amount)
    {
        var dataBuilder = fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: amount);
        var payment = dataBuilder.CreatePayment(invoice, amount);
        await dataBuilder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return payment.Id;
    }

    private async Task<List<decimal>> GetRefundsAsync(Guid paymentId)
    {
        fixture.DbContext.ChangeTracker.Clear();
        var refunds = await fixture.DbContext.Payments
            .AsNoTracking()
            .Where(p => p.ParentPaymentId == paymentId)
            .ToListAsync();
        return refunds.Select(p => Math.Abs(p.Amount)).ToList();
    }
}
