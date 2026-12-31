using Merchello.Tests.Automate.Engine;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Testing.Builders;
using WorkflowCore.Models;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// Merchants can connect a step back to an earlier one. Runs such automations through the real Umbraco Automate engine:
/// each lap that comes to the work does it again, and a lap that only waits does not.
/// </summary>
public class AutomationConnectionBackTests
{
    private const string Back = "back";
    private const string Onward = "onward";

    private readonly StepConfiguration _work = CreateStep(RecordWorkAction.ActionAlias);
    private readonly StepConfiguration _start = CreateStep(ChooseOutcomeAction.ActionAlias);
    private readonly StepConfiguration _decide = CreateStep(ChooseOutcomeAction.ActionAlias);

    [Fact]
    public async Task WorkOnTheLap_IsDoneInEachLap()
    {
        var automation = new AutomationBuilder().AddStep(_work).AddStep(_decide)
            .WithTriggerConnection(_work.Id)
            .WithConnection(_work.Id, _decide.Id)
            .Build();
        Connect(automation, _decide, _work, Back);

        (await RunAsync(automation, laps: 3)).ShouldBe(3);
    }

    [Fact]
    public async Task WorkBesideTheLap_IsDoneInEachLap()
    {
        var automation = new AutomationBuilder().AddStep(_start).AddStep(_work).AddStep(_decide)
            .WithTriggerConnection(_start.Id)
            .WithConnection(_start.Id, _work.Id)
            .WithConnection(_start.Id, _decide.Id)
            .Build();
        Connect(automation, _decide, _start, Back);

        (await RunAsync(automation, laps: 3)).ShouldBe(3);
    }

    /// <summary>
    /// One branch waits a few laps until something is ready, the other does not. They meet at the work.
    /// </summary>
    [Fact]
    public async Task LapsThatOnlyWait_AreNoNewWork()
    {
        var parallel = CreateStep("umbracoAutomate.parallel");
        var other = CreateStep("umbracoAutomate.parallel");
        var automation = new AutomationBuilder()
            .AddStep(parallel).AddStep(_start).AddStep(_decide).AddStep(other).AddStep(_work)
            .WithTriggerConnection(parallel.Id)
            .WithConnection(parallel.Id, _start.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(parallel.Id, other.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(_start.Id, _decide.Id)
            .WithConnection(other.Id, _work.Id, sourceHandle: ContainerHandles.Done)
            .Build();
        Connect(automation, _decide, _start, Back);
        Connect(automation, _decide, _work, Onward);

        (await RunAsync(automation, laps: 3)).ShouldBe(1);
    }

    [Theory]
    [InlineData("umbracoAutomate.while", 6)]
    [InlineData("umbracoAutomate.parallel", 3)]
    public async Task ContainerOnTheLap_DoesItsWorkInEachLap(string containerAlias, int expected)
    {
        var container = CreateStep(containerAlias);
        container.Settings["maxIterations"] = 2;
        var automation = new AutomationBuilder().AddStep(container).AddStep(_start).AddStep(_work).AddStep(_decide)
            .WithTriggerConnection(container.Id)
            .WithConnection(container.Id, _start.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(container.Id, _work.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(_start.Id, _work.Id)
            .WithConnection(container.Id, _decide.Id, sourceHandle: ContainerHandles.Done)
            .Build();
        Connect(automation, _decide, container, Back);

        (await RunAsync(automation, laps: 3)).ShouldBe(expected);
    }

    private static StepConfiguration CreateStep(string alias) =>
        new StepConfigurationBuilder().WithActionAlias(alias).WithName(alias).Build();

    private static void Connect(Automation automation, StepConfiguration from, StepConfiguration to, string outcome) =>
        automation.Connections.Add(new StepConnection { SourceStepId = from.Id, TargetStepId = to.Id, Outcome = outcome });

    private static async Task<int> RunAsync(Automation automation, int laps)
    {
        RecordWorkAction? action = null;
        var decide = automation.Connections.First(connection => connection.Outcome == Back).SourceStepId;
        var decisions = 0;
        await using var harness = new AutomationEngineHarness(infrastructure =>
        [
            action = new RecordWorkAction(infrastructure, Mock.Of<IServiceScopeFactory>()),
            new ChooseOutcomeAction(infrastructure, context =>
                context.StepId != decide ? null : ++decisions < laps ? Back : Onward)
        ]);

        var workflow = await harness.RunAsync(automation);

        workflow.Status.ShouldBe(WorkflowStatus.Complete, string.Join(" | ", harness.FailureMessages));
        return action!.Work.Count;
    }
}
