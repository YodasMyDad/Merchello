using WorkflowCore.Models;

namespace Merchello.Automate.Execution;

/// <summary>
/// Answers questions about the steps of an automation and the connections between them, as Umbraco Automate compiled them.
/// </summary>
internal sealed class AutomationStepGraph(WorkflowDefinition definition)
{
    /// <summary>
    /// The compiled bodies of For Each, While and Parallel steps are named after this.
    /// </summary>
    private const string ContainerBodySuffix = "ContainerStepBody";

    private const string ParallelBodyName = "Parallel" + ContainerBodySuffix;

    private Dictionary<int, IReadOnlyList<int>>? _firstLoops;

    /// <summary>
    /// Whether the step is a Parallel step. Umbraco Automate gives its branches a loop position too, which is always 0.
    /// </summary>
    internal bool IsParallel(int stepId) => definition.Steps.FindById(stepId)?.BodyType.Name == ParallelBodyName;

    /// <summary>
    /// Whether <paramref name="nextStepId"/> follows the container only because its branches meet there. Umbraco Automate
    /// runs such a step inside each branch and once more after the container. The rule is that of its compiler: the
    /// nearest step that every branch reaches without passing through another container. A step that the merchant
    /// connected to the end of the container is not one, unless the branches meet there anyway.
    /// </summary>
    internal bool IsWhereBranchesMeet(int containerId, int nextStepId)
    {
        var branches = GetChildren(containerId).Distinct().ToList();
        if (branches.Count < 2)
        {
            return false;
        }

        var common = branches
            .Select(branch => Walk([branch], canEnter: step => !IsContainer(step)).Keys.ToHashSet())
            .Aggregate((all, reached) =>
            {
                all.IntersectWith(reached);
                return all;
            });
        if (!common.Contains(nextStepId))
        {
            return false;
        }

        var distances = Walk(branches, canEnter: _ => true);
        return distances[nextStepId] == common.Min(step => distances[step]);
    }

    /// <summary>
    /// Whether a connection, or a chain of them, leads from the one step to the other.
    /// </summary>
    internal bool Reaches(int fromStepId, int toStepId) => Walk([fromStepId], canEnter: _ => true).ContainsKey(toStepId);

    /// <summary>
    /// The For Each and While steps around the first place where the automation comes to the step, outermost first. The
    /// body of a container comes before the steps after it.
    /// </summary>
    internal IReadOnlyList<int>? GetFirstLoops(int stepId)
    {
        if (_firstLoops is null)
        {
            _firstLoops = [];
            var pending = new Stack<(int StepId, IReadOnlyList<int> Loops)>([(0, [])]);
            while (pending.TryPop(out var next))
            {
                if (!_firstLoops.TryAdd(next.StepId, next.Loops))
                {
                    continue;
                }

                // A stack returns the last item first.
                foreach (var following in GetOutcomes(next.StepId).Reverse())
                {
                    pending.Push((following, next.Loops));
                }

                IReadOnlyList<int> bodyLoops = IsParallel(next.StepId) ? next.Loops : [.. next.Loops, next.StepId];
                foreach (var child in GetChildren(next.StepId).Reverse())
                {
                    pending.Push((child, bodyLoops));
                }
            }
        }

        return _firstLoops.GetValueOrDefault(stepId);
    }

    private bool IsContainer(int stepId) =>
        definition.Steps.FindById(stepId)?.BodyType.Name.EndsWith(ContainerBodySuffix, StringComparison.Ordinal) == true;

    private IEnumerable<int> GetChildren(int stepId) => definition.Steps.FindById(stepId)?.Children ?? [];

    private IEnumerable<int> GetOutcomes(int stepId) =>
        definition.Steps.FindById(stepId)?.Outcomes.Select(outcome => outcome.NextStep) ?? [];

    /// <summary>
    /// Every step that can be reached, with the number of connections to it. The steps at the start are always entered.
    /// </summary>
    private Dictionary<int, int> Walk(IEnumerable<int> start, Func<int, bool> canEnter)
    {
        var distances = start.Distinct().ToDictionary(step => step, _ => 0);
        var pending = new Queue<int>(distances.Keys);
        while (pending.TryDequeue(out var step))
        {
            foreach (var next in GetChildren(step).Concat(GetOutcomes(step)))
            {
                if (canEnter(next) && distances.TryAdd(next, distances[step] + 1))
                {
                    pending.Enqueue(next);
                }
            }
        }

        return distances;
    }
}
