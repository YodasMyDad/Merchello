using System.Text.Json;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Services.Parameters;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListProposalsMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "list_proposals";
    public string Description => "Lists staged AI action proposals in the current store (filtered by status/actionKind and the caller's authorized domains) with Backoffice review URLs so AI assistants can track human approval.";
    public string RequiredScope => McpScopes.McpRead;
    public IReadOnlyList<string> RequiredPermissions => [];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"status":{"type":"string","enum":["Pending","Executing","Executed","Cancelled","Expired","Failed"]},"actionKind":{"type":"string"},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":50,"default":20}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["title", "summary", "createdByUserName", "confirmedByUserName"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        McpProposalStatus? status = null;
        var statusRaw = McpToolJsonHelper.GetOptionalString(arguments, "status");
        if (!string.IsNullOrWhiteSpace(statusRaw))
        {
            if (!Enum.TryParse<McpProposalStatus>(statusRaw, ignoreCase: true, out var parsedStatus))
            {
                return McpToolResult.Error("invalid_params", $"Unknown proposal status '{statusRaw}'.");
            }
            status = parsedStatus;
        }

        McpActionKind? actionKind = null;
        var kindRaw = McpToolJsonHelper.GetOptionalString(arguments, "actionKind");
        if (!string.IsNullOrWhiteSpace(kindRaw))
        {
            if (!Enum.TryParse<McpActionKind>(kindRaw, ignoreCase: true, out var parsedKind))
            {
                return McpToolResult.Error("invalid_params", $"Unknown actionKind '{kindRaw}'.");
            }
            actionKind = parsedKind;
        }

        var page = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000);
        var pageSize = McpToolJsonHelper.GetInt(arguments, "pageSize", 20, 1, 50);

        var result = await proposalService.QueryProposalsAsync(new McpProposalQueryParameters
        {
            Status = status,
            ActionKind = actionKind,
            AuthorizedContext = context.Auth,
            Page = page,
            PageSize = pageSize
        }, ct);

        var cleanBase = context.BaseUrl.TrimEnd('/');
        var visibleItems = new List<object>();

        foreach (var item in result.Items)
        {
            if (!McpProposalAccessHelper.CanReadProposal(item.RequiredPermissions, context.Auth))
            {
                continue;
            }

            var reviewUrl = string.IsNullOrWhiteSpace(item.ReviewPath)
                ? cleanBase
                : $"{cleanBase}/{item.ReviewPath.TrimStart('/')}";

            visibleItems.Add(new
            {
                item.Id,
                item.ActionKind,
                item.Mode,
                item.Status,
                item.StatusLabel,
                item.Title,
                item.Summary,
                item.AffectedCount,
                item.RequiresTypedConfirm,
                item.ConfirmationPhrase,
                item.IsExpired,
                item.ExpiresAtUtc,
                item.DateCreatedUtc,
                item.ExecutedAtUtc,
                item.ReviewPath,
                reviewUrl
            });
        }

        var totalItems = visibleItems.Count == result.Items.Count
            ? result.TotalItems
            : visibleItems.Count;
        var totalPages = visibleItems.Count == result.Items.Count
            ? result.TotalPages
            : (totalItems == 0 ? 0 : (int)Math.Ceiling(totalItems / (double)result.PageSize));

        return McpToolResult.Ok(new
        {
            page = result.Page,
            pageSize = result.PageSize,
            totalItems,
            totalPages,
            items = visibleItems
        });
    }
}
