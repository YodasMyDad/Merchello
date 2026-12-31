namespace Merchello.Core.Mcp.Proposals;

public sealed class McpProposalPreview
{
    /// <summary>
    /// Version of the change list. Previews older than <see cref="CurrentFormatVersion"/> did not list every
    /// change, so they can be viewed and cancelled but not applied.
    /// </summary>
    public const int CurrentFormatVersion = 2;

    /// <summary>
    /// Set by the proposal service, never by a handler. Zero for proposals staged by an earlier release.
    /// </summary>
    public int FormatVersion { get; init; }

    public List<McpProposalChangeItem> Changes { get; init; } = [];

    public List<string> Warnings { get; init; } = [];

    public List<string> Skipped { get; init; } = [];

    public int AffectedCount { get; init; }

    public Dictionary<string, object?>? Metadata { get; init; }
}
