namespace Merchello.Tests.Automate.Engine;

/// <summary>
/// A For Each, While or Parallel step in a made-up automation. <paramref name="Rounds"/> is null for Parallel.
/// </summary>
public sealed record WorkflowContainer(
    Guid Id,
    bool IsWhile,
    bool RunsRoundsInParallel,
    int? Rounds,
    IReadOnlyList<WorkflowPart> Branches,
    WorkflowPart? Done)
{
    /// <summary>
    /// Whether the branches meet at the work step. Two connections straight to it are one branch.
    /// </summary>
    public bool BranchesMeet =>
        HasSeveralBranches &&
        Branches.All(part => part.ComesToWork) &&
        Done is null or { Fillers: 0, EndsInWork: true };

    /// <summary>
    /// Whether the work step also runs after the container. The merchant connected it, or the compiler does so because
    /// the branches meet there.
    /// </summary>
    public bool IsFollowedByWork =>
        Done is { Fillers: 0, EndsInWork: true } ||
        (Done is null && HasSeveralBranches && Branches.All(part => part.IsConnectedToWork));

    private bool HasSeveralBranches =>
        Branches.Count(part => part.Fillers > 0 || !part.EndsInWork) +
        (Branches.Any(part => part is { Fillers: 0, EndsInWork: true }) ? 1 : 0) > 1;
}
