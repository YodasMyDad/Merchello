namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Where the values of a payload path are stored.
/// </summary>
/// <param name="Path">
/// Payload path of one value, or, when <paramref name="Column"/> has a <c>*</c>, of the object that has the values.
/// List items have the path of their list.
/// </param>
/// <param name="Entity">
/// The record that stores the value, or <see langword="null"/> when nothing there limits it: it is part of a JSON
/// column, it is not stored, or the handler checks it against a fixed list.
/// </param>
/// <param name="Column">Property of the record; <c>*</c> stands for the name of the value.</param>
/// <param name="MaxLength">The limit of the service, for a value whose column has none.</param>
internal sealed record McpProposalStorage(string Path, Type? Entity, string Column = "*", int? MaxLength = null)
{
    /// <summary>The property that stores the value at a path, or <see langword="null"/> when this is not its storage.</summary>
    public string? FindColumn(string path)
    {
        if (!Column.Contains('*'))
        {
            return path.Equals(Path, StringComparison.OrdinalIgnoreCase) ? Column : null;
        }

        var end = path.LastIndexOf('.');
        var parent = end < 0 ? string.Empty : path[..end];
        return parent.Equals(Path, StringComparison.OrdinalIgnoreCase) ? Column.Replace("*", path[(end + 1)..]) : null;
    }
}
