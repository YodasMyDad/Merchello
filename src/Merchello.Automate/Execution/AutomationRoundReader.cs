using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using WorkflowCore.Models;

namespace Merchello.Automate.Execution;

/// <summary>
/// Works out which visits to a step are the same work. Umbraco Automate can visit a step several times in one run.
/// </summary>
/// <remarks>
/// These are new work:
/// <list type="bullet">
/// <item>another position in a For Each or While loop, and another loop;</item>
/// <item>a visit after a container that the merchant connected to its end, when the step also ran inside;</item>
/// <item>a visit after a connection back, when the step could run each time.</item>
/// </list>
/// These are the same work: branches that meet at a step, the extra visit that Umbraco Automate makes after a container
/// whose branches meet, and a retry. The answer only uses what led to the visit: the path to it and the containers that
/// were finished before it. All of that is settled before the visit starts, so a retry, a restart, the clock and the order
/// in which the visits are loaded do not change it.
/// </remarks>
internal sealed class AutomationRoundReader(ExecutionPointerCollection visits, AutomationStepGraph? graph)
{
    private static readonly ConcurrentDictionary<Type, (PropertyInfo? Index, PropertyInfo? Loop, PropertyInfo? Parent)> PositionProperties = new();

    private readonly Dictionary<string, AutomationRound?> _rounds = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns the round of the visit, or null when its loop data cannot be read.
    /// </summary>
    internal AutomationRound? Read(ExecutionPointer visit)
    {
        if (!_rounds.TryGetValue(visit.Id, out var round))
        {
            _rounds[visit.Id] = null;
            round = _rounds[visit.Id] = FindRound(visit);
        }

        return round;
    }

    /// <summary>
    /// Reads each enclosing container and the position in it, outermost first. Umbraco Automate keeps this in an internal
    /// record, and its public binding data only names the innermost loop, so the record is read by property name.
    /// </summary>
    internal static IReadOnlyList<(Guid Container, int Index)>? ReadPositions(object? position)
    {
        var positions = new List<(Guid Container, int Index)>();
        while (position is not null)
        {
            var (indexProperty, loopProperty, parentProperty) = PositionProperties.GetOrAdd(
                position.GetType(),
                static type => (type.GetProperty("Index"), type.GetProperty("ContainerStepId"), type.GetProperty("Parent")));

            if (parentProperty is null ||
                indexProperty?.GetValue(position) is not int index ||
                loopProperty?.GetValue(position) is not Guid container)
            {
                return null;
            }

            positions.Insert(0, (container, index));
            position = parentProperty.GetValue(position);
        }

        return positions;
    }

    private AutomationRound? FindRound(ExecutionPointer visit)
    {
        var way = GetWay(visit);
        if (ReadLevels(visit, way) is not { } levels)
        {
            return null;
        }

        var path = string.Concat(levels);
        var turn = 0;
        foreach (var (container, next) in GetFinishedContainers(way))
        {
            var inside = visits.Where(v => v.StepId == visit.StepId && v.Scope.Contains(container.Id)).ToList();
            if (graph?.IsWhereBranchesMeet(container.StepId, next.StepId) != true)
            {
                turn = inside.Select(Read).OfType<AutomationRound>()
                    .Where(round => round.Path == path)
                    .Select(round => round.Turn + 1)
                    .Append(turn)
                    .Max();
                continue;
            }

            // The branches already went on from the step where they meet, so this visit repeats one of theirs. When no
            // branch ran, there is nothing to repeat and the visit is real work.
            var level = container.Scope.Count + 1;
            var repeated = inside
                .Where(v => GetWay(v).Any(earlier => earlier.StepId == next.StepId && earlier.Scope.Contains(container.Id)))
                .Select(Read)
                .OfType<AutomationRound>()
                .OrderBy(round => round.PathWithout(level) == path ? 0 : 1)
                .ThenBy(round => round.Path, StringComparer.Ordinal)
                .ThenBy(round => round.Turn)
                .FirstOrDefault();
            if (repeated is not null)
            {
                return repeated;
            }
        }

        return new AutomationRound(levels, turn, turn == 0 && IsFirstPath(visit, levels));
    }

