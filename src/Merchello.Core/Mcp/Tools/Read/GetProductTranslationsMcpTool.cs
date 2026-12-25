using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetProductTranslationsMcpTool(
    ICatalogLocalizationService localizationService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpTool
{
    public string Name => "get_product_translations";
    public string Description => "Gets translated cultures for a product root and optionally fetches the localized name, URL slug, SEO metadata, description, and option/value labels for a specific culture.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["productRootId"],"properties":{"productRootId":{"type":"string","format":"uuid"},"culture":{"type":"string","description":"Optional BCP-47 culture code (e.g. 'fr-FR', 'de-DE') to fetch full translated fields."}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["rootName", "rootUrl", "pageTitle", "metaDescription", "description", "name", "optionName", "valueName"],
        StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var productRootId = McpToolJsonHelper.GetOptionalGuid(arguments, "productRootId");
        if (!productRootId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid productRootId UUID is required.");
        }

        var allowedRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        if (allowedRootIds != null && !allowedRootIds.Contains(productRootId.Value))
        {
            return McpToolResult.Error("not_found", $"Product root '{productRootId}' was not found.");
        }

        var culture = McpToolJsonHelper.GetOptionalString(arguments, "culture");
        var translatedCultures = await localizationService.GetTranslatedCulturesForProductRootAsync(productRootId.Value, ct);

        if (string.IsNullOrWhiteSpace(culture))
        {
            return McpToolResult.Ok(new
            {
                productRootId = productRootId.Value,
                translatedCultures
            });
        }

        var translation = await localizationService.GetProductRootTranslationAsync(productRootId.Value, culture, ct);
        return McpToolResult.Ok(new
        {
            productRootId = productRootId.Value,
            culture,
            translatedCultures,
            hasTranslation = translation != null,
            translation
        });
    }
}
