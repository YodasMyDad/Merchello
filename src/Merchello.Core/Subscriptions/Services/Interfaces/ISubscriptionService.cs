using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Parameters;

namespace Merchello.Core.Subscriptions.Services.Interfaces;

/// <summary>
/// Manages provider-backed recurring subscriptions, renewal invoice generation, and lifecycle operations (P5.1).
/// </summary>
public interface ISubscriptionService
{
    Task<SubscriptionPageDto> QueryAsync(SubscriptionQueryParameters parameters, CancellationToken ct = default);

    Task<Subscription?> GetByIdAsync(Guid id, CancellationToken ct = default);

    Task<SubscriptionDetailDto?> GetDetailByIdAsync(Guid id, CancellationToken ct = default);

    Task<List<SubscriptionListItemDto>> GetByCustomerAsync(Guid customerId, CancellationToken ct = default);

    Task<SubscriptionMetricsDto> GetMetricsAsync(CancellationToken ct = default);

    Task<CrudResult<Subscription>> CreateSubscriptionAsync(CreateSubscriptionParameters parameters, CancellationToken ct = default);

    Task<CrudResult<Subscription>> CancelAsync(Guid subscriptionId, bool cancelAtPeriodEnd = true, string? reason = null, CancellationToken ct = default);

    Task<CrudResult<Subscription>> PauseAsync(Guid subscriptionId, DateTime? resumeAtUtc = null, CancellationToken ct = default);

    Task<CrudResult<Subscription>> ResumeAsync(Guid subscriptionId, CancellationToken ct = default);

    Task<CrudResult<Subscription>> UpdateQuantityAsync(Guid subscriptionId, int quantity, CancellationToken ct = default);

    Task<CrudResult<string>> CreateCustomerPortalUrlAsync(Guid subscriptionId, string returnUrl, CancellationToken ct = default);

    Task<CrudResult<Subscription>> ProcessRenewalWebhookAsync(
        string paymentProviderAlias,
        SubscriptionWebhookData data,
        string? transactionId = null,
        CancellationToken ct = default);

    Task<CrudResult<Subscription>> ProcessPaymentFailedWebhookAsync(
        string paymentProviderAlias,
        SubscriptionWebhookData data,
        string? reason = null,
        CancellationToken ct = default);

    Task<CrudResult<Subscription>> ProcessStatusWebhookAsync(
        string paymentProviderAlias,
        SubscriptionWebhookData data,
        SubscriptionStatus targetStatus,
        CancellationToken ct = default);
}