    /// <summary>
    /// The path to the visit, one text for each level.
    /// </summary>
    private List<string>? ReadLevels(ExecutionPointer visit, IReadOnlyList<ExecutionPointer> way)
    {
        if (ReadPositions(visit.ContextItem) is not { } positions)
        {
            return null;
        }

        var levels = new List<string> { string.Empty };
        for (var index = 0; index < positions.Count; index++)
        {
            // The scope names the containers innermost first.
            var container = visits.FindById(visit.Scope.ElementAtOrDefault(positions.Count - 1 - index) ?? string.Empty);
            levels.Add(container is not null && graph?.IsParallel(container.StepId) == true
                ? string.Empty
                : string.Create(CultureInfo.InvariantCulture, $"/{positions[index].Container:N}:{positions[index].Index}"));
        }

        foreach (var back in GetConnectionsBack(visit, way))
        {
            levels[Math.Min(back.Scope.Count, positions.Count)] += string.Create(CultureInfo.InvariantCulture, $"+{back.StepId}");
        }

        return levels;
    }

    /// <summary>
    /// The visits on the way that came back to an earlier step, when the step of <paramref name="visit"/> could run on
    /// each lap. A lap that only waits until something is ready is no new round.
    /// </summary>
    private IEnumerable<ExecutionPointer> GetConnectionsBack(ExecutionPointer visit, IReadOnlyList<ExecutionPointer> way)
    {
        var onTheWay = way.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        var path = new List<ExecutionPointer>();
        foreach (var step in way)
        {
            var start = path.FindIndex(earlier => earlier.StepId == step.StepId);
            if (start >= 0)
            {
                var lap = path[start..].Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
                if (path[start..].Any(v => v.StepId == visit.StepId) ||
                    visits.Any(v =>
                        v.PredecessorId is { } predecessor &&
                        lap.Contains(predecessor) &&
                        !onTheWay.Contains(v.Id) &&
                        graph?.Reaches(v.StepId, visit.StepId) != false))
                {
                    yield return step;
                }

                path.RemoveRange(start, path.Count - start);
            }

            path.Add(step);
        }
    }

    private bool IsFirstPath(ExecutionPointer visit, IReadOnlyList<string> levels)
    {
        if (graph?.GetFirstLoops(visit.StepId) is not { } firstLoops)
        {
            return levels.All(string.IsNullOrEmpty);
        }

        var loops = visit.Scope
            .Reverse()
            .Select(id => visits.FindById(id)?.StepId ?? -1)
            .Where(stepId => !graph.IsParallel(stepId));
        return loops.SequenceEqual(firstLoops) &&
            levels.All(level => level.Length == 0 || level.EndsWith(":0", StringComparison.Ordinal));
    }

    /// <summary>
    /// The containers that the run finished on the way, the latest first, each with the visit that followed it.
    /// </summary>
    private static IEnumerable<(ExecutionPointer Container, ExecutionPointer Next)> GetFinishedContainers(
        IReadOnlyList<ExecutionPointer> way)
    {
        for (var index = way.Count - 2; index >= 0; index--)
        {
            if (!way[index + 1].Scope.Contains(way[index].Id))
            {
                yield return (way[index], way[index + 1]);
            }
        }
    }

    /// <summary>
    /// Every visit that led to this one, and the visit itself as the last.
    /// </summary>
    private List<ExecutionPointer> GetWay(ExecutionPointer visit)
    {
        var way = new List<ExecutionPointer>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = visit; current is not null && seen.Add(current.Id);)
        {
            way.Add(current);
            current = string.IsNullOrEmpty(current.PredecessorId) ? null : visits.FindById(current.PredecessorId);
        }

        way.Reverse();
        return way;
    }
}
