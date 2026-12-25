using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Localization.Services;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Accounting.Extensions;

/// <summary>
/// Extension methods for line item display formatting.
/// Provides centralized methods for formatting product names with options.
/// </summary>
public static class LineItemDisplayExtensions
{
    /// <summary>
    /// Gets the product root name from ExtendedData, falling back to the line item name.
    /// </summary>
    public static string GetProductRootName(this LineItem lineItem)
    {
        if (lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.ProductRootName, out var value))
        {
            var rootName = value.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(rootName))
            {
                return rootName;
            }
        }

        // Fall back to the line item name for backward compatibility
        return lineItem.Name ?? "";
    }

    /// <summary>
    /// Gets the selected options from ExtendedData.
    /// </summary>
    public static List<SelectedOption> GetSelectedOptions(this LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SelectedOptions, out var value))
        {
            return [];
        }

        try
        {
            var json = value.UnwrapJsonElement()?.ToString();

            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<SelectedOption>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Formats selected options as separate lines (e.g., "Color: Grey\nSize: S").
    /// </summary>
    public static string FormatOptionsMultiLine(this List<SelectedOption> options)
    {
        if (options.Count == 0)
        {
            return "";
        }

        return string.Join("\n", options.Select(o => $"{o.OptionName}: {o.ValueName}"));
    }

    /// <summary>
    /// Formats selected options as comma-separated (e.g., "Color: Grey, Size: S").
    /// </summary>
    public static string FormatOptionsCommaSeparated(this List<SelectedOption> options)
    {
        if (options.Count == 0)
        {
            return "";
        }

        return string.Join(", ", options.Select(o => $"{o.OptionName}: {o.ValueName}"));
    }

    /// <summary>
    /// Gets the full display name including root name and options (multi-line format).
    /// </summary>
    public static string GetFullDisplayName(this LineItem lineItem)
    {
        var rootName = lineItem.GetProductRootName();
        var options = lineItem.GetSelectedOptions();

        if (options.Count == 0)
        {
            return rootName;
        }

        return $"{rootName}\n{options.FormatOptionsMultiLine()}";
    }

    /// <summary>
    /// Gets the name of the product and the variant on one line (e.g., "Premium V-Neck — S-Grey"), for places that keep or show
    /// only one name.
    /// </summary>
    public static string GetNameWithVariant(this LineItem lineItem) =>
        ProductDisplayName.Combine(lineItem.GetProductRootName(), lineItem.Name) ?? "";

    /// <summary>
    /// Returns true if the line item ExtendedData flags this item as backordered.
    /// </summary>
    public static bool GetIsBackorder(this LineItem lineItem) =>
        ReadExtendedBool(lineItem.ExtendedData, Constants.ExtendedDataKeys.IsBackorder);

    /// <summary>
    /// Returns true if the line item ExtendedData flags this item as a pre-order.
    /// </summary>
    public static bool GetIsPreOrder(this LineItem lineItem) =>
        ReadExtendedBool(lineItem.ExtendedData, Constants.ExtendedDataKeys.IsPreOrder);

    /// <summary>
    /// Returns the UTC expected release date from line item ExtendedData, if set.
    /// </summary>
    public static DateTime? GetExpectedReleaseDateUtc(this LineItem lineItem) =>
        ReadExtendedUtcDate(lineItem.ExtendedData, Constants.ExtendedDataKeys.ExpectedReleaseDateUtc);

    /// <summary>
    /// Formats a customer-facing backorder or pre-order note (including expected release date when set)
    /// from line item <see cref="LineItem.ExtendedData"/>. Returns null if the line item is neither backordered nor a pre-order.
    /// </summary>
    public static string? GetBackorderOrPreOrderNote(this LineItem lineItem) =>
        lineItem.GetBackorderOrPreOrderNote(culture: null, localizedStrings: null);

    /// <summary>
    /// Formats a localized, culture-aware customer-facing backorder or pre-order note
    /// from line item <see cref="LineItem.ExtendedData"/>.
    /// </summary>
    public static string? GetBackorderOrPreOrderNote(
        this LineItem lineItem,
        CultureInfo? culture,
        IReadOnlyDictionary<string, string>? localizedStrings = null)
    {
        var isPreOrder = lineItem.GetIsPreOrder();
        var isBackorder = lineItem.GetIsBackorder();
        var releaseDate = lineItem.GetExpectedReleaseDateUtc();

        if (!isPreOrder && !isBackorder)
        {
            return null;
        }

        var effectiveCulture = culture ?? CultureInfo.InvariantCulture;
        var strings = localizedStrings ??
            (culture != null && !culture.Equals(CultureInfo.InvariantCulture)
                ? CheckoutLocalizationService.GetEmbeddedStringsForCulture(culture.Name)
                : null);

        string Lookup(string key, string fallback) =>
            strings != null && strings.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val)
                ? val
                : fallback;

        var formattedDate = releaseDate.HasValue
            ? FormatUtcReleaseDate(releaseDate.Value, effectiveCulture)
            : null;

        if (isPreOrder)
        {
            return formattedDate != null
                ? string.Format(effectiveCulture, Lookup("checkout.preOrderExpected", "Pre-Order — Expected {0}"), formattedDate)
                : Lookup("checkout.preOrder", "Pre-Order");
        }

        return formattedDate != null
            ? string.Format(effectiveCulture, Lookup("checkout.backorderExpected", "Backorder — Expected {0}"), formattedDate)
            : Lookup("checkout.backorderShipsWhenArrives", "Backorder — Ships when stock arrives");
    }

    internal static string FormatUtcReleaseDate(DateTime utcDate, CultureInfo culture)
    {
        var utc = utcDate.Kind == DateTimeKind.Utc ? utcDate : DateTime.SpecifyKind(utcDate, DateTimeKind.Utc);
        var isEnglishOrInvariant = culture.Equals(CultureInfo.InvariantCulture) ||
            string.Equals(culture.TwoLetterISOLanguageName, "en", StringComparison.OrdinalIgnoreCase);
        return isEnglishOrInvariant
            ? utc.ToString("MMM d, yyyy", culture)
            : utc.ToString("d", culture);
    }

    internal static CultureInfo ResolveCultureOrInvariant(string? cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName))
        {
            return CultureInfo.InvariantCulture;
        }

        try
        {
            return CultureInfo.GetCultureInfo(cultureName.Trim().Replace('_', '-'));
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }

    private static bool ReadExtendedBool(Dictionary<string, object>? extendedData, string key)
    {
        if (extendedData == null || !extendedData.TryGetValue(key, out var raw) || raw == null)
        {
            return false;
        }

        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped is bool b)
        {
            return b;
        }

        return bool.TryParse(unwrapped?.ToString(), out var parsed) && parsed;
    }

    private static DateTime? ReadExtendedUtcDate(Dictionary<string, object>? extendedData, string key)
    {
        if (extendedData == null || !extendedData.TryGetValue(key, out var raw) || raw == null)
        {
            return null;
        }

        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped is DateTime dt)
        {
            return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        }

        var text = unwrapped?.ToString();
        if (!string.IsNullOrWhiteSpace(text) &&
            DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed;
        }

        return null;
    }
}
