namespace Merchello.Core.Mcp.Protocol;

/// <summary>
/// Optional per-request tool filter parsed from MCP query parameters or <c>X-Merchello-Mcp-*</c> headers
/// to restrict exposed and callable tools by modes, collections, slices, or read-only mode.
/// </summary>
public sealed class McpToolFilter
{
    public IReadOnlySet<string> Modes { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public IReadOnlySet<string> IncludeCollections { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public IReadOnlySet<string> ExcludeCollections { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public IReadOnlySet<string> IncludeSlices { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public IReadOnlySet<string> ExcludeSlices { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public bool ReadOnly { get; init; }

    public bool IsEmpty =>
        Modes.Count == 0 &&
        IncludeCollections.Count == 0 &&
        ExcludeCollections.Count == 0 &&
        IncludeSlices.Count == 0 &&
        ExcludeSlices.Count == 0 &&
        !ReadOnly;

    public bool EffectiveReadOnly =>
        ReadOnly || Modes.Any(m => McpToolCatalogMetadata.GetMode(m)?.ReadOnly == true);

    public IReadOnlySet<string> ResolveEffectiveIncludeCollections()
    {
        var merged = new HashSet<string>(IncludeCollections, StringComparer.OrdinalIgnoreCase);
        foreach (var modeName in Modes)
        {
            var mode = McpToolCatalogMetadata.GetMode(modeName);
            if (mode == null || mode.Collections.Count == 0)
            {
                continue;
            }

            foreach (var col in mode.Collections)
            {
                merged.Add(col);
            }
        }

        return merged;
    }

    public bool Matches(IMcpTool tool, out string? denialReason)
    {
        denialReason = null;

        if (EffectiveReadOnly && (tool.IsStageTool || !tool.ReadOnlyHint))
        {
            denialReason = "MCP request is running in read-only mode; non-read-only tools are disabled for this request.";
            return false;
        }

        // Base mcp:read introspection tool stays available across workflow modes and collection filters
        var isIntrospectionTool = string.Equals(tool.Name, "list_tool_collections", StringComparison.OrdinalIgnoreCase);

        if (!isIntrospectionTool)
        {
            var hasNonReadOnlyMode = Modes.Any(m => !string.Equals(m, "readonly", StringComparison.OrdinalIgnoreCase));
            var effectiveCollections = ResolveEffectiveIncludeCollections();
            if ((IncludeCollections.Count > 0 || hasNonReadOnlyMode) && !effectiveCollections.Contains(tool.Collection))
            {
                denialReason = $"Tool collection '{tool.Collection}' is not enabled by the active MCP mode/collection filter.";
                return false;
            }

            if (ExcludeCollections.Contains(tool.Collection))
            {
                denialReason = $"Tool collection '{tool.Collection}' is excluded by the active MCP filter.";
                return false;
            }
        }

        if (IncludeSlices.Count > 0 && !IncludeSlices.Contains(tool.Slice))
        {
            denialReason = $"Tool slice '{tool.Slice}' is not enabled by the active MCP slice filter.";
            return false;
        }

        if (ExcludeSlices.Contains(tool.Slice))
        {
            denialReason = $"Tool slice '{tool.Slice}' is excluded by the active MCP filter.";
            return false;
        }

        return true;
    }

    public static McpToolFilter? Parse(
        IEnumerable<string?>? modes = null,
        IEnumerable<string?>? includeCollections = null,
        IEnumerable<string?>? excludeCollections = null,
        IEnumerable<string?>? includeSlices = null,
        IEnumerable<string?>? excludeSlices = null,
        IEnumerable<string?>? readOnlyValues = null)
    {
        var parsedModes = ParseTokenSet(modes);
        var parsedIncludeCollections = ParseTokenSet(includeCollections);
        var parsedExcludeCollections = ParseTokenSet(excludeCollections);
        var parsedIncludeSlices = ParseTokenSet(includeSlices);
        var parsedExcludeSlices = ParseTokenSet(excludeSlices);
        var readOnly = ParseBoolFlag(readOnlyValues);

        var filter = new McpToolFilter
        {
            Modes = parsedModes,
            IncludeCollections = parsedIncludeCollections,
            ExcludeCollections = parsedExcludeCollections,
            IncludeSlices = parsedIncludeSlices,
            ExcludeSlices = parsedExcludeSlices,
            ReadOnly = readOnly
        };

        return filter.IsEmpty ? null : filter;
    }

    private static HashSet<string> ParseTokenSet(IEnumerable<string?>? values)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (values == null)
        {
            return set;
        }

        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            foreach (var token in raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                set.Add(token);
            }
        }

        return set;
    }

    private static bool ParseBoolFlag(IEnumerable<string?>? values)
    {
        if (values == null)
        {
            return false;
        }

        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var trimmed = raw.Trim();
            if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "1", StringComparison.Ordinal) ||
                string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
