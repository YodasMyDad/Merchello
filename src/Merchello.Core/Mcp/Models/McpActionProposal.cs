using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Mcp.Models;

/// <summary>
/// Staged write proposal awaiting explicit human confirmation in Umbraco Backoffice.
/// Enforces optimistic concurrency (<see cref="SnapshotHash"/>), expiry, atomic CAS execution,
/// and typed confirmation for high-impact mutations.
/// </summary>
public class McpActionProposal
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid? StoreId { get; set; }

    public McpActionKind ActionKind { get; set; }

    public McpProposalMode Mode { get; set; } = McpProposalMode.DirectExecute;

    public McpProposalStatus Status { get; set; } = McpProposalStatus.Pending;

    public string Title { get; set; } = string.Empty;

    public string Summary { get; set; } = string.Empty;

    public string? PayloadJson { get; set; }

    public string? PreviewJson { get; set; }

    public string TargetIdsJson { get; set; } = "[]";

    public int AffectedCount { get; set; }

    public string SnapshotHash { get; set; } = string.Empty;

    public string? ConfirmationPhrase { get; set; }

    public bool RequiresTypedConfirm { get; set; }

    public string RequiredPermissionsJson { get; set; } = "[]";

    public string ReviewPath { get; set; } = string.Empty;

    public string CredentialKind { get; set; } = string.Empty;

    public string CredentialId { get; set; } = string.Empty;

    public Guid? CreatedByUserKey { get; set; }

    public string? CreatedByUserName { get; set; }

    public Guid? ConfirmedByUserKey { get; set; }

    public string? ConfirmedByUserName { get; set; }

    public DateTime? ConfirmedAtUtc { get; set; }

    public DateTime? ExecutedAtUtc { get; set; }

    public string? ResultJson { get; set; }

    public string? ErrorCode { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;
}
