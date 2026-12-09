using Merchello.Core.Mcp.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Mcp.Factories;

public class McpActionProposalFactory
{
    public McpActionProposal Create(CreateMcpActionProposalParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var now = DateTime.UtcNow;

        return new McpActionProposal
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = parameters.StoreId,
            ActionKind = parameters.ActionKind,
            Mode = parameters.Mode,
            Status = McpProposalStatus.Pending,
            Title = parameters.Title,
            Summary = parameters.Summary,
            PayloadJson = parameters.PayloadJson,
            PreviewJson = parameters.PreviewJson,
            TargetIdsJson = parameters.TargetIdsJson,
            AffectedCount = Math.Max(0, parameters.AffectedCount),
            SnapshotHash = parameters.SnapshotHash,
            ConfirmationPhrase = parameters.ConfirmationPhrase,
            RequiresTypedConfirm = parameters.RequiresTypedConfirm,
            RequiredPermissionsJson = parameters.RequiredPermissionsJson,
            ReviewPath = parameters.ReviewPath,
            CredentialKind = parameters.CredentialKind,
            CredentialId = parameters.CredentialId,
            CreatedByUserKey = parameters.CreatedByUserKey,
            CreatedByUserName = parameters.CreatedByUserName,
            ExpiresAtUtc = DateTime.SpecifyKind(parameters.ExpiresAtUtc, DateTimeKind.Utc),
            DateCreatedUtc = now,
            DateUpdatedUtc = now
        };
    }
}
