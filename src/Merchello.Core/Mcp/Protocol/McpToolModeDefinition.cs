namespace Merchello.Core.Mcp.Protocol;

/// <summary>
/// Named workflow preset (inspired by Umbraco MCP Modes) that activates a focused set of tool collections
/// or enforces read-only filtering to keep LLM context windows lean.
/// </summary>
public sealed record McpToolModeDefinition(
    string Name,
    string Description,
    IReadOnlyList<string> Collections,
    bool ReadOnly = false);
