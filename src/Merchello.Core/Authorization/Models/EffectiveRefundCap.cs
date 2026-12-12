namespace Merchello.Core.Authorization.Models;

/// <summary>
/// Aggregated effective refund capability and ceiling for a backoffice user (in store currency).
/// </summary>
public sealed record EffectiveRefundCap
{
    /// <summary>
    /// Whether the user has the <c>Merchello.Payments.Refund</c> capability at all.
    /// </summary>
    public bool CanRefund { get; init; }

    /// <summary>
    /// Whether the user can issue refunds of any amount without a monetary ceiling.
    /// </summary>
    public bool IsUnlimited { get; init; }

    /// <summary>
    /// Maximum authorized refund amount in store currency when <see cref="CanRefund"/> is
    /// <see langword="true"/> and <see cref="IsUnlimited"/> is <see langword="false"/>.
    /// </summary>
    public decimal? MaxRefundAmount { get; init; }

    /// <summary>
    /// When <see langword="true"/>, <see cref="MaxRefundAmount"/> applies cumulatively across all
    /// successful refunds on the same invoice (preventing split-refund bypass).
    /// </summary>
    public bool EnforcePerInvoiceCumulative { get; init; }

    /// <summary>
    /// Optional ISO 4217 currency code in which <see cref="MaxRefundAmount"/> is denominated.
    /// When <see langword="null"/>, the cap is denominated in the installation's default store currency.
    /// </summary>
    public string? CurrencyCode { get; init; }

    /// <summary>
    /// Optional set of per-group finite caps when a user belongs to multiple groups with distinct
    /// refund cap currencies, allowing downstream authorization to convert each candidate cap into
    /// the target invoice's store currency before taking the highest effective ceiling.
    /// </summary>
    public IReadOnlyList<EffectiveRefundCap>? GroupCaps { get; init; }

    public static EffectiveRefundCap Denied { get; } = new()
    {
        CanRefund = false,
        IsUnlimited = false,
        MaxRefundAmount = null,
        EnforcePerInvoiceCumulative = false
    };

    public static EffectiveRefundCap Unlimited { get; } = new()
    {
        CanRefund = true,
        IsUnlimited = true,
        MaxRefundAmount = null,
        EnforcePerInvoiceCumulative = false
    };
}
