using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Mcp.Proposals;

public sealed class McpProposalStageContext
{
    public required string CredentialKind { get; init; }

    public required string CredentialId { get; init; }

    public Guid? UserKey { get; init; }

    public string? UserName { get; init; }

    public required string BaseUrl { get; init; }

    /// <summary>
    /// Optional resolved Backoffice user staging the proposal (e.g. from <c>Merchello.AI</c> Copilot)
    /// so Layer 8 global-resource and Administrator gates can be enforced synchronously at stage time.
    /// </summary>
    public IUser? CurrentUser { get; init; }
}
