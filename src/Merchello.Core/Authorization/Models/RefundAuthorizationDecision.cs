namespace Merchello.Core.Authorization.Models;

/// <summary>
/// Outcome of evaluating a specific refund request against a user's effective refund cap.
/// </summary>
public sealed record RefundAuthorizationDecision
{
    public bool IsAllowed { get; init; }

    /// <summary>
    /// True when the refund would have been blocked under <see cref="MerchelloAuthorizationEnforcementMode.Enforce"/>
    /// but was permitted because <see cref="MerchelloAuthorizationEnforcementMode.AuditOnly"/> is active.
    /// </summary>
    public bool AllowedByAuditMode { get; init; }

    public string? DenialReason { get; init; }

    /// <summary>
    /// Requested refund amount converted to canonical store currency, when determinable.
    /// </summary>
    public decimal? RequestedAmountInStoreCurrency { get; init; }

    /// <summary>
    /// Sum of previously recorded successful refunds on the same invoice in store currency.
    /// </summary>
    public decimal ExistingRefundedInStoreCurrency { get; init; }

    public string StoreCurrencyCode { get; init; } = string.Empty;

    public string StoreCurrencySymbol { get; init; } = string.Empty;

    public EffectiveRefundCap EffectiveCap { get; init; } = EffectiveRefundCap.Denied;
}
