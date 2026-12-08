namespace Merchello.Core.Mcp.Prompts;

public interface IMcpPromptProvider
{
    IReadOnlyList<McpPromptDefinition> ListPrompts();

    bool TryGetPrompt(
        string name,
        IReadOnlyDictionary<string, string>? arguments,
        out string? description,
        out IReadOnlyList<McpPromptMessageDto>? messages);
}
