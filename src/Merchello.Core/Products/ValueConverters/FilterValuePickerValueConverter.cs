using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.PropertyEditors.DeliveryApi;

namespace Merchello.Core.Products.ValueConverters;

/// <summary>
/// Property value converter for the Merchello Filter Value Picker property editor.
/// Converts stored comma-separated GUIDs to ProductFilter objects (and cycle-free
/// <see cref="DeliveryApiFilterDto"/> instances for the Umbraco Content Delivery API).
/// </summary>
/// <remarks>
/// Always returns IEnumerable&lt;ProductFilter&gt; for consistency.
/// For single-select usage (maxItems=1), use .FirstOrDefault() in templates.
/// Value converters are singletons, so we use IServiceScopeFactory to resolve scoped services.
/// Uses sync-over-async (Task.Run + GetAwaiter().GetResult()) because Umbraco's IPropertyValueConverter
/// interface is synchronous. This is a known Umbraco platform limitation that cannot be resolved
/// without upstream API changes.
/// </remarks>
public class FilterValuePickerValueConverter(IServiceScopeFactory serviceScopeFactory)
    : PropertyValueConverterBase, IDeliveryApiPropertyValueConverter
{
    private const string EditorUiAlias = "Merchello.PropertyEditorUi.FilterValuePicker";

    public override bool IsConverter(IPublishedPropertyType propertyType)
        => EditorUiAlias.Equals(propertyType.EditorUiAlias, StringComparison.OrdinalIgnoreCase);

    public override Type GetPropertyValueType(IPublishedPropertyType propertyType)
        => typeof(IEnumerable<ProductFilter>);

    public override PropertyCacheLevel GetPropertyCacheLevel(IPublishedPropertyType propertyType)
        => PropertyCacheLevel.Element;

    public PropertyCacheLevel GetDeliveryApiPropertyCacheLevel(IPublishedPropertyType propertyType)
        => PropertyCacheLevel.None;

    public PropertyCacheLevel GetDeliveryApiPropertyCacheLevelForExpansion(IPublishedPropertyType propertyType)
        => PropertyCacheLevel.None;

    public Type GetDeliveryApiPropertyValueType(IPublishedPropertyType propertyType)
        => typeof(IEnumerable<DeliveryApiFilterDto>);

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
        var ids = ParseIds(inter?.ToString());
        if (ids.Count == 0)
        {
            return Enumerable.Empty<ProductFilter>();
        }

        // Value converters are singletons, so create a scope to resolve scoped IProductFilterService
        using var scope = serviceScopeFactory.CreateScope();
        return LoadOrderedFilters(scope.ServiceProvider, ids);
    }

    public object? ConvertIntermediateToDeliveryApiObject(
        IPublishedElement owner,
        IPublishedPropertyType propertyType,
        PropertyCacheLevel referenceCacheLevel,
        object? inter,
        bool preview,
        bool expanding)
    {
        var ids = ParseIds(inter?.ToString());
        if (ids.Count == 0)
        {
            return Enumerable.Empty<DeliveryApiFilterDto>();
        }

        using var scope = serviceScopeFactory.CreateScope();
        var filters = LoadOrderedFilters(scope.ServiceProvider, ids);
        var mediaUrlResolver = scope.ServiceProvider.GetService<IMediaUrlResolver>();

        return filters.Select(filter => new DeliveryApiFilterDto
        {
            Id = filter.Id,
            Name = filter.Name,
            SortOrder = filter.SortOrder,
            HexColour = filter.HexColour,
            Image = filter.Image,
            ImageUrl = mediaUrlResolver?.ResolveMediaUrl(filter.Image),
            ProductFilterGroupId = filter.ProductFilterGroupId
        }).ToList();
    }

    private static List<ProductFilter> LoadOrderedFilters(IServiceProvider serviceProvider, List<Guid> ids)
    {
        var productFilterService = serviceProvider.GetRequiredService<IProductFilterService>();

        // Fetch filters using batch method to avoid N+1 queries
        // Use Task.Run to avoid sync-over-async deadlocks in ASP.NET contexts
        List<ProductFilter> filters;
        using (System.Threading.ExecutionContext.SuppressFlow())
        {
            filters = Task.Run(() => productFilterService.GetFiltersByIds(ids)).GetAwaiter().GetResult();
        }

        // Preserve the original order from the stored value
        List<ProductFilter> orderedFilters = new(ids.Count);
        foreach (var id in ids)
        {
            var filter = filters.Find(f => f.Id == id);
            if (filter != null)
            {
                orderedFilters.Add(filter);
            }
        }

        return orderedFilters;
    }

    private static List<Guid> ParseIds(string? value)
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
