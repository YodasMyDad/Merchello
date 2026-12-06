using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PropertyEditors;

namespace Merchello.Models;

/// <summary>
/// Standalone <see cref="IPublishedProperty"/> implementation for Element Type properties
/// that declare culture or segment variations, where Umbraco's <see cref="RawValueProperty"/>
/// rejects non-invariant property types.
/// </summary>
internal sealed class MerchelloVariantPublishedProperty : PublishedPropertyBase
{
    private readonly IPublishedElement _owner;
    private readonly object? _sourceValue;
    private readonly bool _previewing;
    private readonly Lazy<object?> _interValue;
    private readonly Lazy<object?> _objectValue;

    public MerchelloVariantPublishedProperty(
        IPublishedPropertyType propertyType,
        IPublishedElement owner,
        object? sourceValue,
        bool previewing)
        : base(propertyType, PropertyCacheLevel.Element)
    {
        _owner = owner;
        _sourceValue = sourceValue;
        _previewing = previewing;
        _interValue = new Lazy<object?>(
            () => PropertyType.ConvertSourceToInter(_owner, _sourceValue, _previewing),
            LazyThreadSafetyMode.ExecutionAndPublication);
        _objectValue = new Lazy<object?>(
            () => PropertyType.ConvertInterToObject(_owner, ReferenceCacheLevel, _interValue.Value, _previewing),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public override bool HasValue(string? culture = null, string? segment = null)
    {
        var hasValue = PropertyType.IsValue(_sourceValue, PropertyValueLevel.Source);
        if (hasValue.HasValue)
        {
            return hasValue.Value;
        }

        hasValue = PropertyType.IsValue(_interValue.Value, PropertyValueLevel.Inter);
        if (hasValue.HasValue)
        {
            return hasValue.Value;
        }

        return PropertyType.IsValue(_objectValue.Value, PropertyValueLevel.Object) ?? false;
    }

    public override object? GetSourceValue(string? culture = null, string? segment = null) =>
        _sourceValue;

    public override object? GetValue(string? culture = null, string? segment = null) =>
        _objectValue.Value;

    public override object? GetDeliveryApiValue(bool expanding, string? culture = null, string? segment = null) =>
        PropertyType.ConvertInterToDeliveryApiObject(_owner, ReferenceCacheLevel, _interValue.Value, _previewing, expanding);
}
