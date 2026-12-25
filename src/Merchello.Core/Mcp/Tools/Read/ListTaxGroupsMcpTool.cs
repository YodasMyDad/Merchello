using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListTaxGroupsMcpTool(
    ITaxService taxService,
    ITaxProviderManager taxProviderManager,
    IMerchelloStoreSettingsService storeSettingsService) : IMcpTool
{
    public string Name => "list_tax_groups";
    public string Description => "Lists tax groups with regional tax rates and the active tax provider's shipping tax configuration for a target country/region.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"countryCode":{"type":"string","description":"Optional 2-letter ISO country code for shipping tax lookup."},"regionCode":{"type":"string","description":"Optional state/province code for shipping tax lookup."}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var countryCode = (McpToolJsonHelper.GetOptionalString(arguments, "countryCode")
            ?? runtime.Merchello.DefaultShippingCountry
            ?? Constants.FallbackCountryCode).ToUpperInvariant();
        var regionCode = McpToolJsonHelper.GetOptionalString(arguments, "regionCode")?.ToUpperInvariant();

        var groups = await taxService.GetTaxGroups(ct);
        var activeProvider = await taxProviderManager.GetActiveProviderAsync(ct);
        var shippingTaxConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(countryCode, regionCode, ct);

        var items = new List<object>(groups.Count);
        foreach (var group in groups)
        {
            var rates = await taxService.GetRatesForTaxGroup(group.Id, ct);
            items.Add(new
            {
                group.Id,
                group.Name,
                group.TaxPercentage,
                rates = rates.Select(r => new
                {
                    r.Id,
                    r.CountryCode,
                    r.RegionCode,
                    r.TaxPercentage
                }).ToList()
            });
        }

        return McpToolResult.Ok(new
        {
            activeTaxProvider = activeProvider?.Metadata.Alias ?? "manual",
            shippingTaxLookupLocation = new { countryCode, regionCode },
            shippingTaxConfiguration = new
            {
                mode = shippingTaxConfig.Mode.ToString(),
                rate = shippingTaxConfig.Rate
            },
            taxGroups = items
        });
    }
}
