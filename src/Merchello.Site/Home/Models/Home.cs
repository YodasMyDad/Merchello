using Merchello.Core.Storefront.Models;
using Merchello.Site.Home.Models;
using MerchelloProduct = Merchello.Core.Products.Models.Product;

namespace Umbraco.Cms.Web.Common.PublishedModels;

/// <summary>
/// Home page view model with best sellers, featured categories, and shared display context.
/// </summary>
public partial class Home
{
    /// <summary>
    /// Best selling (or featured fallback) products for display on the home page.
    /// </summary>
    public List<MerchelloProduct> BestSellers { get; set; } = [];

    /// <summary>
    /// True when products come from actual order sales data rather than catalog fallback.
    /// </summary>
    public bool HasBestSellerData { get; set; }

    /// <summary>
    /// Category pages configured in the Umbraco content tree with live product counts.
    /// </summary>
    public List<HomeCategoryCard> FeaturedCategories { get; set; } = [];

    /// <summary>
    /// Preloaded display context shared across ProductBox cards on this page.
    /// </summary>
    public StorefrontDisplayContext? DisplayContext { get; set; }

    /// <summary>
    /// Batch-loaded primary image GUIDs keyed by Product.Id to avoid N+1 lookups.
    /// </summary>
    public Dictionary<Guid, string?> ProductImages { get; set; } = [];
}
