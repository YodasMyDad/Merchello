using System.Text.Json;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetProposalMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "get_proposal";
    public string Description => "Gets the current status, diff preview, Backoffice review URL, and execution outcome of a staged AI action proposal by UUID.";
    public string RequiredScope => McpScopes.McpRead;
    public IReadOnlyList<string> RequiredPermissions => [];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["proposalId"],"properties":{"proposalId":{"type":"string","format":"uuid"}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["title", "summary", "oldValue", "newValue", "createdByUserName", "confirmedByUserName", "resultJson", "warnings", "skipped"],
        StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var proposalId = McpToolJsonHelper.GetOptionalGuid(arguments, "proposalId");
        if (!proposalId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid proposalId UUID is required.");
        }

        var proposal = await proposalService.GetProposalAsync(proposalId.Value, ct);
        if (proposal == null)
        {
            return McpToolResult.Error("not_found", $"Proposal '{proposalId}' was not found.");
        }

        if (!McpProposalAccessHelper.CanReadProposal(proposal.RequiredPermissions, context.Auth))
        {
            return McpToolResult.Error("forbidden", "Insufficient scopes or permissions to inspect this proposal.");
        }

        var cleanBase = context.BaseUrl.TrimEnd('/');
        var reviewUrl = string.IsNullOrWhiteSpace(proposal.ReviewPath)
            ? cleanBase
            : $"{cleanBase}/{proposal.ReviewPath.TrimStart('/')}";

        return McpToolResult.Ok(new
        {
            proposal.Id,
            proposal.ActionKind,
            proposal.Mode,
            proposal.Status,
            proposal.StatusLabel,
            proposal.Title,
            proposal.Summary,
            proposal.AffectedCount,
            proposal.RequiresTypedConfirm,
            proposal.ConfirmationPhrase,
            proposal.IsExpired,
            proposal.ExpiresAtUtc,
            proposal.DateCreatedUtc,
            proposal.ConfirmedAtUtc,
            proposal.ConfirmedByUserName,
            proposal.ExecutedAtUtc,
            proposal.ErrorCode,
            proposal.ReviewPath,
            reviewUrl,
            proposal.Preview,
            resultJson = proposal.ResultJson
        });
    }
}
