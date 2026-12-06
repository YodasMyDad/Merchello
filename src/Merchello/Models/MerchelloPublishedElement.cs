using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;

namespace Merchello.Models;

/// <summary>
/// Standalone IPublishedElement implementation backed by Umbraco's <see cref="RawValueProperty"/>
/// (and <see cref="MerchelloVariantPublishedProperty"/> for variant property types)
/// for converting stored Merchello product Element Type JSON data through Umbraco value converters.
/// </summary>
internal sealed class MerchelloPublishedElement : IPublishedElement
{
    private readonly Dictionary<string, IPublishedProperty> _properties;

    public MerchelloPublishedElement(
        IPublishedContentType contentType,
        Guid key,
        IReadOnlyDictionary<string, object?> sourceValues,
        bool previewing)
    {
        ContentType = contentType;
        Key = key;

        _properties = new Dictionary<string, IPublishedProperty>(StringComparer.OrdinalIgnoreCase);
        foreach (var propertyType in contentType.PropertyTypes)
        {
            sourceValues.TryGetValue(propertyType.Alias, out var sourceValue);
            _properties[propertyType.Alias] = propertyType.Variations == ContentVariation.Nothing
                ? new RawValueProperty(propertyType, this, sourceValue!, previewing)
                : new MerchelloVariantPublishedProperty(propertyType, this, sourceValue, previewing);
        }
    }

    public IPublishedContentType ContentType { get; }
    public Guid Key { get; }
    public int Id => 0;
    public string Name => string.Empty;
    public int SortOrder => 0;
    public int CreatorId => -1;
    public DateTime CreateDate => DateTime.MinValue;
    public int WriterId => -1;
    public DateTime UpdateDate => DateTime.MinValue;
    public IReadOnlyDictionary<string, PublishedCultureInfo> Cultures { get; } = new Dictionary<string, PublishedCultureInfo>();
    public PublishedItemType ItemType => PublishedItemType.Element;
    public IEnumerable<IPublishedProperty> Properties => _properties.Values;

    public IPublishedProperty? GetProperty(string alias) =>
        _properties.TryGetValue(alias, out var property) ? property : null;

    public bool IsDraft(string? culture = null) => false;
    public bool IsPublished(string? culture = null) => true;
}
