namespace Merchello.Core.Mcp.Dtos;

public class McpOAuthGrantListDto
{
    public List<McpOAuthGrantDto> Items { get; set; } = [];

    public int TotalCount { get; set; }
}
