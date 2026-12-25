using System.Text.Json;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;

namespace Merchello.Core.Mcp.Tools.Stage;

public static class McpStageToolHelper
{
    /// <summary>
    /// Parts of a staged result that can hold text from the store or from earlier arguments.
    /// </summary>
    public static readonly IReadOnlySet<string> UntrustedOutputKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "title", "summary", "entity", "field", "oldValue", "newValue", "note", "detail", "warnings", "skipped", "displayName"
    };

    public static async Task<McpToolResult> StageAsync(
        IMcpProposalService proposalService,
        McpActionKind actionKind,
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var stageContext = new McpProposalStageContext
        {
            CredentialKind = context.Auth.CredentialKind,
            CredentialId = context.Auth.CredentialId,
            UserKey = context.Auth.UserKey,
            UserName = context.Auth.UserName,
            BaseUrl = context.BaseUrl
        };

        var result = await proposalService.StageAsync(actionKind, stageContext, arguments, ct);
        if (!result.Success || result.ResultObject == null)
        {
            var errorMessage = result.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Unable to stage proposal.";
            return McpToolResult.Error("stage_rejected", errorMessage);
        }

        return FormatStagedResult(result.ResultObject, context.BaseUrl);
    }

    public static McpToolResult FormatStagedResult(McpProposalDetailDto proposal, string baseUrl)
    {
        var cleanBase = (baseUrl ?? string.Empty).TrimEnd('/');
        var reviewUrl = string.IsNullOrWhiteSpace(cleanBase)
            ? proposal.ReviewPath
            : $"{cleanBase}{proposal.ReviewPath}";

        var nextStep = proposal.Mode.Equals(McpProposalMode.ProviderSecretHandoff.ToString(), StringComparison.OrdinalIgnoreCase)
            ? $"Open {reviewUrl} in Umbraco Backoffice to enter secret credentials directly and save the provider configuration."
            : proposal.RequiresTypedConfirm && !string.IsNullOrWhiteSpace(proposal.ConfirmationPhrase)
                ? $"Open {reviewUrl} in Umbraco Backoffice, review the preview diff, type '{proposal.ConfirmationPhrase}', and click Apply Changes."
                : $"Open {reviewUrl} in Umbraco Backoffice, review the preview diff, and click Apply Changes.";

        return McpToolResult.Ok(new
        {
            proposalId = proposal.Id,
            actionKind = proposal.ActionKind,
            mode = proposal.Mode,
            status = proposal.Status,
            title = proposal.Title,
            summary = proposal.Summary,
            affectedCount = proposal.AffectedCount,
            requiresTypedConfirm = proposal.RequiresTypedConfirm,
            confirmationPhrase = proposal.ConfirmationPhrase,
            expiresAtUtc = proposal.ExpiresAtUtc,
            reviewPath = proposal.ReviewPath,
            reviewUrl,
            preview = proposal.Preview,
            nextStep
        });
    }
}
