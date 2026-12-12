using Umbraco.Cms.Api.Management.ViewModels.UserGroup.Permissions;

namespace Merchello.Authorization.Models;

/// <summary>
/// Management API presentation model for Merchello's native Umbraco granular refund cap permission.
/// Auto-discovered by Umbraco's <c>UmbracoJsonTypeInfoResolver</c> via <see cref="IPermissionPresentationModel"/>.
/// </summary>
public sealed class MerchelloRefundCapPermissionPresentationModel : IPermissionPresentationModel
{
    /// <summary>
    /// When <see langword="true"/>, users in this group have no monetary ceiling on refunds.
    /// </summary>
    public bool IsUnlimited { get; set; } = true;

    /// <summary>
    /// Maximum refund amount in canonical store currency when <see cref="IsUnlimited"/> is <see langword="false"/>.
    /// </summary>
    public decimal? MaxRefundAmount { get; set; }

    /// <summary>
    /// When <see langword="true"/>, <see cref="MaxRefundAmount"/> is enforced cumulatively across
    /// all refunds on the same invoice to prevent split-refund circumvention.
    /// </summary>
    public bool EnforcePerInvoiceCumulative { get; set; }

    /// <summary>
    /// Optional ISO 4217 currency code that <see cref="MaxRefundAmount"/> is denominated in (persisted as
    /// <c>cap:10000@JPY</c>). <see langword="null"/> means the installation's default store currency.
    /// </summary>
    public string? CurrencyCode { get; set; }

    /// <inheritdoc />
    public ISet<string> Verbs { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}
