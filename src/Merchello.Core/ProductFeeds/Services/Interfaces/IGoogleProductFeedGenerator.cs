using Merchello.Core.ProductFeeds.Models;

namespace Merchello.Core.ProductFeeds.Services.Interfaces;

public interface IGoogleProductFeedGenerator
{
    Task<ProductFeedGenerationResult> GenerateAsync(ProductFeed feed, CancellationToken cancellationToken = default);

    async Task<ProductFeedGenerationResult> GenerateToStreamAsync(
        ProductFeed feed,
        Stream outputStream,
        CancellationToken cancellationToken = default)
    {
        var result = await GenerateAsync(feed, cancellationToken);
        if (!string.IsNullOrEmpty(result.Xml))
        {
            await using var writer = new StreamWriter(outputStream, new System.Text.UTF8Encoding(false), bufferSize: 16384, leaveOpen: true);
            await writer.WriteAsync(result.Xml.AsMemory(), cancellationToken);
            await writer.FlushAsync(cancellationToken);
        }

        return result;
    }
}