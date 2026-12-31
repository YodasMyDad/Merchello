using Merchello.Automate.Execution;
using Merchello.Tests.Automate.Engine;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Newtonsoft.Json;
using Shouldly;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Testing.Builders;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Automate;

/// <summary>
/// Runs made-up automations through the real Umbraco Automate engine and compares the work they do with a simple model:
/// loops, nested loops, parallel branches and containers that all share one step, with steps that fail after their work.
/// </summary>
public class AutomationLoopModelTests(ITestOutputHelper output)
{
    private const int AutomationsPerGroup = 120;

    private static readonly JsonSerializerSettings StoredFormat = new() { TypeNameHandling = TypeNameHandling.All };

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task MadeUpAutomations_DoTheWorkOfEachRoundOnce(int group)
    {
        var sizes = new List<int>();
        for (var number = 0; number < AutomationsPerGroup; number++)
        {
            var seed = group * 1000 + number;
            sizes.Add(await RunAndCompareAsync(seed));
        }

        // Without this, a generator that only makes empty automations would pass.
        output.WriteLine($"Work per automation: {string.Join(", ", sizes)}");
        sizes.Count(size => size > 1).ShouldBeGreaterThan(AutomationsPerGroup / 3);
    }

    private static async Task<int> RunAndCompareAsync(int seed)
    {
        var random = new Random(seed);
        var root = new WorkflowPart(1, CreateContainer(random, depth: 1), EndsInWork: false);
        var work = new StepConfigurationBuilder()
            .WithActionAlias(RecordWorkAction.ActionAlias)
            .WithName("Work")
            .WithErrorBehavior(StepErrorBehavior.Retry)
            .Build();
        work.MaxRetries = 20;

        var action = default(RecordWorkAction);
        await using var harness = new AutomationEngineHarness(infrastructure =>
        [
            action = new RecordWorkAction(infrastructure, Mock.Of<IServiceScopeFactory>())
            {
                FailsAfterItsWork = () => random.Next(4) == 0
            },
            new ChooseOutcomeAction(infrastructure, _ => null)
        ]);

        var names = new Dictionary<string, string>();
        var places = new Dictionary<string, string>();
        harness.OnStep = step =>
        {
            if (step.Step.Name != "Work")
            {
                return;
            }

            // The run goes on from here after a restart: the visits come back from the database in any order, and the
            // clock may have moved.
            var name = Describe(step.ExecutionPointer, step.Workflow.ExecutionPointers, harness.Definition!);
            Describe(step.ExecutionPointer, Restore(step.Workflow.ExecutionPointers, random), harness.Definition!)
                .ShouldBe(name, $"seed {seed}");
            names.TryAdd(step.ExecutionPointer.Id, name);
            names[step.ExecutionPointer.Id].ShouldBe(name, $"seed {seed}: a retry");
            places.TryAdd(name, DescribePlace(step.ExecutionPointer, step.Workflow.ExecutionPointers, harness.Definition!));
        };

        var workflow = await harness.RunAsync(Build(root, work));

        workflow.Status.ShouldBe(WorkflowStatus.Complete, $"seed {seed}: {string.Join(" | ", harness.FailureMessages)}");
        action!.Work.Count.ShouldBe(places.Count, $"seed {seed}");
        places.Values.Order(StringComparer.Ordinal)
            .ShouldBe(Expect(root, place: string.Empty).AllPlaces.Order(StringComparer.Ordinal), $"seed {seed}");

        // A visit keeps its name after everything that followed it.
        var restored = Restore(workflow.ExecutionPointers, random);
        foreach (var (visit, name) in names)
        {
            Describe(restored.FindById(visit), restored, harness.Definition!).ShouldBe(name, $"seed {seed}");
        }

        return action.Work.Count;
    }

    /// <summary>
    /// The model. <c>Turns</c> is the work done one after the other at this place; the others are inside loops.
    /// </summary>
    private static (int Turns, List<string> InLoops, IEnumerable<string> AllPlaces) Expect(WorkflowPart? part, string place)
    {
        if (part?.Container is not { } container)
        {
            return Create(part is { EndsInWork: true } ? 1 : 0, []);
        }

        var turns = 0;
        var inLoops = new List<string>();
        for (var round = 0; round < (container.Rounds ?? 1); round++)
        {
            var roundPlace = container.Rounds is null ? place : $"{place}/{container.Id:N}:{round}";
            var branches = container.Branches.Select(branch => Expect(branch, roundPlace)).ToList();

            // Branches that meet do the work once.
            var branchTurns = branches.Max(branch => branch.Turns);
            inLoops.AddRange(branches.SelectMany(branch => branch.InLoops));
            if (container.Rounds is null)
            {
                turns = branchTurns;
            }
            else
            {
                inLoops.AddRange(Enumerable.Repeat(roundPlace, branchTurns));
            }
        }

        if (container.BranchesMeet)
        {
            // One more visit after the container: new work only when no round ran.
            return Create(turns + inLoops.Count == 0 && container.IsFollowedByWork ? 1 : turns, inLoops);
        }

        var after = Expect(container.Done, place);
        return Create(turns + after.Turns, [.. inLoops, .. after.InLoops]);

        (int, List<string>, IEnumerable<string>) Create(int count, List<string> loops) =>
            (count, loops, loops.Concat(Enumerable.Repeat(place, count)));
    }

