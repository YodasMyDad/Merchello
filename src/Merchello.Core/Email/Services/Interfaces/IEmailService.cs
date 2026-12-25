using Merchello.Core.Email.Dtos;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Shared.Models;
using Merchello.Core.Webhooks.Models;

namespace Merchello.Core.Email.Services.Interfaces;

/// <summary>
/// Service for sending and managing email deliveries.
/// </summary>
public interface IEmailService
{
    /// <summary>
    /// Queues an email for delivery. Creates an OutboundDelivery record.
    /// </summary>
    Task<OutboundDelivery> QueueDeliveryAsync<TNotification>(
        EmailConfiguration config,
        TNotification notification,
        Guid? entityId = null,
        string? entityType = null,
        CancellationToken ct = default) where TNotification : MerchelloNotification;

    /// <summary>
    /// Queues an email for delivery with an optional literal recipient override (bypassing token expansion
    /// and CC/BCC) and optional suppression of review-provider AFS BCC enrichment (for manual resends).
    /// </summary>
    Task<OutboundDelivery> QueueDeliveryAsync<TNotification>(
        EmailConfiguration config,
        TNotification notification,
        Guid? entityId,
        string? entityType,
        string? toOverride,
        bool suppressReviewAfs,
        CancellationToken ct = default) where TNotification : MerchelloNotification
        => QueueDeliveryAsync(config, notification, entityId, entityType, ct);

    /// <summary>
    /// Queues an email for delivery using explicit options such as additional attachments,
    /// empty plain-text body mode, and fail-fast attachment handling.
    /// </summary>
    Task<OutboundDelivery> QueueDeliveryAsync<TNotification>(
        EmailConfiguration config,
        TNotification notification,
        QueueEmailDeliveryOptions options,
        CancellationToken ct = default) where TNotification : MerchelloNotification
        => QueueDeliveryAsync(
            config,
            notification,
            options.EntityId,
            options.EntityType,
            options.ToOverride,
            options.SuppressReviewAfs,
            ct);

    /// <summary>
    /// Attempts immediate delivery of a queued email within a short bounded timeout budget
    /// (falling back gracefully to background OutboundDeliveryJob retry on failure or timeout).
    /// </summary>
    Task<bool> TryDeliverInlineAsync(Guid deliveryId, CancellationToken ct = default);

    /// <summary>
    /// Sends an email immediately, bypassing the queue.
    /// Used for time-sensitive emails like password reset.
    /// </summary>
    Task<bool> SendImmediateAsync<TNotification>(
        EmailConfiguration config,
        TNotification notification,
        CancellationToken ct = default) where TNotification : MerchelloNotification;

    /// <summary>
    /// Delivers a queued email (processes an OutboundDelivery record).
    /// </summary>
    Task<bool> DeliverAsync(Guid deliveryId, CancellationToken ct = default);

    /// <summary>
    /// Renders an email template to HTML.
    /// </summary>
    Task<string> RenderTemplateAsync<TNotification>(
        string templatePath,
        EmailModel<TNotification> model,
        CancellationToken ct = default) where TNotification : MerchelloNotification;

    /// <summary>
    /// Sends a test email to a specific recipient.
    /// </summary>
    Task<EmailSendTestResultDto> SendTestEmailAsync(
        Guid configurationId,
        string testRecipient,
        CancellationToken ct = default);

    /// <summary>
    /// Previews a saved email configuration without sending.
    /// </summary>
    Task<EmailPreviewDto> PreviewAsync(Guid configurationId, CancellationToken ct = default);

    /// <summary>
    /// Previews an unsaved draft email configuration using sample notification data.
    /// </summary>
    Task<EmailPreviewDto> PreviewDraftAsync(PreviewEmailDraftParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Queries paginated email outbound deliveries.
    /// </summary>
    Task<EmailDeliveryPageDto> GetDeliveriesAsync(EmailDeliveryQueryParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Gets detailed information for a single email outbound delivery.
    /// </summary>
    Task<EmailDeliveryDetailDto?> GetDeliveryDetailAsync(Guid deliveryId, CancellationToken ct = default);

    /// <summary>
    /// Gets the emails about one entity that were sent or are still going to be sent, as delivery ID by email
    /// configuration ID. An email that failed for good is not included.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, Guid>> GetActiveDeliveriesAsync(string topic, Guid entityId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, Guid>>(new Dictionary<Guid, Guid>());

    /// <summary>
    /// Manually retries a failed or abandoned email outbound delivery.
    /// </summary>
    Task<CrudResult<EmailDeliveryDto>> RetryDeliveryAsync(Guid deliveryId, CancellationToken ct = default);

    /// <summary>
    /// Processes pending email retries and recovers stale Sending rows.
    /// </summary>
    Task ProcessPendingRetriesAsync(CancellationToken ct = default);

    /// <summary>
    /// Gets the store context for email templates.
    /// </summary>
    EmailStoreContext GetStoreContext();

    /// <summary>
    /// Checks whether Umbraco SMTP or pickup directory delivery is configured.
    /// </summary>
    EmailSmtpStatusDto GetSmtpStatus();
}
