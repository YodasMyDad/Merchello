namespace Merchello.Core.Mcp.Proposals;

public sealed class McpProposalStageContext
{
    public required string CredentialKind { get; init; }

    public required string CredentialId { get; init; }

    public Guid? UserKey { get; init; }

    public string? UserName { get; init; }

    public required string BaseUrl { get; init; }
}
