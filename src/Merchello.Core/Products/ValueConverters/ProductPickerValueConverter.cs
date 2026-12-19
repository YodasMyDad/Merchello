using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.PropertyEditors.DeliveryApi;

namespace Merchello.Core.Products.ValueConverters;

/// <summary>
/// Property value converter for the Merchello Product Picker property editor.
/// Converts stored comma-separated variant GUIDs to Product objects (and cycle-free,
/// public-safe <see cref="DeliveryApiProductDto"/> instances for the Umbraco Content Delivery API).
/// </summary>
/// <remarks>
/// Always returns IEnumerable&lt;Product&gt; for consistency.
/// For single-select usage (maxItems=1), use .FirstOrDefault() in templates.
/// Value converters are singletons, so we use IServiceScopeFactory to resolve scoped services.
/// Uses sync-over-async (Task.Run + GetAwaiter().GetResult()) because Umbraco's IPropertyValueConverter
/// interface is synchronous. This is a known Umbraco platform limitation that cannot be resolved
/// without upstream API changes.
/// </remarks>
public class ProductPickerValueConverter(IServiceScopeFactory serviceScopeFactory)
    : PropertyValueConverterBase, IDeliveryApiPropertyValueConverter
{
    private const string EditorUiAlias = "Merchello.PropertyEditorUi.ProductPicker";

    public override bool IsConverter(IPublishedPropertyType propertyType)
        => EditorUiAlias.Equals(propertyType.EditorUiAlias, StringComparison.OrdinalIgnoreCase);

    public override Type GetPropertyValueType(IPublishedPropertyType propertyType)
        => typeof(IEnumerable<Product>);

    public override PropertyCacheLevel GetPropertyCacheLevel(IPublishedPropertyType propertyType)
        => PropertyCacheLevel.None;

    public PropertyCacheLevel GetDeliveryApiPropertyCacheLevel(IPublishedPropertyType propertyType)
        => PropertyCacheLevel.None;

    public PropertyCacheLevel GetDeliveryApiPropertyCacheLevelForExpansion(IPublishedPropertyType propertyType)
        => PropertyCacheLevel.None;

    public Type GetDeliveryApiPropertyValueType(IPublishedPropertyType propertyType)
        => typeof(IEnumerable<DeliveryApiProductDto>);

    public override bool? IsValue(object? value, PropertyValueLevel level)
        => value is not null && !string.IsNullOrWhiteSpace(value.ToString());

    public override object? ConvertSourceToIntermediate(
        IPublishedElement owner,
        IPublishedPropertyType propertyType,
        object? source,
        bool preview)
        => source?.ToString();

    public override object? ConvertIntermediateToObject(
        IPublishedElement owner,
        IPublishedPropertyType propertyType,
        PropertyCacheLevel referenceCacheLevel,
        object? inter,
        bool preview)
    {
        var ids = ParseVariantIds(inter?.ToString());
        if (ids.Count == 0)
        {
            return Enumerable.Empty<Product>();
        }

        // Value converters are singletons, so create a scope to resolve scoped IProductService
        using var scope = serviceScopeFactory.CreateScope();
        return LoadOrderedVariants(scope.ServiceProvider, ids, preview);
    }

    public object? ConvertIntermediateToDeliveryApiObject(
        IPublishedElement owner,
        IPublishedPropertyType propertyType,
        PropertyCacheLevel referenceCacheLevel,
        object? inter,
        bool preview,
        bool expanding)
    {
        var ids = ParseVariantIds(inter?.ToString());
        if (ids.Count == 0)
        {
            return Enumerable.Empty<DeliveryApiProductDto>();
        }

        using var scope = serviceScopeFactory.CreateScope();
        var variants = LoadOrderedVariants(scope.ServiceProvider, ids, preview);
        var mediaUrlResolver = scope.ServiceProvider.GetService<IMediaUrlResolver>();

        return variants.Select(variant =>
        {
            var sale = variant.GetEffectiveSalePricing();
            return new DeliveryApiProductDto
            {
                Id = variant.Id,
                ProductRootId = variant.ProductRootId,
                Name = variant.Name,
                RootName = variant.ProductRoot?.RootName,
                Sku = variant.Sku,
                Price = sale.EffectivePrice,
                OnSale = sale.IsOnSale,
                PreviousPrice = sale.CompareAtPrice,
                AvailableForPurchase = variant.AvailableForPurchase,
                CanPurchase = variant.CanPurchase,
                Default = variant.Default,
                IsDigitalProduct = variant.ProductRoot?.IsDigitalProduct ?? false,
                Url = variant.Url,
                RootUrl = variant.ProductRoot?.RootUrl,
                Images = ResolveImages(variant, mediaUrlResolver)
            };
        }).ToList();
    }

    private static List<Product> LoadOrderedVariants(IServiceProvider serviceProvider, List<Guid> ids, bool preview)
    {
        var productService = serviceProvider.GetRequiredService<IProductService>();
        var storeContext = serviceProvider.GetService<IStoreContext>();
        var multiStoreService = serviceProvider.GetService<IMerchelloMultiStoreService>();

        // Capture ambient store context BEFORE ExecutionContext.SuppressFlow() clears AsyncLocal state
        var capturedStoreId = storeContext?.CurrentStoreId ?? Guid.Empty;
        var capturedStoreKey = storeContext?.CurrentStoreKey;
        var capturedIsDefault = storeContext?.IsDefaultStore ?? true;
        var capturedIsAllStores = storeContext?.IsAllStoresScope ?? false;

        // Fetch variants using batch method to avoid N+1 queries
        // Use Task.Run to avoid sync-over-async deadlocks in ASP.NET contexts
        List<Product> variants;
        HashSet<Guid>? allowedProductRootIds;
        using (System.Threading.ExecutionContext.SuppressFlow())
        {
            (variants, allowedProductRootIds) = Task.Run(async () =>
            {
                using var restoredScope = capturedIsAllStores
                    ? storeContext?.BeginAllStoresScope()
                    : (capturedStoreId != Guid.Empty
                        ? storeContext?.BeginScope(capturedStoreId, capturedStoreKey, capturedIsDefault)
                        : null);

                var loaded = await productService.GetVariantsByIds(ids);

                HashSet<Guid>? allowed = null;
                if (!preview && multiStoreService is not null && !capturedIsAllStores)
                {
                    var effectiveStoreId = capturedStoreId;
                    if (effectiveStoreId == Guid.Empty)
                    {
                        var defaultStore = await multiStoreService.GetDefaultStoreAsync();
                        effectiveStoreId = defaultStore?.Id ?? Guid.Empty;
                    }

                    if (effectiveStoreId != Guid.Empty)
                    {
                        allowed = await multiStoreService.GetAllowedProductRootIdsAsync(effectiveStoreId);
                    }
                }

                return (loaded, allowed);
            }).GetAwaiter().GetResult();
        }

        // Preserve the original order from the stored value while omitting unpublished/expired/cross-store variants when !preview
        List<Product> orderedVariants = new(ids.Count);
        foreach (var id in ids)
        {
            var variant = variants.Find(v => v.Id == id);
            if (variant == null)
            {
                continue;
            }

            if (!preview)
            {
                if (variant.ProductRoot is not null && !variant.ProductRoot.IsCurrentlyPublished())
                {
                    continue;
                }

                if (allowedProductRootIds is not null && !allowedProductRootIds.Contains(variant.ProductRootId))
                {
                    continue;
                }
            }

            orderedVariants.Add(variant);
        }

        return orderedVariants;
    }

    private static List<string> ResolveImages(Product variant, IMediaUrlResolver? mediaUrlResolver)
    {
        List<string> rawImages = [];
        if (variant.Images is { Count: > 0 })
        {
            rawImages.AddRange(variant.Images);
        }

        if (!variant.ExcludeRootProductImages && variant.ProductRoot?.RootImages is { Count: > 0 } rootImages)
        {
            foreach (var rootImage in rootImages)
            {
                if (!rawImages.Contains(rootImage, StringComparer.OrdinalIgnoreCase))
                {
                    rawImages.Add(rootImage);
                }
            }
        }

        List<string> resolved = new(rawImages.Count);
        foreach (var entry in rawImages)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            var trimmed = entry.Trim();
            if (mediaUrlResolver is not null)
            {
                var url = mediaUrlResolver.ResolveMediaUrl(trimmed);
                if (!string.IsNullOrWhiteSpace(url))
                {
                    resolved.Add(url);
                }
                else if (trimmed.StartsWith('/') ||
                         (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                          (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
                {
                    resolved.Add(trimmed);
                }
            }
            else
            {
                resolved.Add(trimmed);
            }
        }

        return resolved;
    }

    private static List<Guid> ParseVariantIds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries);
        List<Guid> ids = new(parts.Length);

        foreach (var part in parts)
        {
            if (Guid.TryParse(part.Trim(), out var guid))
            {
                ids.Add(guid);
            }
        }

        return ids;
    }
}
