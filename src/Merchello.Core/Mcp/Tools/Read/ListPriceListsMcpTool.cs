using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListPriceListsMcpTool(IPriceListService priceListService) : IMcpTool
{
    public string Name => "list_price_lists";
    public string Description => "Lists fixed multi-currency and customer-segment price lists with priorities, active windows, assignments, and entry counts.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"includeInactive":{"type":"boolean","default":true}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "alias"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var includeInactive = McpToolJsonHelper.GetOptionalBool(arguments, "includeInactive") ?? true;
        var lists = await priceListService.GetPriceListsAsync(includeInactive, ct);

        return McpToolResult.Ok(new
        {
            count = lists.Count,
            priceLists = lists.Select(pl => new
            {
                pl.Id,
                pl.Name,
                pl.Alias,
                pl.CurrencyCode,
                pl.PricesIncludeTax,
                pl.Priority,
                pl.IsActive,
                pl.StartsAtUtc,
                pl.EndsAtUtc,
                entryCount = pl.Entries?.Count ?? 0,
                assignments = (pl.Assignments ?? []).Select(a => new
                {
                    a.Id,
                    assignmentType = a.AssignmentType.ToString(),
                    a.MarketId,
                    a.CustomerSegmentId,
                    a.MemberGroupKey,
                    a.MemberGroupName
                }).ToList()
            }).ToList()
        });
    }
}
