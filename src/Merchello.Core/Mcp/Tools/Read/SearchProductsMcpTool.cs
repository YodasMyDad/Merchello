using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;

namespace Merchello.Core.Mcp.Tools.Read;

public class SearchProductsMcpTool(IProductService productService) : IMcpTool
{
    public string Name => "search_products";
    public string Description => "Searches products with optional search query, product type, collection, availability, stock status, price range, and pagination (max 25/page).";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"search":{"type":"string"},"productTypeId":{"type":"string","format":"uuid"},"collectionId":{"type":"string","format":"uuid"},"stockStatus":{"type":"string","enum":["all","in-stock","low-stock","out-of-stock"]},"minPrice":{"type":"number"},"maxPrice":{"type":"number"},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":25,"default":20}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["rootName", "name", "sku", "productTypeName", "collectionNames"],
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

        var stockStatus = McpToolJsonHelper.GetOptionalString(arguments, "stockStatus")?.ToLowerInvariant() switch
        {
            "in-stock" => ProductStockStatusFilter.InStock,
            "low-stock" => ProductStockStatusFilter.LowStock,
            "out-of-stock" => ProductStockStatusFilter.OutOfStock,
            _ => ProductStockStatusFilter.All
        };

        var collectionId = McpToolJsonHelper.GetOptionalGuid(arguments, "collectionId");
        var query = new ProductQueryParameters
        {
            Search = McpToolJsonHelper.GetOptionalString(arguments, "search"),
            ProductTypeKey = McpToolJsonHelper.GetOptionalGuid(arguments, "productTypeId"),
            CollectionIds = collectionId.HasValue ? [collectionId.Value] : null,
            StockStatusFilter = stockStatus,
            MinPrice = McpToolJsonHelper.GetOptionalDecimal(arguments, "minPrice"),
            MaxPrice = McpToolJsonHelper.GetOptionalDecimal(arguments, "maxPrice"),
            CurrentPage = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000),
            AmountPerPage = McpToolJsonHelper.GetInt(arguments, "pageSize", 20, 1, 25)
        };

        var page = await productService.QueryProductsSummary(query, ct);
        return McpToolResult.Ok(new
        {
            page = page.PageIndex,
            totalPages = page.TotalPages,
            totalItems = page.TotalItems,
            items = page.Items
        });
    }
}
