using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Providers.Models;

/// <summary>
/// Standardized result from provider-side subscription lifecycle operations (create, cancel, pause, resume, quantity update, fetch).
/// </summary>
public class ProviderSubscriptionResult
{
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ProviderSubscriptionId { get; init; }
    public string? ProviderCustomerId { get; init; }
    public string? ProviderPlanId { get; init; }
    public SubscriptionStatus Status { get; init; } = SubscriptionStatus.Active;
    public DateTime? CurrentPeriodStartUtc { get; init; }
    public DateTime? CurrentPeriodEndUtc { get; init; }
    public DateTime? NextBillingDateUtc { get; init; }
    public DateTime? TrialEndsAtUtc { get; init; }
    public bool CancelAtPeriodEnd { get; init; }
    public string? ApprovalRedirectUrl { get; init; }

    /// <summary>
    /// What the provider charges for each renewal in full, for all items. Null when it does not say.
    /// </summary>
    public decimal? RenewalTotal { get; init; }

    /// <summary>
    /// Whether the provider gave no clear answer, so that the request may have been carried out.
    /// </summary>
    public bool IsOutcomeUnknown { get; init; }

    public static ProviderSubscriptionResult Succeeded(
        string providerSubscriptionId,
        SubscriptionStatus status = SubscriptionStatus.Active,
        string? providerCustomerId = null,
        string? providerPlanId = null,
        DateTime? currentPeriodStartUtc = null,
        DateTime? currentPeriodEndUtc = null,
        DateTime? nextBillingDateUtc = null,
        DateTime? trialEndsAtUtc = null,
        bool cancelAtPeriodEnd = false,
        string? approvalRedirectUrl = null) =>
        new()
        {
            Success = true,
            ProviderSubscriptionId = providerSubscriptionId,
            ProviderCustomerId = providerCustomerId,
            ProviderPlanId = providerPlanId,
            Status = status,
            CurrentPeriodStartUtc = currentPeriodStartUtc,
            CurrentPeriodEndUtc = currentPeriodEndUtc,
            NextBillingDateUtc = nextBillingDateUtc,
            TrialEndsAtUtc = trialEndsAtUtc,
            CancelAtPeriodEnd = cancelAtPeriodEnd,
            ApprovalRedirectUrl = approvalRedirectUrl
        };

    public static ProviderSubscriptionResult Failed(string errorMessage) =>
        new()
        {
            Success = false,
            ErrorMessage = errorMessage
        };

    /// <summary>
    /// The request may have been carried out: a timeout, a dropped connection or an error on the provider's side.
    /// </summary>
    public static ProviderSubscriptionResult Unknown(string errorMessage) =>
        new()
        {
            Success = false,
            IsOutcomeUnknown = true,
            ErrorMessage = errorMessage
        };
}
