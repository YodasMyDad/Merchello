using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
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
            var rootName = value?.ToString();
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
    /// Formats a customer-facing backorder or pre-order note (including expected release date when set)
    /// from line item <see cref="LineItem.ExtendedData"/>. Returns null if the line item is neither backordered nor a pre-order.
    /// </summary>
    public static string? GetBackorderOrPreOrderNote(this LineItem lineItem)
    {
        var isPreOrder = ReadExtendedBool(lineItem.ExtendedData, Constants.ExtendedDataKeys.IsPreOrder);
        var isBackorder = ReadExtendedBool(lineItem.ExtendedData, Constants.ExtendedDataKeys.IsBackorder);
        var releaseDate = ReadExtendedUtcDate(lineItem.ExtendedData, Constants.ExtendedDataKeys.ExpectedReleaseDateUtc);

        if (!isPreOrder && !isBackorder)
        {
            return null;
        }

        var label = isPreOrder ? "Pre-Order" : "Backorder";
        return releaseDate.HasValue
            ? $"{label} — Expected {releaseDate.Value.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}"
            : (isPreOrder ? "Pre-Order" : "Backorder — Ships when stock arrives");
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
