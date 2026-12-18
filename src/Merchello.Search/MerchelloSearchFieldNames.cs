namespace Merchello.Search;

/// <summary>
/// Canonical <c>Umbraco.Cms.Search.Core</c> index field names emitted by <see cref="MerchelloProductIndexDocumentBuilder"/>
/// and queried by <see cref="UmbracoSearchProvider"/>.
/// </summary>
public static class MerchelloSearchFieldNames
{
    // Relevance-ranked text fields (TextsR1 > TextsR2 > TextsR3 > Texts)
    public const string Name = "name";
    public const string LocalizedNames = "localizedNames";
    public const string Sku = "sku";
    public const string VariantNames = "variantNames";
    public const string Vendor = "vendor";
    public const string Tags = "tags";
    public const string ProductTypeName = "productTypeName";
    public const string CollectionNames = "collectionNames";
    public const string Description = "description";
    public const string LocalizedDescriptions = "localizedDescriptions";

    // Exact keyword filter & facet fields
    public const string ProductRootId = "productRootId";
    public const string StoreIds = "storeIds";
    public const string ProductTypeId = "productTypeId";
    public const string CollectionIds = "collectionIds";
    public const string FilterIds = "filterIds";
    public const string InStockWarehouses = "inStockWarehouses";

    // Store-currency decimal fields (never display currency)
    public const string MinPrice = "minPrice";
    public const string MaxPrice = "maxPrice";

    // Merchandising & sort fields
    public const string DateCreated = "dateCreated";
    public const string SalesCount = "salesCount";
    public const string AverageRating = "averageRating";
    public const string ReviewCount = "reviewCount";
    public const string FeaturedOrder = "featuredOrder";
}
