using System.Text.Json.Nodes;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// The current values behind a proposal, supplied by <see cref="IMcpProposalHandler.ReadCurrentStateAsync"/>.
/// </summary>
public sealed class McpProposalState
{
    /// <summary>
    /// Current values in the shape of the payload. <see langword="null"/> when the proposal creates the record.
    /// </summary>
    public JsonObject? Current { get; init; }

    /// <summary>
    /// Whether the main record is created although there are current values (for example a note on an existing order).
    /// </summary>
    public bool IsNew { get; init; }

    /// <summary>
    /// Names of the records in the payload, by payload path. The empty path is the main record. An array whose
    /// elements have a name (<c>variants[0]</c>) is compared element by element; any other array is compared as
    /// one value, so removed items are visible too.
    /// </summary>
    public required IReadOnlyDictionary<string, string> EntityLabels { get; init; }

    /// <summary>
    /// Payload paths whose child names are free text keys instead of property names.
    /// </summary>
    public IReadOnlySet<string> DictionaryPaths { get; init; } = new HashSet<string>();

    /// <summary>
    /// Extra information for the reviewer about a value, by payload path (for example the stock a change is added to).
    /// It is not part of the change, so it may differ when the proposal is applied.
    /// </summary>
    public IReadOnlyDictionary<string, string> Notes { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Changes the services make as a result of the payload (for example another market stops being the
    /// default). Name these with the field of the record that changes.
    /// </summary>
    public IReadOnlyList<McpProposalChangeItem> Effects { get; init; } = [];

    /// <summary>
    /// State of a proposal that creates one record.
    /// </summary>
    public static McpProposalState ForNew(
        string label,
        IReadOnlyList<McpProposalChangeItem>? effects = null) => new()
    {
        EntityLabels = new Dictionary<string, string> { [string.Empty] = label },
        Effects = effects ?? []
    };

    /// <summary>
    /// State of a proposal that changes one record.
    /// </summary>
    public static McpProposalState ForExisting(
        string label,
        JsonObject current,
        IReadOnlyList<McpProposalChangeItem>? effects = null) => new()
    {
        Current = current,
        EntityLabels = new Dictionary<string, string> { [string.Empty] = label },
        Effects = effects ?? []
    };
}
