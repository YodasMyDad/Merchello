using System.Globalization;
using Umbraco.Cms.Core.Models.Membership.Permissions;

namespace Merchello.Core.Authorization.Models;

/// <summary>
/// Native Umbraco <see cref="IGranularPermission"/> storing per-user-group refund cap policy
/// in <c>umbracoUserGroup2GranularPermission</c> with <c>UniqueId = NULL</c> (no node FK).
/// </summary>
public sealed class MerchelloRefundCapGranularPermission : IGranularPermission
{
    /// <summary>
    /// Context discriminator persisted in <c>umbracoUserGroup2GranularPermission.context</c>.
    /// </summary>
    public const string ContextType = "MerchelloRefundCap";

    /// <summary>
    /// Token value representing an unlimited refund cap.
    /// </summary>
    public const string UnlimitedToken = "unlimited";

    private const string CapPrefix = "cap:";
    private const string PerInvoiceSuffix = "|invoice";

    /// <inheritdoc />
    public string Context => ContextType;

    /// <inheritdoc />
    public Guid? Key => null;

    /// <inheritdoc />
    public required string Permission { get; set; }

    /// <summary>
    /// Formats a refund cap specification into its persisted permission token.
    /// </summary>
    public static string FormatPermission(bool isUnlimited, decimal? maxRefundAmount, bool enforcePerInvoiceCumulative)
    {
        if (isUnlimited || !maxRefundAmount.HasValue)
        {
            return UnlimitedToken;
        }

        var sanitized = Math.Max(0m, maxRefundAmount.Value);
        var formattedAmount = sanitized.ToString("0.####", CultureInfo.InvariantCulture);
        return enforcePerInvoiceCumulative
            ? $"{CapPrefix}{formattedAmount}{PerInvoiceSuffix}"
            : $"{CapPrefix}{formattedAmount}";
    }

    /// <summary>
    /// Parses a persisted permission token into its structured refund cap components.
    /// Returns <see langword="false"/> if the token is malformed.
    /// </summary>
    public static bool TryParsePermission(
        string? permission,
        out bool isUnlimited,
        out decimal? maxRefundAmount,
        out bool enforcePerInvoiceCumulative)
    {
        isUnlimited = true;
        maxRefundAmount = null;
        enforcePerInvoiceCumulative = false;

        if (string.IsNullOrWhiteSpace(permission))
        {
            return false;
        }

        var trimmed = permission.Trim();
        if (string.Equals(trimmed, UnlimitedToken, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!trimmed.StartsWith(CapPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var body = trimmed[CapPrefix.Length..];
        var perInvoice = false;
        if (body.EndsWith(PerInvoiceSuffix, StringComparison.OrdinalIgnoreCase))
        {
            perInvoice = true;
            body = body[..^PerInvoiceSuffix.Length];
        }

        if (!decimal.TryParse(body, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) || parsed < 0m)
        {
            return false;
        }

        isUnlimited = false;
        maxRefundAmount = parsed;
        enforcePerInvoiceCumulative = perInvoice;
        return true;
    }

    private bool Equals(MerchelloRefundCapGranularPermission other) =>
        string.Equals(Context, other.Context, StringComparison.Ordinal) &&
        string.Equals(Permission, other.Permission, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) =>
        ReferenceEquals(this, obj) || (obj is MerchelloRefundCapGranularPermission other && Equals(other));

    public override int GetHashCode() =>
        HashCode.Combine(Context, Permission?.ToLowerInvariant());
}
