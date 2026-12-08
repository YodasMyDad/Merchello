namespace Merchello.Core.Mcp.Dtos;

public class McpApiKeyListDto
{
    public List<McpApiKeyDto> Items { get; set; } = [];

    public int TotalCount { get; set; }
}
