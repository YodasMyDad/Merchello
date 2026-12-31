using Merchello.Core.Mcp.Proposals;

namespace Merchello.Core.Mcp.Dtos;

public class McpProposalDetailDto : McpProposalListItemDto
{
    public Guid? StoreId { get; set; }

    public string? StoreKey { get; set; }

    public string? StoreDisplayName { get; set; }

    public McpProposalPreview? Preview { get; set; }

    /// <summary>
    /// The proposal is still pending but was staged by an earlier Merchello version, whose preview did not list
    /// every change. It can be viewed and cancelled, not applied.
    /// </summary>
    public bool RequiresRestaging { get; set; }

    public List<string> TargetIds { get; set; } = [];

    public string? ResultJson { get; set; }

    public string? ErrorCode { get; set; }

    public DateTime? ConfirmedAtUtc { get; set; }

    public DateTime DateUpdatedUtc { get; set; }
}
