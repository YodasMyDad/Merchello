using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Email.Dtos;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Service for tracking and recovering abandoned checkouts.
/// </summary>
public interface IAbandonedCheckoutService
{
    // =====================================================
    // Activity Tracking
    // =====================================================

    /// <summary>
    /// Tracks checkout activity by basket ID (updates LastActivityUtc).
    /// </summary>
    Task TrackCheckoutActivityAsync(Guid basketId, CancellationToken ct = default);

    /// <summary>
    /// Tracks checkout activity with basket and optional email.
    /// Creates a new abandoned checkout record if email is provided and none exists.
    /// </summary>
    Task TrackCheckoutActivityAsync(Basket basket, string? email = null, CancellationToken ct = default);

    /// <summary>
    /// Tracks checkout activity with basket, optional email, and optional marketing consent flag.
    /// </summary>
    Task TrackCheckoutActivityAsync(
        Basket basket,
        string? email,
        bool? acceptsMarketing,
        CancellationToken ct = default);

    // =====================================================
    // Query
    // =====================================================

    /// <summary>
    /// Gets a paginated list of abandoned checkouts.
    /// </summary>
    Task<AbandonedCheckoutPageDto> GetPagedAsync(
        AbandonedCheckoutQueryParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Gets an abandoned checkout by ID.
    /// </summary>
    Task<AbandonedCheckout?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Resolves the store ID of an abandoned checkout without applying ambient store-scope filtering,
    /// enabling cross-store notification handlers to scope outbound emails and webhooks accurately.
    /// </summary>
    Task<(bool Found, Guid? StoreId)> TryGetStoreIdAsync(Guid id, CancellationToken ct = default)
        => Task.FromResult<(bool Found, Guid? StoreId)>((false, null));

    /// <summary>
    /// Gets an abandoned checkout by ID with its basket eagerly loaded (for detail view).
    /// </summary>
    Task<AbandonedCheckout?> GetDetailByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Gets an abandoned checkout by basket ID.
    /// </summary>
    Task<AbandonedCheckout?> GetByBasketIdAsync(Guid basketId, CancellationToken ct = default);

    /// <summary>
    /// Gets an abandoned checkout by recovery token.
    /// </summary>
    Task<AbandonedCheckout?> GetByRecoveryTokenAsync(string token, CancellationToken ct = default);

    /// <summary>
    /// Checks whether the referenced basket still exists and has sellable items.
    /// </summary>
    Task<bool> HasValidBasketAsync(Guid basketId, CancellationToken ct = default);

    /// <summary>
    /// Gets the email delivery log entries associated with an abandoned checkout.
    /// </summary>
    Task<List<EmailDeliveryDto>> GetDeliveriesForCheckoutAsync(Guid abandonedCheckoutId, CancellationToken ct = default);

    // =====================================================
    // Status Management
    // =====================================================

    /// <summary>
    /// Marks an abandoned checkout as recovered (customer returned via recovery link). Does nothing when it is already
    /// recovered, converted or expired.
    /// </summary>
    Task MarkAsRecoveredAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Marks an abandoned checkout as converted (completed purchase).
    /// </summary>
    Task MarkAsConvertedAsync(Guid id, Guid invoiceId, CancellationToken ct = default);

    /// <summary>
    /// Completes tracking for a checkout that finished payment or order confirmation:
    /// deletes never-abandoned Active rows (so normal orders are never counted in abandonment stats),
    /// converts genuinely abandoned/recovered rows, and suppresses other open checkouts for the same buyer.
    /// </summary>
    Task CompleteCheckoutForBasketAsync(
        Guid? basketId,
        Guid invoiceId,
        Guid? customerId,
        string? email,
        CancellationToken ct = default);

    /// <summary>
    /// Manually expires/dismisses an abandoned checkout and revokes its recovery token.
    /// </summary>
    Task<CrudResult<bool>> ExpireAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Records that a recovery email was sent (manual or scheduled).
    /// </summary>
    Task<bool> MarkRecoveryEmailSentAsync(Guid id, DateTime? sentUtc = null, CancellationToken ct = default);

    /// <summary>
    /// Manually resends the next recovery email for an abandoned checkout, validating email configuration and caps.
    /// </summary>
    Task<CrudResult<ResendRecoveryEmailResultDto>> ResendRecoveryEmailAsync(Guid id, CancellationToken ct = default);

    // =====================================================
    // Recovery & Unsubscribe
    // =====================================================

    /// <summary>
    /// Returns the existing unexpired recovery link for an abandoned checkout without mutating database state
    /// or rotating tokens. Returns <c>null</c> if the checkout does not exist, is ineligible, or has no active token.
    /// </summary>
    Task<string?> GetExistingRecoveryLinkAsync(Guid id, CancellationToken ct = default)
        => Task.FromResult<string?>(null);

    /// <summary>
    /// Generates a recovery link for an abandoned checkout.
    /// </summary>
    Task<string> GenerateRecoveryLinkAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Generates a recovery link for an abandoned checkout, optionally forcing token rotation and expiry renewal.
    /// </summary>
    Task<string> GenerateRecoveryLinkAsync(Guid id, bool forceRegenerate, CancellationToken ct = default);

    /// <summary>
    /// Validates a recovery token and returns a non-mutating snapshot preview of the basket so callers
    /// can check customer ownership before mutating live baskets or marking recovery state.
    /// </summary>
    Task<CrudResult<Basket>> ValidateRecoveryTokenAsync(string token, CancellationToken ct = default) =>
        RestoreBasketFromRecoveryAsync(token, ct);

    /// <summary>
    /// Restores a basket from a recovery token.
    /// </summary>
    Task<CrudResult<Basket>> RestoreBasketFromRecoveryAsync(string token, CancellationToken ct = default);

    /// <summary>
    /// Processes a signed one-click unsubscribe token for abandoned-cart recovery emails.
    /// </summary>
    Task<AbandonedCheckoutUnsubscribeResult> UnsubscribeAsync(string token, CancellationToken ct = default);

    /// <summary>
    /// Evaluates whether recovery or abandoned-checkout emails for the specified checkout must be
    /// suppressed due to unsubscribe status, store marketing-consent policy, live customer opt-out,
    /// or GDPR anonymization. Returns a non-null reason when suppressed, or <c>null</c> when allowed.
    /// </summary>
    Task<string?> GetEmailSuppressionReasonAsync(
        Guid abandonedCheckoutId,
        string? fallbackEmail = null,
        CancellationToken ct = default)
        => Task.FromResult<string?>(null);

    // =====================================================
    // Analytics
    // =====================================================

    /// <summary>
    /// Gets statistics for abandoned checkouts within a date range.
    /// </summary>
    Task<AbandonedCheckoutStatsDto> GetStatsAsync(
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default);

    // =====================================================
    // Background Job Support
    // =====================================================

    /// <summary>
    /// Detects and marks checkouts as abandoned based on inactivity threshold.
    /// </summary>
    Task DetectAbandonedCheckoutsAsync(TimeSpan abandonmentThreshold, CancellationToken ct = default);

    /// <summary>
    /// Sends scheduled recovery emails based on configured timing.
    /// </summary>
    Task SendScheduledRecoveryEmailsAsync(CancellationToken ct = default);

    /// <summary>
    /// Expires old recovery tokens past the expiry threshold.
    /// </summary>
    Task ExpireOldRecoveriesAsync(TimeSpan expiryThreshold, CancellationToken ct = default);

    /// <summary>
    /// Hard-deletes expired and converted abandoned checkouts older than the retention period.
    /// When the shopper unsubscribed from cart emails, the address and the opt-out stay, and the rest of the row goes.
    /// Returns the number of deleted rows.
    /// </summary>
    Task<int> PurgeFinishedCheckoutsAsync(TimeSpan retentionPeriod, CancellationToken ct = default)
        => Task.FromResult(0);
}
