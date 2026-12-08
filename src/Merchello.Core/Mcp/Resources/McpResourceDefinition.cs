namespace Merchello.Core.Mcp.Resources;

public sealed record McpResourceDefinition(
    string Uri,
    string Name,
    string Description,
    string MimeType,
    IReadOnlyList<string> RequiredAnyScopes,
    IReadOnlyList<string> RequiredAnyPermissions);
