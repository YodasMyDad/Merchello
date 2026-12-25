using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListMarketsMcpTool(IMarketService marketService) : IMcpTool
{
    public string Name => "list_markets";
    public string Description => "Lists regional sales markets, their country codes, presentment currency, default culture, gross-tax overrides, percentage adjustments, and FX rounding rules.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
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
        var markets = await marketService.GetMarketsAsync(includeInactive, ct);

        return McpToolResult.Ok(new
        {
            count = markets.Count,
            markets = markets.Select(m => new
            {
                m.Id,
                m.Name,
                m.Alias,
                m.CurrencyCode,
                m.DefaultCulture,
                m.PricesIncludeTax,
                m.ShippingPricesIncludeTax,
                m.PercentageAdjustment,
                roundingRule = m.RoundingRule.ToString(),
                m.IsDefault,
                m.IsActive,
                m.SortOrder,
                countryCodes = (m.Countries ?? []).Select(c => c.CountryCode).OrderBy(c => c).ToList()
            }).ToList()
        });
    }
}
