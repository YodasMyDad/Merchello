namespace Merchello.Core.Mcp.Prompts;

public sealed record McpPromptArgumentDefinition(
    string Name,
    string Description,
    bool Required = false);
