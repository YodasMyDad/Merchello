namespace Merchello.Core.ProductFeeds.Services.Interfaces;

public interface IProductFeedMediaUrlResolver
{
    string? ResolveMediaUrl(string? imageReference);

    /// <summary>
    /// Optional batch prefetch hook called once per product batch so implementations can bulk-load
    /// media metadata instead of issuing per-image database queries.
    /// </summary>
    void PreloadMediaUrls(IEnumerable<string> imageReferences)
    {
    }
}