namespace Merchello.Automate.Execution;

/// <summary>
/// The round of a run that one visit to a step belongs to.
/// </summary>
/// <param name="Levels">
/// For the run itself and then for each container around the visit, outermost first: the loop, the position in it, and
/// the connections back that were taken there.
/// </param>
/// <param name="Turn">How many times the step had its turn before, inside Parallel steps that end in this visit.</param>
/// <param name="IsFirst">
/// Whether this is the first round of the step according to the automation itself. It may be a round that never runs.
/// </param>
internal sealed record AutomationRound(IReadOnlyList<string> Levels, int Turn, bool IsFirst)
{
    internal string Path { get; } = string.Concat(Levels);

    /// <summary>
    /// The path as it would be without the container at the given level.
    /// </summary>
    internal string PathWithout(int level) => string.Concat(Levels.Where((_, index) => index != level));
}
