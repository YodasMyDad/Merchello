namespace Merchello.Core.Mcp.Dtos;

public class McpProposalPageDto
{
    public List<McpProposalListItemDto> Items { get; set; } = [];

    public int Page { get; set; }

    public int PageSize { get; set; }

    public int TotalItems { get; set; }

    public int TotalPages { get; set; }
}
