using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetCountriesAndCurrenciesMcpTool(
    ILocalityCatalog localityCatalog,
    ICurrencyService currencyService) : IMcpTool
{
    public string Name => "get_countries_and_currencies";
    public string Description => "Returns ISO countries, optional subdivisions for a countryCode, and supported ISO 4217 currencies.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"countryCode":{"type":"string","description":"Optional 2-letter ISO country code to also fetch subdivisions/regions."},"search":{"type":"string","description":"Optional filter string for countries/currencies."}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var countryCode = McpToolJsonHelper.GetOptionalString(arguments, "countryCode")?.ToUpperInvariant();
        var search = McpToolJsonHelper.GetOptionalString(arguments, "search");

        var countries = await localityCatalog.GetCountriesAsync(ct);
        var currencies = currencyService.GetSupportedCurrencies();

        var filteredCountries = string.IsNullOrWhiteSpace(search)
            ? countries
            : countries.Where(c =>
                c.Code.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                c.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();

        var filteredCurrencies = string.IsNullOrWhiteSpace(search)
            ? currencies
            : currencies.Where(c =>
                c.Code.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                c.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();

        object? regions = null;
        if (!string.IsNullOrWhiteSpace(countryCode))
        {
            regions = await localityCatalog.GetRegionsAsync(countryCode, ct);
        }

        return McpToolResult.Ok(new
        {
            countries = filteredCountries,
            currencies = filteredCurrencies,
            regions
        });
    }
}
