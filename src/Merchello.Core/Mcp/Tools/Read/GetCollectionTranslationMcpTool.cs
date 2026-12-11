using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetCollectionTranslationMcpTool(ICatalogLocalizationService localizationService) : IMcpTool
{
    public string Name => "get_collection_translation";
    public string Description => "Gets the localized name for a product collection in a specific Umbraco culture.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["collectionId","culture"],"properties":{"collectionId":{"type":"string","format":"uuid"},"culture":{"type":"string","description":"BCP-47 culture code (e.g. 'fr-FR', 'de-DE')."}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "description"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var collectionId = McpToolJsonHelper.GetOptionalGuid(arguments, "collectionId");
        var culture = McpToolJsonHelper.GetOptionalString(arguments, "culture");
        if (!collectionId.HasValue || string.IsNullOrWhiteSpace(culture))
        {
            return McpToolResult.Error("invalid_params", "Both collectionId UUID and culture are required.");
        }

        var translation = await localizationService.GetCollectionTranslationAsync(collectionId.Value, culture, ct);
        return McpToolResult.Ok(new
        {
            collectionId = collectionId.Value,
            culture,
            hasTranslation = translation != null,
            translation
        });
    }
}
