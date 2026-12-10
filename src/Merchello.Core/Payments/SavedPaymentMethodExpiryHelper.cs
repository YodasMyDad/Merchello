namespace Merchello.Core.Payments;

/// <summary>
/// Single source of truth for normalizing, formatting, and evaluating saved payment method expiry dates.
/// Supports both 2-digit (0-99 -> 2000-2099) and 4-digit expiry years in UTC.
/// </summary>
public static class SavedPaymentMethodExpiryHelper
{
    /// <summary>
    /// Normalizes a 2-digit expiry year (0-99) into a 4-digit year (2000-2099).
    /// </summary>
    public static int NormalizeExpiryYear(int year)
        => year is >= 0 and < 100 ? 2000 + year : year;

    /// <summary>
    /// Formats a saved payment method expiry date as MM/YY, or returns null when missing or out of range.
    /// </summary>
    public static string? FormatExpiry(int? month, int? year)
    {
        if (!month.HasValue || !year.HasValue || month.Value is < 1 or > 12 || year.Value < 0)
        {
            return null;
        }

        var normalizedYear = NormalizeExpiryYear(year.Value);
        if (normalizedYear is < 1900 or > 9998)
        {
            return null;
        }

        return $"{month.Value:D2}/{normalizedYear % 100:D2}";
    }

    /// <summary>
    /// Returns true if the expiry date is in the past (cards expire at the end of the expiry month in UTC)
    /// or if a provided month/year is invalid. Returns false when either component is null (non-card methods).
    /// </summary>
    public static bool IsExpired(int? month, int? year, DateTime? utcNow = null)
    {
        if (!month.HasValue || !year.HasValue)
        {
            return false;
        }

        if (month.Value is < 1 or > 12 || year.Value < 0)
        {
            return true;
        }

        var normalizedYear = NormalizeExpiryYear(year.Value);
        if (normalizedYear is < 1900 or > 9998)
        {
            return true;
        }

        var now = utcNow ?? DateTime.UtcNow;
        var expiryDate = new DateTime(normalizedYear, month.Value, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
        return now >= expiryDate;
    }
}
