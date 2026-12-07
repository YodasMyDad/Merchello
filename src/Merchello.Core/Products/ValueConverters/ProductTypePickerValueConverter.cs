using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.PropertyEditors.DeliveryApi;

namespace Merchello.Core.Products.ValueConverters;

/// <summary>
/// Property value converter for the Merchello Product Type Picker property editor.
/// Converts stored comma-separated GUIDs to ProductType objects (and cycle-free
/// <see cref="DeliveryApiProductTypeDto"/> instances for the Umbraco Content Delivery API).
/// </summary>
/// <remarks>
/// Always returns IEnumerable&lt;ProductType&gt; for consistency.
/// For single-select usage (maxItems=1), use .FirstOrDefault() in templates.
/// Value converters are singletons, so we use IServiceScopeFactory to resolve scoped services.
/// Uses sync-over-async (Task.Run + GetAwaiter().GetResult()) because Umbraco's IPropertyValueConverter
/// interface is synchronous. This is a known Umbraco platform limitation that cannot be resolved
/// without upstream API changes.
/// </remarks>
public class ProductTypePickerValueConverter(IServiceScopeFactory serviceScopeFactory)
    : PropertyValueConverterBase, IDeliveryApiPropertyValueConverter
{
    private const string EditorUiAlias = "Merchello.PropertyEditorUi.ProductTypePicker";

    public override bool IsConverter(IPublishedPropertyType propertyType)
        => EditorUiAlias.Equals(propertyType.EditorUiAlias, StringComparison.OrdinalIgnoreCase);

    public override Type GetPropertyValueType(IPublishedPropertyType propertyType)
        => typeof(IEnumerable<ProductType>);

    public override PropertyCacheLevel GetPropertyCacheLevel(IPublishedPropertyType propertyType)
        => PropertyCacheLevel.Element;

    public PropertyCacheLevel GetDeliveryApiPropertyCacheLevel(IPublishedPropertyType propertyType)
        => PropertyCacheLevel.None;

    public PropertyCacheLevel GetDeliveryApiPropertyCacheLevelForExpansion(IPublishedPropertyType propertyType)
        => PropertyCacheLevel.None;

    public Type GetDeliveryApiPropertyValueType(IPublishedPropertyType propertyType)
        => typeof(IEnumerable<DeliveryApiProductTypeDto>);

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
        var ids = ParseProductTypeIds(inter?.ToString());
        if (ids.Count == 0)
        {
            return Enumerable.Empty<ProductType>();
        }

        // Value converters are singletons, so create a scope to resolve scoped IProductTypeService
        using var scope = serviceScopeFactory.CreateScope();
        return LoadOrderedProductTypes(scope.ServiceProvider, ids);
    }

    public object? ConvertIntermediateToDeliveryApiObject(
        IPublishedElement owner,
        IPublishedPropertyType propertyType,
        PropertyCacheLevel referenceCacheLevel,
        object? inter,
        bool preview,
        bool expanding)
    {
        var ids = ParseProductTypeIds(inter?.ToString());
        if (ids.Count == 0)
        {
            return Enumerable.Empty<DeliveryApiProductTypeDto>();
        }

        using var scope = serviceScopeFactory.CreateScope();
        var productTypes = LoadOrderedProductTypes(scope.ServiceProvider, ids);

        return productTypes.Select(t => new DeliveryApiProductTypeDto
        {
            Id = t.Id,
            Name = t.Name,
            Alias = t.Alias
        }).ToList();
    }

    private static List<ProductType> LoadOrderedProductTypes(IServiceProvider serviceProvider, List<Guid> ids)
    {
        var productTypeService = serviceProvider.GetRequiredService<IProductTypeService>();

        // Fetch product types using batch method to avoid N+1 queries
        // Use Task.Run to avoid sync-over-async deadlocks in ASP.NET contexts
        List<ProductType> productTypes;
        using (System.Threading.ExecutionContext.SuppressFlow())
        {
            productTypes = Task.Run(() => productTypeService.GetProductTypesByIds(ids)).GetAwaiter().GetResult();
        }

        // Preserve the original order from the stored value
        List<ProductType> orderedProductTypes = new(ids.Count);
        foreach (var id in ids)
        {
            var productType = productTypes.Find(t => t.Id == id);
            if (productType != null)
            {
                orderedProductTypes.Add(productType);
            }
        }

        return orderedProductTypes;
    }

    private static List<Guid> ParseProductTypeIds(string? value)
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
