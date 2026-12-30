using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Merchello.Core.Seo.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Decides the URL of a product page (<see cref="ProductRoot.RootUrl"/>). It is stored the way a request is looked up,
/// and no two products get the same one. The database does not enforce that: earlier versions saved duplicates.
/// </summary>
internal static class ProductPageUrl
{
    private const string Fallback = "product";

    /// <summary>
    /// The URL to store, or the reason why this product cannot have the wanted one.
    /// </summary>
    /// <param name="wanted">What somebody typed or a file says. Blank: make one from <paramref name="slug"/>.</param>
    /// <param name="slug">The name of the product as part of a URL. It gets a number when another product has it.</param>
    /// <param name="current">What is stored now. A product can always keep its URL.</param>
    public static async Task<(string? Url, string Problem)> ResolveAsync(
        MerchelloDbContext db,
        string? wanted,
        string slug,
        Guid productRootId,
        string? current,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(wanted) || string.IsNullOrWhiteSpace(wanted.Trim().Trim('/')))
        {
            return (await FindFreeAsync(db, slug, productRootId, ct), string.Empty);
        }

        if (!UrlRedirectPathHelper.TryNormalizeTargetPath(wanted, out var path, out var reason))
        {
            return (null, $"'{wanted}' cannot be the URL of a product. {reason}");
        }

        var url = path.Trim('/');
        return url != current && await db.RootProducts.AnyAsync(pr => pr.RootUrl == url && pr.Id != productRootId, ct)
            ? (null, $"Another product already has the URL '{url}'.")
            : (url, string.Empty);
    }

    /// <summary>
    /// This slug, with a number behind it when another product has it.
    /// </summary>
    public static async Task<string> FindFreeAsync(MerchelloDbContext db, string slug, Guid productRootId, CancellationToken ct)
    {
        // A name in another script leaves nothing, or only the hyphens between its words
        var url = string.IsNullOrWhiteSpace(slug.Trim('-', '.', '_')) ? Fallback : slug;
        if (!await db.RootProducts.AnyAsync(pr => pr.RootUrl == url && pr.Id != productRootId, ct))
        {
            return url;
        }

        var taken = await db.RootProducts
            .Where(pr => pr.RootUrl != null && pr.RootUrl.StartsWith(url) && pr.Id != productRootId)
            .Select(pr => pr.RootUrl!)
            .ToHashSetAsync(StringComparer.OrdinalIgnoreCase, ct);
        var number = 2;
        while (taken.Contains($"{url}-{number}"))
        {
            number++;
        }

        return $"{url}-{number}";
    }
}
