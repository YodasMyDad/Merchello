using Merchello.Core.Mcp.Models;

namespace Merchello.Core.Mcp.Resources;

public interface IMcpResourceProvider
{
    IReadOnlyList<McpResourceDefinition> ListResources(AuthenticatedMcpContext auth);

    IReadOnlyList<McpResourceTemplateDefinition> ListResourceTemplates(AuthenticatedMcpContext auth) => [];

    Task<(bool Found, bool Authorized, string? MimeType, string? Text, string? ErrorMessage)> ReadResourceAsync(
        string uri,
        AuthenticatedMcpContext auth,
        string baseUrl,
        CancellationToken ct = default);
}
