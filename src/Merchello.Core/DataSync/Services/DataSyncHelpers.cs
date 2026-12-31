using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.DataSync.Services;

public static partial class DataSyncHelpers
{
    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled)]
    private static partial Regex SimpleEmailRegex();

    [GeneratedRegex(@"[^a-z0-9]+", RegexOptions.Compiled)]
    private static partial Regex NonAlphaNumericRegex();

    public static bool IsValidEmail(string? email) =>
        !string.IsNullOrWhiteSpace(email) && SimpleEmailRegex().IsMatch(email.Trim());

    public static string GetSeverityLabel(DataSyncIssueSeverity severity) =>
        severity switch
        {
            DataSyncIssueSeverity.Error => "Error",
            DataSyncIssueSeverity.Warning => "Warning",
            _ => "Info"
        };

    public static string GetSeverityCssClass(DataSyncIssueSeverity severity) =>
        severity switch
        {
            DataSyncIssueSeverity.Error => "danger",
            DataSyncIssueSeverity.Warning => "warning",
            _ => "info"
        };

    public static string GetRunStatusLabel(DataSyncRunStatus status) =>
        status switch
        {
            DataSyncRunStatus.Queued => "Queued",
            DataSyncRunStatus.Running => "Running",
            DataSyncRunStatus.Completed => "Completed",
            DataSyncRunStatus.CompletedWithErrors => "Completed with warnings/errors",
            DataSyncRunStatus.Failed => "Failed",
            DataSyncRunStatus.Cancelled => "Cancelled",
            DataSyncRunStatus.Reverted => "Reverted",
            _ => status.ToString()
        };

    public static string GetRunStatusCssClass(DataSyncRunStatus status) =>
        status switch
        {
            DataSyncRunStatus.Completed => "positive",
            DataSyncRunStatus.CompletedWithErrors => "warning",
            DataSyncRunStatus.Failed => "danger",
            DataSyncRunStatus.Running => "info",
            DataSyncRunStatus.Queued => "default",
            DataSyncRunStatus.Cancelled => "default",
            DataSyncRunStatus.Reverted => "default",
            _ => "default"
        };

    public static string BuildTargetProductUrl(string handle, DataSyncImportOptionsDto options)
    {
        var normalizedHandle = handle.Trim().Trim('/');
        if (options.UrlMode == DataSyncUrlMode.PreserveSourcePrefix)
        {
            var prefix = (options.UrlPrefix ?? "products").Trim().Trim('/');
            if (!string.IsNullOrEmpty(prefix))
            {
                return $"{prefix}/{normalizedHandle}";
            }
        }

        return normalizedHandle;
    }

    [Obsolete("Does not know whether the prices of the store include tax. The import does not use it any more.")]
    public static decimal ConvertPriceToNetIfNeeded(
        decimal sourcePrice,
        decimal taxRatePercent,
        DataSyncImportOptionsDto options,
        ICurrencyService currencyService,
        string currencyCode)
    {
        if (options.TaxPriceMode == DataSyncTaxPriceMode.GrossIncludingTax && taxRatePercent > 0m)
        {
            var net = sourcePrice / (1m + (taxRatePercent / 100m));
            return currencyService.Round(net, currencyCode);
        }

        return currencyService.Round(sourcePrice, currencyCode);
    }

    /// <summary>
    /// How a price in the file becomes a price of the store. Null when it is stored as it is: both have the same kind of
    /// prices, nobody said what kind the file has, or the product has no tax.
    /// </summary>
    internal static Func<decimal, decimal>? GetPriceConversion(
        DataSyncTaxPriceMode fileMode,
        bool storePricesIncludeTax,
        decimal taxRatePercent,
        Func<decimal, decimal> round)
    {
        var factor = 1m + (taxRatePercent / 100m);
        return (fileMode, storePricesIncludeTax) switch
        {
            _ when taxRatePercent <= 0m => null,
            (DataSyncTaxPriceMode.GrossIncludingTax, false) => price => round(price / factor),
            (DataSyncTaxPriceMode.NetExcludingTax, true) => price => round(price * factor),
            _ => null
        };
    }

    /// <summary>
    /// Applies what a file changes to the live stock, so units sold or received since stay counted.
    /// </summary>
    public static int AddStockDifference(int liveStock, int stockInFile, int newStock) =>
        (int)Math.Clamp((long)liveStock + newStock - stockInFile, 0, int.MaxValue);

    /// <summary>
    /// Shopify writes "not stocked" instead of a quantity when a location does not carry an item.
    /// </summary>
    public static bool IsNotStockedMarker(DataSyncEntityType entityType, string? value) =>
        entityType == DataSyncEntityType.Inventory &&
        string.Equals(value?.Trim(), "not stocked", StringComparison.OrdinalIgnoreCase);

    public static string SynthesizeMissingEmail(string? externalId, string? phone, string? firstName, string? lastName, int rowNumber)
    {
        var seed = !string.IsNullOrWhiteSpace(externalId)
            ? externalId.Trim()
            : !string.IsNullOrWhiteSpace(phone)
                ? phone.Trim()
                : $"{firstName}-{lastName}-row-{rowNumber}";

        var clean = NonAlphaNumericRegex().Replace(seed.ToLowerInvariant(), string.Empty);
        if (string.IsNullOrWhiteSpace(clean))
        {
            clean = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"row:{rowNumber}")))[..10].ToLowerInvariant();
        }
        else if (clean.Length > 24)
        {
            clean = clean[..24];
        }

        return $"no-email-{clean}@imported.local";
    }

    public static string NormalizeCatalogLookupKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return NonAlphaNumericRegex().Replace(value.Trim().ToLowerInvariant(), string.Empty);
    }

    public static string MapShopifyChannelDisplayName(string? rawSource)
    {
        if (string.IsNullOrWhiteSpace(rawSource))
        {
            return "Online Store";
        }

        return rawSource.Trim().ToLowerInvariant() switch
        {
            "web" => "Online Store",
            "pos" => "Point of Sale",
            "shopify_draft_order" => "Draft Order",
            "iphone" or "android" => "Mobile App",
            "shop_app" or "3890849" => "Shop / Social Channel",
            _ when rawSource.All(char.IsDigit) => $"Sales Channel ({rawSource})",
            _ => rawSource.Trim()
        };
    }

    public static decimal ConvertWeightToKg(decimal? rawWeight, string? unit)
    {
        if (!rawWeight.HasValue || rawWeight.Value <= 0m)
        {
            return 0m;
        }

        var normalizedUnit = (unit ?? "g").Trim().ToLowerInvariant();
        return normalizedUnit switch
        {
            "kg" or "kilograms" => Math.Round(rawWeight.Value, 4, MidpointRounding.AwayFromZero),
            "lb" or "lbs" or "pounds" => Math.Round(rawWeight.Value * 0.45359237m, 4, MidpointRounding.AwayFromZero),
            "oz" or "ounces" => Math.Round(rawWeight.Value * 0.028349523m, 4, MidpointRounding.AwayFromZero),
            _ => Math.Round(rawWeight.Value / 1000m, 4, MidpointRounding.AwayFromZero)
        };
    }

    public static decimal? ConvertDimensionToCm(decimal? rawValue, string? unit)
    {
        if (!rawValue.HasValue || rawValue.Value <= 0m)
        {
            return null;
        }

        var normalizedUnit = (unit ?? "cm").Trim().ToLowerInvariant();
        return normalizedUnit switch
        {
            "in" or "inch" or "inches" => Math.Round(rawValue.Value * 2.54m, 2, MidpointRounding.AwayFromZero),
            "mm" or "millimeters" => Math.Round(rawValue.Value / 10m, 2, MidpointRounding.AwayFromZero),
            "m" or "meters" => Math.Round(rawValue.Value * 100m, 2, MidpointRounding.AwayFromZero),
            _ => Math.Round(rawValue.Value, 2, MidpointRounding.AwayFromZero)
        };
    }

    public static bool IsDefaultPlaceholderOption(string? optionName, string? optionValue) =>
        string.Equals(optionName?.Trim(), "Title", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(optionValue?.Trim(), "Default Title", StringComparison.OrdinalIgnoreCase);

    public static bool IsSlugLikeOptionValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        // Matches Shopify category-metafield slugs like "a-1", "a-2", "white", "royal-blue"
        return trimmed.All(c => char.IsLower(c) || char.IsDigit(c) || c == '-') &&
               trimmed.Any(char.IsLetter) &&
               (trimmed.Contains('-') || trimmed.Length >= 3);
    }

    public static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength];
    }

    public static string FormatInvariantDecimal(decimal value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);
}