    private static WorkflowPart CreatePart(Random random, int depth)
    {
        var fillers = random.Next(3) / 2;
        return random.Next(10) switch
        {
            < 5 => new WorkflowPart(fillers, null, EndsInWork: true),
            < 6 => new WorkflowPart(Math.Max(1, fillers), null, EndsInWork: false),
            _ when depth < 4 => new WorkflowPart(fillers, CreateContainer(random, depth + 1), EndsInWork: false),
            _ => new WorkflowPart(fillers, null, EndsInWork: true)
        };
    }

    private static WorkflowContainer CreateContainer(Random random, int depth)
    {
        var kind = random.Next(3);
        return new WorkflowContainer(
            Guid.NewGuid(),
            IsWhile: kind == 1,
            RunsRoundsInParallel: random.Next(2) == 0,
            Rounds: kind switch { 0 => random.Next(4), 1 => random.Next(1, 3), _ => null },
            Enumerable.Range(0, random.Next(1, 4)).Select(_ => CreatePart(random, depth)).ToList(),
            Done: random.Next(2) == 0 ? CreatePart(random, depth) : null);
    }

    private static Automation Build(WorkflowPart root, StepConfiguration work)
    {
        var builder = new AutomationBuilder();
        builder.AddStep(work);
        builder.WithTriggerConnection(Add(root));
        return builder.Build();

        Guid Add(WorkflowPart part)
        {
            var chain = Enumerable.Range(0, part.Fillers)
                .Select(_ => new StepConfigurationBuilder().WithActionAlias(ChooseOutcomeAction.ActionAlias).WithName("Filler").Build())
                .ToList();
            chain.ForEach(step => builder.AddStep(step));
            var ids = chain.Select(step => step.Id).ToList();
            if (part.EndsInWork)
            {
                ids.Add(work.Id);
            }
            else if (part.Container is { } container)
            {
                ids.Add(AddContainer(container));
            }

            for (var index = 1; index < ids.Count; index++)
            {
                builder.WithConnection(ids[index - 1], ids[index]);
            }

            return ids[0];
        }

        Guid AddContainer(WorkflowContainer container)
        {
            var step = new StepConfigurationBuilder()
                .WithActionAlias(container.Rounds is null ? "umbracoAutomate.parallel" : container.IsWhile ? "umbracoAutomate.while" : "umbracoAutomate.forEach")
                .WithName("Container");
            if (container is { Rounds: { } rounds, IsWhile: false })
            {
                step.WithSetting("collection", $"[{string.Join(",", Enumerable.Range(1, rounds))}]");
                step.WithSetting("runParallel", container.RunsRoundsInParallel);
            }
            else if (container.Rounds is { } most)
            {
                step.WithSetting("maxIterations", most);
            }

            var configuration = step.Build();
            configuration.Id = container.Id;
            builder.AddStep(configuration);
            foreach (var branch in container.Branches.Select(Add).Distinct().ToList())
            {
                builder.WithConnection(container.Id, branch, sourceHandle: ContainerHandles.Body);
            }

            if (container.Done is { } done)
            {
                builder.WithConnection(container.Id, Add(done), sourceHandle: ContainerHandles.Done);
            }

            return container.Id;
        }
    }

    /// <summary>
    /// Where the visit is, without the Parallel steps around it. Read here on its own, as the thing under test does it too.
    /// </summary>
    private static string DescribePlace(ExecutionPointer visit, ExecutionPointerCollection visits, WorkflowDefinition definition)
    {
        var place = string.Empty;
        var item = visit.ContextItem;
        foreach (var scope in visit.Scope)
        {
            var type = item!.GetType();
            var container = definition.Steps.FindById(visits.FindById(scope).StepId);
            if (container.BodyType.Name != "ParallelContainerStepBody")
            {
                place = $"/{type.GetProperty("ContainerStepId")!.GetValue(item):N}:{type.GetProperty("Index")!.GetValue(item)}{place}";
            }

            item = type.GetProperty("Parent")!.GetValue(item);
        }

        return place;
    }

    private static ExecutionPointerCollection Restore(ExecutionPointerCollection visits, Random random)
    {
        var restored = JsonConvert.DeserializeObject<List<ExecutionPointer>>(
            JsonConvert.SerializeObject(visits.ToList(), StoredFormat), StoredFormat)!;
        restored.ForEach(visit => visit.StartTime = visit.StartTime?.AddMinutes(random.Next(-60, 60)));
        return new ExecutionPointerCollection(restored.OrderBy(_ => random.Next()).ToList());
    }

    private static string Describe(ExecutionPointer visit, ExecutionPointerCollection visits, WorkflowDefinition definition)
    {
        var step = new Mock<IStepExecutionContext>();
        step.SetupGet(s => s.ExecutionPointer).Returns(visits.FindById(visit.Id));
        step.SetupGet(s => s.Workflow).Returns(new WorkflowInstance { ExecutionPointers = visits });
        return AutomationLoopRound.Describe(step.Object, definition)!;
    }
}
