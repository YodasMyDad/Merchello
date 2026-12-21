using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Products.Models;

public class ProductCollection : IEquatable<ProductCollection>
{
    /// <summary>
    /// The Id is the umbraco Key
    /// </summary>
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public string? Name { get; set; }

    /// <summary>
    /// URL-safe slug for headless catalog and storefront routing.
    /// </summary>
    public string? Slug { get; set; }

    /// <summary>
    /// Optional merchandising description displayed on collection landing pages.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Optional Umbraco Media Library key for the collection hero/card image.
    /// </summary>
    public Guid? ImageMediaKey { get; set; }

    /// <summary>
    /// Optional SEO page title override.
    /// </summary>
    public string? PageTitle { get; set; }

    /// <summary>
    /// Optional SEO meta description override.
    /// </summary>
    public string? MetaDescription { get; set; }

    /// <summary>
    /// When true, hints storefront templates/head tags to emit <c>noindex</c>.
    /// </summary>
    public bool NoIndex { get; set; }

    /// <summary>
    /// Default storefront product sort order for this collection.
    /// </summary>
    public CollectionSortOrder DefaultSortOrder { get; set; } = CollectionSortOrder.Featured;

    /// <summary>
    /// Manual curated collection vs Automated (Smart) rule-driven collection.
    /// </summary>
    public CollectionType CollectionType { get; set; } = CollectionType.Manual;

    /// <summary>
    /// Whether automated rules combine with AND (<see cref="CollectionRuleMatchMode.All"/>)
    /// or OR (<see cref="CollectionRuleMatchMode.Any"/>).
    /// </summary>
    public CollectionRuleMatchMode RuleMatchMode { get; set; } = CollectionRuleMatchMode.All;

    /// <summary>
    /// Evaluation rules for <see cref="CollectionType.Automated"/> collections (stored as JSON in <c>RulesJson</c>).
    /// </summary>
    public List<CollectionRule>? Rules { get; set; }

    /// <summary>
    /// UTC timestamp when automated collection rules were last materialized.
    /// </summary>
    public DateTime? LastEvaluatedAtUtc { get; set; }

    /// <summary>
    /// UTC creation timestamp (nullable for upgraded legacy rows).
    /// </summary>
    public DateTime? DateCreatedUtc { get; set; }

    /// <summary>
    /// UTC last-updated timestamp (nullable for upgraded legacy rows).
    /// </summary>
    public DateTime? DateUpdatedUtc { get; set; }

    public virtual ICollection<ProductRoot> Products { get; set; } = [];

    /// <summary>
    /// Explicit join rows providing <see cref="ProductRootCollection.SortOrder"/> and
    /// <see cref="ProductRootCollection.IsAutomatic"/> metadata.
    /// </summary>
    public virtual ICollection<ProductRootCollection> ProductRootCollections { get; set; } = [];

    public bool Equals(ProductCollection? other)
    {
        return this.Id == other?.Id;
    }
}
