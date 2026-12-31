using Merchello.Core.Mcp.Models;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// One proposal that is staged and applied for real.
/// </summary>
/// <param name="Name">Name shown in the test list.</param>
/// <param name="Kind">The action.</param>
/// <param name="PrepareAsync">Adds the records it needs and returns the arguments an assistant sends.</param>
internal sealed record McpProposalScenario(string Name, McpActionKind Kind, Func<McpProposalReviewHost, Task<object>> PrepareAsync)
{
    /// <summary>
    /// Whether applying it brings the record to the listed values, so that the same payload lists nothing afterwards.
    /// Not so for a new record and for an amount that is added.
    /// </summary>
    public bool ReachesListedValues { get; init; }

    /// <summary>Whether the proposal is for the second store instead of the default one.</summary>
    public bool InSecondStore { get; init; }

    /// <summary>What the person types in the hand-off form.</summary>
    public Dictionary<string, string> Secrets { get; init; } = [];
}
