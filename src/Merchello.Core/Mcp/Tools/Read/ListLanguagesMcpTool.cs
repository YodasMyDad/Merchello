using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListLanguagesMcpTool(ICatalogLocalizationService localizationService) : IMcpTool
{
    public string Name => "list_languages";
    public string Description => "Lists Umbraco languages/cultures configured for Merchello catalog, collection, shipping, and email translations.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "cultureName"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var overview = await localizationService.GetConfiguredLanguagesAsync(ct);
        return McpToolResult.Ok(overview);
    }
}
