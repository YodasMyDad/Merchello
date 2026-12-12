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
    public static string FormatPermission(bool isUnlimited, decimal? maxRefundAmount, bool enforcePerInvoiceCumulative) =>
        FormatPermission(isUnlimited, maxRefundAmount, enforcePerInvoiceCumulative, currencyCode: null);

    /// <summary>
    /// Formats a refund cap specification (optionally bound to an ISO 4217 currency code) into its persisted permission token.
    /// </summary>
    public static string FormatPermission(
        bool isUnlimited,
        decimal? maxRefundAmount,
        bool enforcePerInvoiceCumulative,
        string? currencyCode)
    {
        if (isUnlimited || !maxRefundAmount.HasValue)
        {
            return UnlimitedToken;
        }

        var sanitized = Math.Max(0m, maxRefundAmount.Value);
        var formattedAmount = sanitized.ToString("0.####", CultureInfo.InvariantCulture);
        var normalizedCurrency = NormalizeCurrencyCode(currencyCode);
        var currencyPart = normalizedCurrency != null ? $"@{normalizedCurrency}" : string.Empty;
        return enforcePerInvoiceCumulative
            ? $"{CapPrefix}{formattedAmount}{currencyPart}{PerInvoiceSuffix}"
            : $"{CapPrefix}{formattedAmount}{currencyPart}";
    }

    /// <summary>
    /// Parses a persisted permission token into its structured refund cap components.
    /// Returns <see langword="false"/> if the token is malformed.
    /// </summary>
    public static bool TryParsePermission(
        string? permission,
        out bool isUnlimited,
        out decimal? maxRefundAmount,
        out bool enforcePerInvoiceCumulative) =>
        TryParsePermission(permission, out isUnlimited, out maxRefundAmount, out enforcePerInvoiceCumulative, out _);

    /// <summary>
    /// Parses a persisted permission token (including optional currency qualifier) into its structured refund cap components.
    /// Supports <c>cap:100</c>, <c>cap:100|invoice</c>, <c>cap:100@USD</c>, <c>cap:100@USD|invoice</c>,
    /// and key-value <c>cap=100;currency=USD;cumulative=1</c> formats.
    /// Returns <see langword="false"/> if the token is malformed.
    /// </summary>
    public static bool TryParsePermission(
        string? permission,
        out bool isUnlimited,
        out decimal? maxRefundAmount,
        out bool enforcePerInvoiceCumulative,
        out string? currencyCode)
    {
        isUnlimited = true;
        maxRefundAmount = null;
        enforcePerInvoiceCumulative = false;
        currencyCode = null;

        if (string.IsNullOrWhiteSpace(permission))
        {
            return false;
        }

        var trimmed = permission.Trim();
        if (string.Equals(trimmed, UnlimitedToken, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Key-value format: cap=100;currency=USD;cumulative=1
        if (trimmed.StartsWith("cap=", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseKeyValuePermission(trimmed, out isUnlimited, out maxRefundAmount, out enforcePerInvoiceCumulative, out currencyCode);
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

        string? parsedCurrency = null;
        var atIndex = body.IndexOf('@');
        if (atIndex >= 0)
        {
            var rawCurrency = body[(atIndex + 1)..];
            parsedCurrency = NormalizeCurrencyCode(rawCurrency);
            if (parsedCurrency == null)
            {
                return false;
            }

            body = body[..atIndex];
        }

        if (!decimal.TryParse(body, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) || parsed < 0m)
        {
            return false;
        }

        isUnlimited = false;
        maxRefundAmount = parsed;
        enforcePerInvoiceCumulative = perInvoice;
        currencyCode = parsedCurrency;
        return true;
    }

    private static bool TryParseKeyValuePermission(
        string trimmed,
        out bool isUnlimited,
        out decimal? maxRefundAmount,
        out bool enforcePerInvoiceCumulative,
        out string? currencyCode)
    {
        isUnlimited = true;
        maxRefundAmount = null;
        enforcePerInvoiceCumulative = false;
        currencyCode = null;

        decimal? parsedCap = null;
        string? parsedCurrency = null;
        var perInvoice = false;

        var segments = trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var segment in segments)
        {
            var eq = segment.IndexOf('=');
            if (eq <= 0 || eq == segment.Length - 1)
            {
                return false;
            }

            var key = segment[..eq].Trim();
            var value = segment[(eq + 1)..].Trim();

            if (string.Equals(key, "cap", StringComparison.OrdinalIgnoreCase))
            {
                if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) || parsed < 0m)
                {
                    return false;
                }
                parsedCap = parsed;
            }
            else if (string.Equals(key, "currency", StringComparison.OrdinalIgnoreCase))
            {
                parsedCurrency = NormalizeCurrencyCode(value);
                if (parsedCurrency == null)
                {
                    return false;
                }
            }
            else if (string.Equals(key, "cumulative", StringComparison.OrdinalIgnoreCase))
            {
                if (value is "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
                {
                    perInvoice = true;
                }
                else if (value is "0" || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
                {
                    perInvoice = false;
                }
                else
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
        }

        if (!parsedCap.HasValue)
        {
            return false;
        }

        isUnlimited = false;
        maxRefundAmount = parsedCap.Value;
        enforcePerInvoiceCumulative = perInvoice;
        currencyCode = parsedCurrency;
        return true;
    }

    private static string? NormalizeCurrencyCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var candidate = raw.Trim().ToUpperInvariant();
        return candidate.Length == 3 && candidate.All(char.IsAsciiLetter)
            ? candidate
            : null;
    }

    private bool Equals(MerchelloRefundCapGranularPermission other) =>
        string.Equals(Context, other.Context, StringComparison.Ordinal) &&
        string.Equals(Permission, other.Permission, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) =>
        ReferenceEquals(this, obj) || (obj is MerchelloRefundCapGranularPermission other && Equals(other));

    public override int GetHashCode() =>
        HashCode.Combine(Context, Permission?.ToLowerInvariant());
}
