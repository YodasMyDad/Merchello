using Merchello.Core.Products.Models;

namespace Merchello.Site.Home.Models;

/// <summary>
/// The products for the home page. <see cref="HasBestSellers"/> is false when none of them come from sales.
/// </summary>
public record FeaturedProducts(List<Product> Products, bool HasBestSellers);
