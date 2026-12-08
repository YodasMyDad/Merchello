using Merchello.Core.Mcp.Models;

namespace Merchello.Core.Mcp.Factories;

public class CreateMcpActionProposalParameters
{
    public Guid? StoreId { get; init; }

    public required McpActionKind ActionKind { get; init; }

    public McpProposalMode Mode { get; init; } = McpProposalMode.DirectExecute;

    public required string Title { get; init; }

    public required string Summary { get; init; }

    public required string PayloadJson { get; init; }

    public required string PreviewJson { get; init; }

    public string TargetIdsJson { get; init; } = "[]";

    public int AffectedCount { get; init; }

    public required string SnapshotHash { get; init; }

    public string? ConfirmationPhrase { get; init; }

    public bool RequiresTypedConfirm { get; init; }

    public string RequiredPermissionsJson { get; init; } = "[]";

    public required string ReviewPath { get; init; }

    public required string CredentialKind { get; init; }

    public required string CredentialId { get; init; }

    public Guid? CreatedByUserKey { get; init; }

    public string? CreatedByUserName { get; init; }

    public required DateTime ExpiresAtUtc { get; init; }
}
