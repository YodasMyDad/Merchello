namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// One change of a proposal: a field, its value now and the value it gets.
/// <see cref="McpProposalChangeListBuilder"/> makes these from the stored payload, so the list a person
/// reviews is the list that is applied. All text is untrusted: escape it.
/// </summary>
public sealed class McpProposalChangeItem
{
    public required string Entity { get; init; }

    public required string Field { get; init; }

    /// <summary>The value when the proposal was staged; <see langword="null"/> when it was not set.</summary>
    public string? OldValue { get; init; }

    /// <summary>The value after approval; <see langword="null"/> when the field is cleared.</summary>
    public string? NewValue { get; init; }

    public string Operation { get; init; } = "update";

    /// <summary>
    /// Extra information about the change, as it was when the proposal was staged.
    /// </summary>
    public string? Note { get; init; }

    /// <summary>
    /// Things in <see cref="NewValue"/> a reviewer can easily miss.
    /// </summary>
    public List<McpProposalAlert> Alerts { get; init; } = [];
}
