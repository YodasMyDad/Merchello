namespace Merchello.Core.Mcp.Dtos;

public class McpOAuthConsentRequestDto
{
    public Guid RequestId { get; set; }

    public string ClientId { get; set; } = string.Empty;

    public string ClientName { get; set; } = string.Empty;

    public string RedirectUri { get; set; } = string.Empty;

    public string RedirectOrigin { get; set; } = string.Empty;

    public DateTime ExpiresAtUtc { get; set; }

    public bool AllowWriteProposalsEnabled { get; set; }

    public bool IncludeWriteProposalsRequested { get; set; }

    public List<McpConsentScopeItemDto> Scopes { get; set; } = [];
}
