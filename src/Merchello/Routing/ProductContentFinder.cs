using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Factories;
using Merchello.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Routing;

namespace Merchello.Routing;

/// <summary>
/// Content finder that intercepts product URLs and creates virtual IPublishedContent for Merchello products.
/// Registered after Umbraco's default ContentFinderByUrl so Umbraco content is checked first.
/// Supports both root-level URLs ("/black-belt-ryujin") and multi-segment URLs ("/products/black-belt-ryujin")
/// as well as "{rootUrl}/{variantUrl}" paths.
/// </summary>
public class ProductContentFinder(
    IServiceScopeFactory scopeFactory,
    ILogger<ProductContentFinder> logger) : IContentFinder
{
    /// <summary>
    /// Attempts to find content for the request by matching product URLs.
    /// </summary>
    public async Task<bool> TryFindContent(IPublishedRequestBuilder request)
    {
        var path = request.AbsolutePathDecoded.Trim('/');
        if (string.IsNullOrEmpty(path)) return false;

        // Create scope to access scoped services (IProductService and MerchelloPublishedElementFactory use DbContext)
        using var scope = scopeFactory.CreateScope();
        var productService = scope.ServiceProvider.GetRequiredService<IProductService>();
        var elementFactory = scope.ServiceProvider.GetRequiredService<MerchelloPublishedElementFactory>();

        // Check full path first (handles both "black-belt-ryujin" and "products/black-belt-ryujin"),
        // then split on the last slash to match "{rootUrl}/{variantUrl}".
        var productRoot = await productService.GetByRootUrlAsync(path);
        string? variantUrl = null;

        if (productRoot is null)
        {
            var lastSlashIndex = path.LastIndexOf('/');
            if (lastSlashIndex > 0 && lastSlashIndex < path.Length - 1)
            {
                var rootCandidate = path[..lastSlashIndex];
                variantUrl = path[(lastSlashIndex + 1)..];
                productRoot = await productService.GetByRootUrlAsync(rootCandidate);
            }
        }

        if (productRoot is null)
        {
            logger.LogDebug("No ProductRoot found for URL path: {Path}", path);
            return false;
        }

        // Resolve variant
        Product? selectedVariant = null;
        if (!string.IsNullOrEmpty(variantUrl))
        {
            selectedVariant = productRoot.Products
                .FirstOrDefault(p => string.Equals(p.Url, variantUrl, StringComparison.OrdinalIgnoreCase));

            if (selectedVariant is null)
            {
                logger.LogDebug("Variant not found: {VariantUrl} for product {ProductRoot}", variantUrl, productRoot.RootName);
                return false;
            }
        }
        else
        {
            selectedVariant = productRoot.Products.FirstOrDefault(p => p.Default)
                             ?? productRoot.Products.FirstOrDefault();
        }

        if (selectedVariant is null)
        {
            logger.LogDebug("No variants found for ProductRoot: {ProductRoot}", productRoot.RootName);
            return false;
        }

        // Create element from stored data if configured (optional feature)
        IPublishedElement? element = null;
        var elementTypeAlias = productRoot.ElementTypeAlias;

        if (!string.IsNullOrEmpty(elementTypeAlias))
        {
            try
            {
                var propertyValues = productService.DeserializeElementProperties(
                    productRoot.ElementPropertyData);

                if (propertyValues.Count > 0)
                {
                    element = elementFactory.CreateElement(
                        elementTypeAlias,
                        productRoot.Id,
                        propertyValues);

                    if (element is null)
                    {
                        logger.LogWarning(
                            "Failed to create element for product {ProductId} with type {ElementType}",
                            productRoot.Id, elementTypeAlias);
                    }
                }
            }
            catch (Exception ex)
            {
                // Element properties are optional - log and continue without them
                logger.LogWarning(ex,
                    "Error creating element for product {ProductId} with type {ElementType}. Continuing without element properties.",
                    productRoot.Id, elementTypeAlias);
            }
        }

        // Create the view model first (without the published product)
        // Then create the published product with the element
        var publishedProduct = new MerchelloPublishedProduct(
            productRoot,
            null!, // ViewModel will be set below
            element);

        // Create the view model with the published product for IContentModel.Content
        var viewModel = new MerchelloProductViewModel(publishedProduct, productRoot, selectedVariant);

        // Update the published product's view model (need to create a new instance since ViewModel is init-only)
        publishedProduct = new MerchelloPublishedProduct(productRoot, viewModel, element);

        request.SetPublishedContent(publishedProduct);
        logger.LogDebug("Resolved product: {ProductName}, Variant: {VariantName}",
            productRoot.RootName, selectedVariant.Name ?? "default");

        return true;
    }
}
