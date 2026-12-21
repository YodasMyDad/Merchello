using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Products.Factories;

public class ProductCollectionFactory
{
    public ProductCollection Create(string name, Guid? id = null)
    {
        var now = DateTime.UtcNow;
        return new ProductCollection
        {
            Id = id ?? GuidExtensions.NewSequentialGuid,
            Name = name,
            DefaultSortOrder = CollectionSortOrder.Featured,
            CollectionType = CollectionType.Manual,
            RuleMatchMode = CollectionRuleMatchMode.All,
            DateCreatedUtc = now,
            DateUpdatedUtc = now
        };
    }

    public ProductCollection Create(
        string name,
        string? slug,
        string? description = null,
        Guid? imageMediaKey = null,
        string? pageTitle = null,
        string? metaDescription = null,
        bool noIndex = false,
        CollectionSortOrder defaultSortOrder = CollectionSortOrder.Featured,
        CollectionType collectionType = CollectionType.Manual,
        CollectionRuleMatchMode ruleMatchMode = CollectionRuleMatchMode.All,
        List<CollectionRule>? rules = null,
        Guid? id = null)
    {
        var now = DateTime.UtcNow;
        return new ProductCollection
        {
            Id = id ?? GuidExtensions.NewSequentialGuid,
            Name = name,
            Slug = slug,
            Description = description,
            ImageMediaKey = imageMediaKey,
            PageTitle = pageTitle,
            MetaDescription = metaDescription,
            NoIndex = noIndex,
            DefaultSortOrder = defaultSortOrder,
            CollectionType = collectionType,
            RuleMatchMode = ruleMatchMode,
            Rules = collectionType == CollectionType.Automated && rules is { Count: > 0 }
                ? rules.Select(r => new CollectionRule
                {
                    Field = r.Field,
                    Operator = r.Operator,
                    Value = r.Value
                }).ToList()
                : null,
            DateCreatedUtc = now,
            DateUpdatedUtc = now
        };
    }

    public ProductRootCollection CreateMembership(
        Guid collectionId,
        Guid productRootId,
        int sortOrder = 0,
        bool isAutomatic = false)
    {
        return new ProductRootCollection
        {
            CollectionId = collectionId,
            ProductRootId = productRootId,
            SortOrder = sortOrder,
            IsAutomatic = isAutomatic
        };
    }
}
