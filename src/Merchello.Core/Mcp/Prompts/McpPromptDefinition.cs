namespace Merchello.Core.Mcp.Prompts;

public sealed record McpPromptDefinition(
    string Name,
    string Description,
    IReadOnlyList<McpPromptArgumentDefinition> Arguments);
