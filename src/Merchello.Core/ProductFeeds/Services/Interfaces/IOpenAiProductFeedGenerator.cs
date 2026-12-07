using Merchello.Core.ProductFeeds.Models;

namespace Merchello.Core.ProductFeeds.Services.Interfaces;

/// <summary>
/// Generates OpenAI Agentic Commerce / ChatGPT Shopping product feeds in JSONL, JSON, CSV, or TSV formats.
/// </summary>
public interface IOpenAiProductFeedGenerator
{
    Task<ProductFeedGenerationResult> GenerateAsync(ProductFeed feed, CancellationToken cancellationToken = default);

    Task<ProductFeedGenerationResult> GenerateToStreamAsync(
        ProductFeed feed,
        Stream outputStream,
        CancellationToken cancellationToken = default);
}
