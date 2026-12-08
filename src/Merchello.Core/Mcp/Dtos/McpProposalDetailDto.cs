using Merchello.Core.Mcp.Proposals;

namespace Merchello.Core.Mcp.Dtos;

public class McpProposalDetailDto : McpProposalListItemDto
{
    public McpProposalPreview? Preview { get; set; }

    public List<string> TargetIds { get; set; } = [];

    public List<string> RequiredPermissions { get; set; } = [];

    public string? ResultJson { get; set; }

    public string? ErrorCode { get; set; }

    public DateTime? ConfirmedAtUtc { get; set; }

    public DateTime DateUpdatedUtc { get; set; }
}
