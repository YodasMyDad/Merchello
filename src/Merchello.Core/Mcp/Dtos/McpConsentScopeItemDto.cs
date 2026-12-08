namespace Merchello.Core.Mcp.Dtos;

public class McpConsentScopeItemDto
{
    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public bool IsWriteScope { get; set; }

    public bool UserCanGrant { get; set; }

    public string? IneligibleReason { get; set; }
}
