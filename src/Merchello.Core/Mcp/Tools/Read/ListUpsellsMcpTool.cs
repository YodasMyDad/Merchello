using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListUpsellsMcpTool(IUpsellService upsellService) : IMcpTool
{
    public string Name => "list_upsells";
    public string Description => "Lists configured upsell and cross-sell rules with status, display location, priority, and schedule.";
    public string RequiredScope => McpScopes.DiscountsRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Discounts.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"status":{"type":"string","enum":["Draft","Active","Scheduled","Expired","Disabled"]},"search":{"type":"string"},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":50,"default":25}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "heading", "message"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        UpsellStatus? status = null;
        var statusStr = McpToolJsonHelper.GetOptionalString(arguments, "status");
        if (!string.IsNullOrWhiteSpace(statusStr) && Enum.TryParse<UpsellStatus>(statusStr, true, out var parsed))
        {
            status = parsed;
        }

        var page = await upsellService.QueryAsync(new UpsellQueryParameters
        {
            Status = status,
            SearchTerm = McpToolJsonHelper.GetOptionalString(arguments, "search"),
            Page = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000),
            PageSize = McpToolJsonHelper.GetInt(arguments, "pageSize", 25, 1, 50)
        }, ct);

        return McpToolResult.Ok(new
        {
            page = page.PageIndex,
            totalItems = page.TotalItems,
            items = page.Items.Select(u => new
            {
                u.Id,
                u.Name,
                u.Heading,
                u.Message,
                status = u.Status.ToString(),
                displayLocation = u.DisplayLocation.ToString(),
                u.Priority,
                u.MaxProducts,
                u.AutoAddToBasket,
                u.StartsAt,
                u.EndsAt
            }).ToList()
        });
    }
}
