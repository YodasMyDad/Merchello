namespace Merchello.Core.Mcp.Dtos;

public class McpOAuthConsentDecisionResultDto
{
    public string RedirectUrl { get; set; } = string.Empty;

    public bool Approved { get; set; }
}
