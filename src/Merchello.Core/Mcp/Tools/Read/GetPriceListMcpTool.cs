using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetPriceListMcpTool(IPriceListService priceListService) : IMcpTool
{
    public string Name => "get_price_list";
    public string Description => "Gets full details of a price list including its assignments and fixed variant price entries (prices, compare-at prices, quantity tiers).";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["priceListId"],"properties":{"priceListId":{"type":"string","format":"uuid"},"maxEntries":{"type":"integer","minimum":1,"maximum":250,"default":100}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "alias", "memberGroupName"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var priceListId = McpToolJsonHelper.GetOptionalGuid(arguments, "priceListId");
        if (!priceListId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid priceListId UUID is required.");
        }

        var maxEntries = McpToolJsonHelper.GetInt(arguments, "maxEntries", 100, 1, 250);
        var pl = await priceListService.GetPriceListByIdAsync(priceListId.Value, ct);
        if (pl == null)
        {
            return McpToolResult.Error("not_found", $"Price list '{priceListId}' was not found.");
        }

        var entries = (pl.Entries ?? []).OrderBy(e => e.ProductId).ThenBy(e => e.MinQuantity).ToList();
        return McpToolResult.Ok(new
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
            totalEntries = entries.Count,
            truncated = entries.Count > maxEntries,
            assignments = (pl.Assignments ?? []).Select(a => new
            {
                a.Id,
                assignmentType = a.AssignmentType.ToString(),
                a.MarketId,
                a.CustomerSegmentId,
                a.MemberGroupKey,
                a.MemberGroupName
            }).ToList(),
            entries = entries.Take(maxEntries).Select(e => new
            {
                e.Id,
                e.ProductId,
                e.CurrencyCode,
                e.Price,
                e.CompareAtPrice,
                e.MinQuantity,
                e.PricesIncludeTax
            }).ToList()
        });
    }
}
