using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Shared.Providers;

namespace Merchello.Core.Reviews.Providers.Interfaces;

/// <summary>
/// Pluggable contract for product and store review providers discovered via ExtensionManager.
/// </summary>
public interface IReviewProvider
{
    ReviewProviderMetadata Metadata { get; }

    ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default);

    ValueTask ConfigureAsync(
        ReviewProviderConfiguration? configuration,
        CancellationToken cancellationToken = default);

    Task<ReviewSummaryDto> GetProductSummaryAsync(
        Guid productRootId,
        string? productSku,
        string? productSlug,
        CancellationToken cancellationToken = default);

    Task<ProductReviewPageDto> GetProductReviewsAsync(
        StorefrontReviewQueryParameters query,
        CancellationToken cancellationToken = default);

    Task<StoreReviewCarouselDto> GetStoreReviewsAsync(
        int count,
        int minRating,
        CancellationToken cancellationToken = default);

    Task<ReviewInvitationDispatchResult> SendInvitationAsync(
        ReviewInvitationDispatchRequest request,
        CancellationToken cancellationToken = default);

    Task<ReviewProviderValidationResult> TestConnectionAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Optional BCC email address for email-based Automatic Feedback Service (e.g., Trustpilot AFS).
    /// </summary>
    string? GetAfsBccAddress() => null;

    /// <summary>
    /// Optional structured JSON-LD snippet embedded in transactional emails for AFS providers.
    /// </summary>
    string? BuildAfsEmailSnippet(
        string referenceId,
        string recipientName,
        string recipientEmail,
        IReadOnlyList<ReviewInvitationProductItem> items) => null;
}
