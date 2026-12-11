namespace Merchello.Core.Mcp.Resources;

/// <summary>
/// RFC 6570 parameterized MCP resource template exposed via <c>resources/templates/list</c>.
/// </summary>
public sealed record McpResourceTemplateDefinition(
    string UriTemplate,
    string Name,
    string Description,
    string MimeType,
    IReadOnlyList<string> RequiredAnyScopes,
    IReadOnlyList<string> RequiredAnyPermissions);
