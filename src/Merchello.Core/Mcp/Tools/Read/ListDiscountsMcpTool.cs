using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListDiscountsMcpTool(IDiscountService discountService) : IMcpTool
{
    public string Name => "list_discounts";
    public string Description => "Lists configured discounts (code-based and automatic) with status, value, schedule, and usage counts.";
    public string RequiredScope => McpScopes.DiscountsRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Discounts.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"status":{"type":"string","enum":["Draft","Active","Scheduled","Expired","Disabled"]},"search":{"type":"string"},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":50,"default":25}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "description", "code"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        DiscountStatus? status = null;
        var statusStr = McpToolJsonHelper.GetOptionalString(arguments, "status");
        if (!string.IsNullOrWhiteSpace(statusStr) && Enum.TryParse<DiscountStatus>(statusStr, true, out var parsed))
        {
            status = parsed;
        }

        var page = await discountService.QueryAsync(new DiscountQueryParameters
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
            items = page.Items.Select(d => new
            {
                d.Id,
                d.Name,
                d.Description,
                d.Code,
                status = d.Status.ToString(),
                category = d.Category.ToString(),
                method = d.Method.ToString(),
                valueType = d.ValueType.ToString(),
                d.Value,
                d.StartsAt,
                d.EndsAt,
                d.TotalUsageLimit,
                d.CanCombineWithProductDiscounts,
                d.CanCombineWithOrderDiscounts,
                d.CanCombineWithShippingDiscounts
            }).ToList()
        });
    }
}
