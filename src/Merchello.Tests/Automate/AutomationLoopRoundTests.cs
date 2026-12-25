using Merchello.Automate.Execution;
using Moq;
using Newtonsoft.Json;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// The name of a loop round is part of the key that keeps a refund from being made twice.
/// </summary>
public class AutomationLoopRoundTests
{
    private const int RefundStepId = 7;

    private static readonly Type IterationType =
        typeof(ActionContext).Assembly.GetTypes().Single(t => t.Name == "ForEachIterationContext");

    private readonly Guid _loop = Guid.NewGuid();

    /// <summary>
    /// The loop position goes through the database as JSON with type names when a run continues after a restart.
    /// </summary>
    [Fact]
    public void LoopPosition_AfterARestart_IsTheSame()
    {
        var iteration = CreateIteration(Guid.NewGuid(), 3, CreateIteration(_loop, 2));
        var settings = new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.All };

        var restored = JsonConvert.DeserializeObject(JsonConvert.SerializeObject(iteration, settings), settings);

        AutomationRoundReader.ReadPositions(restored).ShouldBe(AutomationRoundReader.ReadPositions(iteration));
        AutomationRoundReader.ReadPositions(iteration)![0].ShouldBe((_loop, 2));
    }

    /// <summary>
    /// The clock of a server can step back between two rounds.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(-2)]
    public void Rounds_KeepTheirOwnNamesWhateverTheClockSays(int minutesLater)
    {
        var first = CreateVisit(_loop, index: 0, minute: 10);
        var second = CreateVisit(_loop, index: 1, minute: 10 + minutesLater);
        var otherLoop = CreateVisit(Guid.NewGuid(), index: 0, minute: 10);
        var nameOfFirst = Describe(first, [first]);

        var names = new[] { nameOfFirst, Describe(second, [first, second]), Describe(otherLoop, [first, second, otherLoop]) };

        names.ShouldBeUnique();
        Describe(first, [otherLoop, second, first]).ShouldBe(nameOfFirst);
        Describe(second, [otherLoop, second, first]).ShouldBe(names[1]);
    }

    /// <summary>
    /// PayPal reads only the first 108 characters of a key.
    /// </summary>
    [Fact]
    public void KeyWithARound_FitsInTheShortestLimitOfAGateway()
    {
        var first = CreateVisit(_loop, index: 0, minute: 1);
        var second = CreateVisit(_loop, index: 1, minute: 2);

        $"automate-refund-{Guid.NewGuid():N}-{Guid.NewGuid():N}{Describe(second, [first, second])}".Length.ShouldBeLessThanOrEqualTo(108);
    }

    [Fact]
    public void LoopPositionOfAnUnknownKind_IsNotGuessed() => AutomationRoundReader.ReadPositions(new object()).ShouldBeNull();

    private static object CreateIteration(Guid loop, int index, object? parent = null) =>
        Activator.CreateInstance(IterationType, null, index, loop, parent)!;

    private static ExecutionPointer CreateVisit(Guid loop, int index, int minute) => new()
    {
        Id = Guid.NewGuid().ToString(),
        StepId = RefundStepId,
        StartTime = new DateTime(2026, 1, 1, 12, minute, 0, DateTimeKind.Utc),
        ContextItem = CreateIteration(loop, index)
    };

    private static string? Describe(ExecutionPointer pointer, List<ExecutionPointer> pointers)
    {
        var workflow = new WorkflowInstance { ExecutionPointers = new ExecutionPointerCollection(pointers) };
        var step = new Mock<IStepExecutionContext>();
        step.SetupGet(s => s.Item).Returns(pointer.ContextItem);
        step.SetupGet(s => s.ExecutionPointer).Returns(pointer);
        step.SetupGet(s => s.Workflow).Returns(workflow);
        return AutomationLoopRound.Describe(step.Object, definition: null);
    }
}
