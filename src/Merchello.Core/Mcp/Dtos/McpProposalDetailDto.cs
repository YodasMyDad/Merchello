using Merchello.Core.Mcp.Proposals;

namespace Merchello.Core.Mcp.Dtos;

public class McpProposalDetailDto : McpProposalListItemDto
{
    public Guid? StoreId { get; set; }

    public string? StoreKey { get; set; }

    public string? StoreDisplayName { get; set; }

    public McpProposalPreview? Preview { get; set; }

    public List<string> TargetIds { get; set; } = [];

    public string? ResultJson { get; set; }

    public string? ErrorCode { get; set; }

    public DateTime? ConfirmedAtUtc { get; set; }

    public DateTime DateUpdatedUtc { get; set; }
}
