namespace Merchello.Core.Mcp.Dtos;

public class McpScopeInfoDto
{
    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public bool IsWriteScope { get; set; }

    public List<string> RequiredPermissions { get; set; } = [];

    public bool UserCanGrant { get; set; }
}
