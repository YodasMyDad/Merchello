using Umbraco.Cms.Core.Models.PublishedContent;

namespace Merchello.Services;

/// <summary>
/// Minimal IPublishedElement implementation for block conversion owner requirement.
/// Used when we don't have a traditional Umbraco content item as owner.
/// </summary>
internal sealed class MinimalPublishedElement : IPublishedElement
{
    public IPublishedContentType ContentType { get; } = new MinimalContentType();
    public Guid Key { get; } = Guid.Empty;
    public int Id => 0;
    public string Name => string.Empty;
    public int SortOrder => 0;
    public int CreatorId => -1;
    public DateTime CreateDate => DateTime.MinValue;
    public int WriterId => -1;
    public DateTime UpdateDate => DateTime.MinValue;
    public IReadOnlyDictionary<string, PublishedCultureInfo> Cultures { get; } = new Dictionary<string, PublishedCultureInfo>();
    public PublishedItemType ItemType => PublishedItemType.Element;
    public IEnumerable<IPublishedProperty> Properties { get; } = [];
    public IPublishedProperty? GetProperty(string alias) => null;
    public bool IsDraft(string? culture = null) => false;
    public bool IsPublished(string? culture = null) => true;
}
