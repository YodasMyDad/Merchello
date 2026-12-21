using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Models;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Factories;
using Merchello.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Web;

namespace Merchello.Routing;

/// <summary>
/// Content finder that intercepts product URLs and creates virtual IPublishedContent for Merchello products.
/// Registered after Umbraco's default ContentFinderByUrl so Umbraco content is checked first.
/// Supports both root-level URLs ("/black-belt-ryujin"), store-prefixed URLs ("/uk/black-belt-ryujin"),
/// and multi-segment URLs ("/products/black-belt-ryujin") as well as "{rootUrl}/{variantUrl}" paths.
/// </summary>
public class ProductContentFinder(
    IServiceScopeFactory scopeFactory,
    ILogger<ProductContentFinder> logger,
    IHttpContextAccessor? httpContextAccessor = null,
    IUmbracoContextAccessor? umbracoContextAccessor = null) : IContentFinder
{
    /// <summary>
    /// Attempts to find content for the request by matching product URLs.
    /// </summary>
    public async Task<bool> TryFindContent(IPublishedRequestBuilder request)
    {
        var rawPath = request.AbsolutePathDecoded.Trim('/');
        if (string.IsNullOrEmpty(rawPath)) return false;

        // Create scope to access scoped services (IProductService and MerchelloPublishedElementFactory use DbContext)
        using var scope = scopeFactory.CreateScope();
        var productService = scope.ServiceProvider.GetRequiredService<IProductService>();
        var elementFactory = scope.ServiceProvider.GetRequiredService<MerchelloPublishedElementFactory>();
        var localizationService = scope.ServiceProvider.GetService<ICatalogLocalizationService>();
        var storeContext = scope.ServiceProvider.GetService<IStoreContext>();
        var multiStoreService = scope.ServiceProvider.GetService<IMerchelloMultiStoreService>();

        // Resolve active store & optional path prefix (e.g. "/uk") during UseRouting before MerchelloStoreContextMiddleware runs
        var (resolvedStore, _, storePathPrefix) = await StoreRoutingHelper.ResolveForContentFinderAsync(
            request,
            httpContextAccessor?.HttpContext,
            umbracoContextAccessor,
            multiStoreService,
            storeContext);

        var path = StoreRoutingHelper.StripPathPrefix(rawPath, storePathPrefix);
        if (string.IsNullOrEmpty(path)) return false;

        var requestedCulture = !string.IsNullOrWhiteSpace(request.Culture)
            ? request.Culture
            : request.Domain?.Culture;

        // Check full path first (handles both "black-belt-ryujin" and "products/black-belt-ryujin"),
        // then split on the last slash to match "{rootUrl}/{variantUrl}".
        ProductRoot? productRoot;
        string? variantUrl = null;
        try
        {
            productRoot = await productService.GetByRootUrlAsync(path);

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

            // P4.3: Fallback to localized URL lookup (including optional leading culture segment e.g. "da/produkter/blaa-jakke")
            if (productRoot is null && localizationService is not null)
            {
                variantUrl = null;
                var candidatePath = path;
                var resolvedCulture = requestedCulture;

                var firstSlash = path.IndexOf('/');
                if (firstSlash > 0 && firstSlash < path.Length - 1)
                {
                    var firstSegment = path[..firstSlash];
                    var languagesOverview = await localizationService.GetConfiguredLanguagesAsync();
                    var matchedLang = languagesOverview.Languages.FirstOrDefault(l =>
                        string.Equals(l.IsoCode, firstSegment, StringComparison.OrdinalIgnoreCase));
                    if (matchedLang == null)
                    {
                        var neutralMatches = languagesOverview.Languages
                            .Where(l => string.Equals(l.IsoCode.Split('-')[0], firstSegment, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        if (neutralMatches.Count == 1)
                        {
                            matchedLang = neutralMatches[0];
                        }
                        else if (neutralMatches.Count > 1 && !string.IsNullOrWhiteSpace(requestedCulture))
                        {
                            matchedLang = neutralMatches.FirstOrDefault(l =>
                                string.Equals(l.IsoCode, requestedCulture, StringComparison.OrdinalIgnoreCase));
                        }
                    }

                    if (matchedLang != null)
                    {
                        resolvedCulture = matchedLang.IsoCode;
                        candidatePath = path[(firstSlash + 1)..];
                    }
                }

                var localizedRootId = await localizationService.ResolveProductRootIdByLocalizedUrlAsync(resolvedCulture, candidatePath);
                if (!localizedRootId.HasValue)
                {
                    var lastSlash = candidatePath.LastIndexOf('/');
                    if (lastSlash > 0 && lastSlash < candidatePath.Length - 1)
                    {
                        var locRootCandidate = candidatePath[..lastSlash];
                        variantUrl = candidatePath[(lastSlash + 1)..];
                        localizedRootId = await localizationService.ResolveProductRootIdByLocalizedUrlAsync(resolvedCulture, locRootCandidate);
                    }
                }

                if (localizedRootId.HasValue)
                {
                    productRoot = await productService.GetProductRoot(localizedRootId.Value);
                    if (productRoot != null)
                    {
                        requestedCulture = resolvedCulture;
                    }
                }
            }
        }
        catch (Exception ex) when (StartupStepGuard.IsMissingTableException(ex))
        {
            logger.LogDebug(ex, "Skipping product content lookup for '{Path}' because Merchello tables are not yet available.", path);
            return false;
        }

        var effectiveStoreId = resolvedStore?.Id ?? storeContext?.CurrentStoreId ?? Guid.Empty;

        if (productRoot is null)
        {
            logger.LogDebug("No ProductRoot found for URL path: {Path}", path);
            return false;
        }

        if (!productRoot.IsCurrentlyPublished())
        {
            logger.LogDebug("ProductRoot {ProductRootId} is not currently published (Status={Status})", productRoot.Id, productRoot.Status);
            return false;
        }

        // Enforce multi-store catalog restriction (if active store restricts catalog to assigned products)
        if (multiStoreService != null && effectiveStoreId != Guid.Empty)
        {
            var allowedProductIds = await multiStoreService.GetAllowedProductRootIdsAsync(effectiveStoreId);
            if (allowedProductIds != null && !allowedProductIds.Contains(productRoot.Id))
            {
                logger.LogDebug("ProductRoot {ProductRootId} is not assigned to active store {StoreId}", productRoot.Id, effectiveStoreId);
                return false;
            }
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

        ProductRootTranslationDto? translation = null;
        IReadOnlyList<ProductAlternateUrl> alternateUrls = [];
        if (localizationService is not null)
        {
            if (!string.IsNullOrWhiteSpace(requestedCulture))
            {
                translation = await localizationService.GetProductRootTranslationAsync(productRoot.Id, requestedCulture);
            }

            alternateUrls = await localizationService.GetAlternateUrlsForProductRootAsync(productRoot.Id, productRoot.RootUrl);
        }

        // Create the view model first (without the published product)
        // Then create the published product with the element
        var publishedProduct = new MerchelloPublishedProduct(
            productRoot,
            null!, // ViewModel will be set below
            element);

        // Create the view model with the published product for IContentModel.Content
        var viewModel = new MerchelloProductViewModel(
            publishedProduct,
            productRoot,
            selectedVariant,
            requestedCulture,
            translation,
            alternateUrls,
            storePathPrefix);

        // Update the published product's view model (need to create a new instance since ViewModel is init-only)
        publishedProduct = new MerchelloPublishedProduct(productRoot, viewModel, element);

        request.SetPublishedContent(publishedProduct);
        logger.LogDebug("Resolved product: {ProductName}, Variant: {VariantName}",
            productRoot.RootName, selectedVariant.Name ?? "default");

        return true;
    }
}
