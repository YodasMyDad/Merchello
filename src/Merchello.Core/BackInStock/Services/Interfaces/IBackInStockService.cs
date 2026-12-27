using Merchello.Core.BackInStock.Dtos;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.BackInStock.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.BackInStock.Services.Interfaces;

/// <summary>
/// Manages store-scoped Back-in-Stock Waitlist ("Notify Me") subscriptions and batched restock notifications.
/// </summary>
public interface IBackInStockService
{
    Task<CrudResult<BackInStockSubscribeResultDto>> SubscribeAsync(
        SubscribeBackInStockParameters parameters,
        CancellationToken ct = default);

    Task<CrudResult<bool>> UnsubscribeByTokenAsync(
        string token,
        CancellationToken ct = default);

    Task<BackInStockSubscriptionDto?> ValidateUnsubscribeTokenAsync(
        string token,
        CancellationToken ct = default);

    Task<BackInStockProductStatusDto> GetProductStatusAsync(
        Guid productId,
        CancellationToken ct = default);

    Task<int> ProcessRestockNotificationsAsync(CancellationToken ct = default);

    Task<BackInStockSubscriptionPageDto> QuerySubscriptionsAsync(
        BackInStockQueryParameters parameters,
        CancellationToken ct = default);

    Task<BackInStockSummaryDto> GetSummaryAsync(CancellationToken ct = default);

    Task<CrudResult<bool>> DeleteSubscriptionAsync(
        Guid subscriptionId,
        CancellationToken ct = default);

    /// <summary>
    /// Hard-deletes finished (notified, unsubscribed, or expired) back-in-stock subscriptions
    /// older than the retention period. Returns the number of deleted rows.
    /// </summary>
    Task<int> PurgeFinishedSubscriptionsAsync(
        TimeSpan retentionPeriod,
        CancellationToken ct = default) => Task.FromResult(0);

    string GenerateUnsubscribeToken(BackInStockSubscription subscription);
}
