using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Umbraco.Automate.Core.Actions;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Merchello.Automate.Execution;

/// <summary>
/// Names the round of the step that is running. A step that runs in a For Each or While loop keeps the same run ID and
/// step ID in every round, so those two alone cannot identify the work. <see cref="AutomationRoundReader"/> decides what
/// a round is.
/// </summary>
/// <remarks>
/// The first round of a step has no name. Merchello 2.14.2 and earlier used that key for the only refund they made in a
/// run, so a run that waits for a retry during the upgrade finds it.
/// </remarks>
internal static class AutomationLoopRound
{
    private static readonly AsyncLocal<(IStepExecutionContext Step, WorkflowDefinition? Definition)?> Current = new();

    /// <summary>
    /// Makes the workflow step that is about to run available to the action it runs.
    /// </summary>
    internal static IDisposable Begin(IStepExecutionContext step, WorkflowDefinition? definition)
    {
        var previous = Current.Value;
        Current.Value = (step, definition);
        return new RoundScope(() => Current.Value = previous);
    }

    /// <summary>
    /// Returns the name of the current round, or an empty string for the first round and outside a loop.
    /// </summary>
    internal static string Resolve(ActionContext context) =>
        Current.Value is { } current && Describe(current.Step, current.Definition) is { } round
            ? round
            : ReadInnermostIndex(context) is { } index and not 0
                ? $"-round{index.ToString(CultureInfo.InvariantCulture)}"
                : string.Empty;

    /// <summary>
    /// Whether the run has come to the current step only once. A refund under the unnamed key is then of this visit,
    /// also when a condition kept the first round away from the step.
    /// </summary>
    internal static bool IsOnlyVisit() =>
        Current.Value is { } current &&
        current.Step.ExecutionPointer is { } visit &&
        current.Step.Workflow?.ExecutionPointers.Count(v => v.StepId == visit.StepId) == 1;

    /// <summary>
    /// Describes the round of a workflow step, or returns null when its loop data cannot be read.
    /// </summary>
    internal static string? Describe(IStepExecutionContext step, WorkflowDefinition? definition)
    {
        if (step.ExecutionPointer is not { } visit || step.Workflow?.ExecutionPointers is not { } visits)
        {
            return null;
        }

        var graph = definition is null ? null : new AutomationStepGraph(definition);
        return new AutomationRoundReader(visits, graph).Read(visit) switch
        {
            null => null,
            { IsFirst: true } => string.Empty,
            { } round => $"-round{Shorten(string.Create(CultureInfo.InvariantCulture, $"{round.Path}|{round.Turn}"))}"
        };
    }

    /// <summary>
    /// Keeps the key short however deep the loops are nested: PayPal reads only the first 108 characters.
    /// </summary>
    private static string Shorten(string round) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(round)))[..16];

    private static int? ReadInnermostIndex(ActionContext context) =>
        context.BindingData is { } bindingData &&
        bindingData.TryGetValue("loop", out var loop) &&
        loop is IReadOnlyDictionary<string, object?> values &&
        values.TryGetValue("index", out var index) &&
        index is int number
            ? number
            : null;

    private sealed class RoundScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
