using System.Text.Json.Nodes;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// The last check of a proposal: a service calls it inside the save, while it holds the write lock. So a change that
/// somebody makes between the check of the whole list and the save is not overwritten.
/// </summary>
internal static class McpProposalSaveGuard
{
    /// <summary>
    /// Returns a message when a value is no longer the one the proposal was checked against.
    /// </summary>
    /// <param name="checkedValues">The values the list of changes was checked against.</param>
    /// <param name="now">The values inside the save.</param>
    /// <param name="names">The fields to compare. All fields when not given.</param>
    public static string? FindChange(JsonObject? checkedValues, JsonObject now, IEnumerable<string>? names = null)
    {
        if (checkedValues == null)
        {
            return null;
        }

        var changed = (names ?? checkedValues.Select(p => p.Key))
            .Where(name => !McpProposalChangeListBuilder.AreEqual(
                McpProposalJson.GetProperty(checkedValues, name),
                McpProposalJson.GetProperty(now, name)))
            .ToList();
        return changed.Count == 0
            ? null
            : $"Somebody changed {string.Join(", ", changed)} while this proposal was applied. The new value was kept. Ask your AI assistant for a fresh preview.";
    }

    public static JsonObject? Item(JsonObject? state, string list, int index) =>
        state?[list] is JsonArray items && index < items.Count ? items[index] as JsonObject : null;
}
