using System.Globalization;
using System.Text.Json;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Products.Models;

/// <summary>
/// The <see cref="ProductRoot.ExtendedData"/> of a product read from the database. The schedule dates that a person
/// cancelled are stored in the same column but are not dictionary entries, so views, feeds, exports and copies of a
/// product never see them.
/// </summary>
internal sealed class ProductRootExtendedData : Dictionary<string, object>
{
    public ProductRootExtendedData()
    {
    }

    private ProductRootExtendedData(IDictionary<string, object> values) : base(values)
    {
    }

    public DateTime? CancelledPublishAtUtc { get; set; }

    public DateTime? CancelledUnpublishAtUtc { get; set; }

    /// <summary>
    /// Returns the product's extended data in this form, converting it first when the product was created in memory.
    /// </summary>
    public static ProductRootExtendedData For(ProductRoot productRoot)
    {
        if (productRoot.ExtendedData is ProductRootExtendedData existing)
        {
            return existing;
        }

        var converted = new ProductRootExtendedData(productRoot.ExtendedData ?? []);
        productRoot.ExtendedData = converted;
        return converted;
    }

    public static string Serialize(Dictionary<string, object>? data)
    {
        var stored = new Dictionary<string, object>(data ?? []);
        if (data is ProductRootExtendedData own)
        {
            Store(stored, Constants.ExtendedDataKeys.CancelledPublishAtUtc, own.CancelledPublishAtUtc);
            Store(stored, Constants.ExtendedDataKeys.CancelledUnpublishAtUtc, own.CancelledUnpublishAtUtc);
        }

        return JsonSerializer.Serialize(stored);
    }

    public static Dictionary<string, object> Deserialize(string? json)
    {
        var data = string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize<ProductRootExtendedData>(json) ?? [];
        data.CancelledPublishAtUtc = Take(data, Constants.ExtendedDataKeys.CancelledPublishAtUtc);
        data.CancelledUnpublishAtUtc = Take(data, Constants.ExtendedDataKeys.CancelledUnpublishAtUtc);
        return data;
    }

    private static void Store(Dictionary<string, object> stored, string key, DateTime? value)
    {
        if (value.HasValue)
        {
            stored[key] = value.Value.ToString("O", CultureInfo.InvariantCulture);
        }
    }

    private static DateTime? Take(ProductRootExtendedData data, string key) =>
        data.Remove(key, out var value) &&
        DateTime.TryParse(
            value.UnwrapJsonElement()?.ToString(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
}
