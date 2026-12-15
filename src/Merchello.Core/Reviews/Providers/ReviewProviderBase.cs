using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Shared.Providers;

namespace Merchello.Core.Reviews.Providers;

/// <summary>
/// Base class for review providers with shared configuration helpers and safe defaults.
/// </summary>
public abstract class ReviewProviderBase : IReviewProvider
{
    private volatile ReviewProviderConfiguration? _configuration;

    protected ReviewProviderConfiguration? Configuration => _configuration;

    public abstract ReviewProviderMetadata Metadata { get; }

    public virtual ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>([]);
    }

    public virtual ValueTask ConfigureAsync(
        ReviewProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        _configuration = configuration;
        return ValueTask.CompletedTask;
    }

    public abstract Task<ReviewSummaryDto> GetProductSummaryAsync(
        Guid productRootId,
        string? productSku,
        string? productSlug,
        CancellationToken cancellationToken = default);

    public abstract Task<ProductReviewPageDto> GetProductReviewsAsync(
        StorefrontReviewQueryParameters query,
        CancellationToken cancellationToken = default);

    public abstract Task<StoreReviewCarouselDto> GetStoreReviewsAsync(
        int count,
        int minRating,
        CancellationToken cancellationToken = default);

    public virtual Task<ReviewInvitationDispatchResult> SendInvitationAsync(
        ReviewInvitationDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(ReviewInvitationDispatchResult.Failed(
            $"Review provider '{Metadata.DisplayName}' does not support automated review invitations."));
    }

    public virtual Task<ReviewProviderValidationResult> TestConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(ReviewProviderValidationResult.Valid());
    }

    public virtual string? GetAfsBccAddress() => null;

    public virtual string? BuildAfsEmailSnippet(
        string referenceId,
        string recipientName,
        string recipientEmail,
        IReadOnlyList<ReviewInvitationProductItem> items) => null;

    protected string? GetConfigValue(string key) => Configuration?.GetValue(key);

    protected bool GetConfigBool(string key, bool defaultValue = false)
    {
        var value = Configuration?.GetValue(key);
        return bool.TryParse(value, out var parsed) ? parsed : defaultValue;
    }

    protected int GetConfigInt(string key, int defaultValue = 0)
    {
        var value = Configuration?.GetValue(key);
        return int.TryParse(value, out var parsed) ? parsed : defaultValue;
    }

    protected TimeSpan GetCacheTtl(int defaultMinutes = 30)
    {
        var minutes = Math.Clamp(GetConfigInt("cacheTtlMinutes", defaultMinutes), 1, 1440);
        return TimeSpan.FromMinutes(minutes);
    }
}
