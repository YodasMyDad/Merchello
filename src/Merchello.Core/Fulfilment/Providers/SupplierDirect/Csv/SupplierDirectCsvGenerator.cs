using System.Globalization;
using System.Text;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;

/// <summary>
/// Generates CSV content for supplier order submissions.
/// Includes security measures against formula injection.
/// </summary>
public sealed class SupplierDirectCsvGenerator
{
    /// <summary>
    /// UTF-8 BOM bytes for Excel compatibility.
    /// </summary>
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Generates CSV content from a fulfilment order request.
    /// </summary>
    /// <param name="request">The order request to convert to CSV.</param>
    /// <param name="mapping">Optional column mapping. Uses default if not provided.</param>
    /// <returns>UTF-8 encoded CSV content (with optional BOM per mapping settings).</returns>
    public byte[] Generate(FulfilmentOrderRequest request, CsvColumnMapping? mapping = null)
    {
        mapping ??= CsvColumnMapping.Default;

        using var memoryStream = new MemoryStream();

        if (mapping.IncludeUtf8Bom)
        {
            // Write a single UTF-8 BOM for Excel compatibility (StreamWriter uses Utf8WithoutBom)
            memoryStream.Write(Utf8Bom, 0, Utf8Bom.Length);
        }

        using var writer = new StreamWriter(memoryStream, Utf8WithoutBom, leaveOpen: true);

        // Write header row
        WriteHeaderRow(writer, mapping);

        // Write data rows (one per line item)
        foreach (var lineItem in request.LineItems)
        {
            WriteDataRow(writer, request, lineItem, mapping);
        }

        writer.Flush();
        return memoryStream.ToArray();
    }

    /// <summary>
    /// Generates a deterministic file name for idempotency.
    /// Format: {OrderNumber}-{OrderId:N}.csv
    /// </summary>
    /// <param name="request">The order request.</param>
    /// <returns>A safe, deterministic file name.</returns>
    public static string GenerateFileName(FulfilmentOrderRequest request)
    {
        var safeOrderNumber = CsvSanitizer.SanitizeFileName(request.OrderNumber);
        var orderId = request.OrderId.ToString("N");
        return $"{safeOrderNumber}-{orderId}.csv";
    }

    /// <summary>
    /// Generates a CSV file name from an optional template, falling back to <see cref="GenerateFileName(FulfilmentOrderRequest)"/>
    /// when blank or invalid after sanitization.
    /// Supports placeholders: {OrderNumber}, {OrderId}, {Date}, and {Date:&lt;format&gt;}.
    /// </summary>
    /// <param name="request">The order request.</param>
    /// <param name="fileNameTemplate">Optional custom file name template.</param>
    /// <returns>A safe CSV file name ending in .csv.</returns>
    public static string GenerateFileName(FulfilmentOrderRequest request, string? fileNameTemplate)
    {
        if (string.IsNullOrWhiteSpace(fileNameTemplate))
        {
            return GenerateFileName(request);
        }

        var supplierName = request.ExtendedData.GetValueOrDefault("SupplierName")?.UnwrapJsonElement()?.ToString();
        var resolved = SupplierDirectTemplateResolver.Resolve(fileNameTemplate, request, supplierName);
        var sanitized = CsvSanitizer.SanitizeFileName(resolved).Trim().TrimEnd('.');

        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return GenerateFileName(request);
        }

        if (!sanitized.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            sanitized += ".csv";
        }
        else if (sanitized.Length == 4)
        {
            return GenerateFileName(request);
        }

        return sanitized;
    }

    /// <summary>
    /// Generates the full remote path including file name.
    /// </summary>
    /// <param name="remotePath">Base remote path.</param>
    /// <param name="request">The order request.</param>
    /// <returns>Full remote path with file name.</returns>
    public static string GenerateRemotePath(string remotePath, FulfilmentOrderRequest request)
    {
        var sanitizedPath = CsvSanitizer.SanitizeRemotePath(remotePath);
        var fileName = GenerateFileName(request);

        // Ensure proper path separator
        if (!sanitizedPath.EndsWith('/'))
        {
            sanitizedPath += '/';
        }

        return sanitizedPath + fileName;
    }

    private static void WriteHeaderRow(StreamWriter writer, CsvColumnMapping mapping)
    {
        var headers = mapping.Columns.Values.Concat(mapping.StaticColumns.Keys);
        writer.WriteLine(string.Join(",", headers.Select(header =>
            CsvSanitizer.EscapeCsvField(header, mapping.QuoteAllFields, mapping.SanitizeFormulas))));
    }

    private static void WriteDataRow(
        StreamWriter writer,
        FulfilmentOrderRequest request,
        FulfilmentLineItem lineItem,
        CsvColumnMapping mapping)
    {
        var values = new List<string>();

        // Add mapped column values
        foreach (var (fieldName, _) in mapping.Columns)
        {
            var value = GetFieldValue(fieldName, request, lineItem);
            values.Add(CsvSanitizer.EscapeCsvField(value, mapping.QuoteAllFields, mapping.SanitizeFormulas));
        }

        // Add static column values
        foreach (var (_, staticValue) in mapping.StaticColumns)
        {
            values.Add(CsvSanitizer.EscapeCsvField(staticValue, mapping.QuoteAllFields, mapping.SanitizeFormulas));
        }

        writer.WriteLine(string.Join(",", values));
    }

    private static string GetFieldValue(
        string fieldName,
        FulfilmentOrderRequest request,
        FulfilmentLineItem lineItem)
    {
        return fieldName switch
        {
            // Order fields
            "OrderNumber" => request.OrderNumber,
            "OrderDate" => (request.OrderDateUtc ?? DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "CustomerEmail" => request.CustomerEmail ?? "",
            "CustomerPhone" => request.CustomerPhone ?? "",
            "RequestedDeliveryDate" => request.RequestedDeliveryDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
            "InternalNotes" => request.InternalNotes ?? "",
            "CustomerNote" => request.CustomerNote ?? "",
            "DeliveryInstructions" => request.DeliveryInstructions ?? "",
            "IsGift" => request.IsGift ? "Yes" : "No",
            "GiftMessage" => request.IsGift ? (request.GiftMessage ?? "") : "",
            "ShippingServiceCode" => request.ShippingServiceCode ?? "",
            "CurrencyCode" => request.CurrencyCode ?? request.StoreCurrencyCode ?? "",
            "StoreCurrencyCode" => request.StoreCurrencyCode ?? "",

            // Line item fields
            "Sku" => lineItem.Sku,
            "ProductName" => lineItem.Name,
            "Quantity" => lineItem.Quantity.ToString(CultureInfo.InvariantCulture),
            "UnitPrice" => lineItem.UnitPrice.ToString("0.##", CultureInfo.InvariantCulture),
            "UnitPriceInStoreCurrency" => (lineItem.UnitPriceInStoreCurrency ?? lineItem.UnitPrice).ToString("0.##", CultureInfo.InvariantCulture),
            "Weight" => lineItem.Weight?.ToString("F2", CultureInfo.InvariantCulture) ?? "",
            "Barcode" => lineItem.Barcode ?? "",

            // Shipping address fields
            "RecipientName" => request.ShippingAddress.Name ?? "",
            "Company" => request.ShippingAddress.Company ?? "",
            "AddressOne" => request.ShippingAddress.AddressOne,
            "AddressTwo" => request.ShippingAddress.AddressTwo ?? "",
            "TownCity" => request.ShippingAddress.TownCity,
            "CountyState" => !string.IsNullOrWhiteSpace(request.ShippingAddress.CountyState)
                ? request.ShippingAddress.CountyState
                : (request.ShippingAddress.CountyStateName ?? ""),
            "CountyStateName" => !string.IsNullOrWhiteSpace(request.ShippingAddress.CountyStateName)
                ? request.ShippingAddress.CountyStateName
                : (request.ShippingAddress.CountyState ?? ""),
            "PostalCode" => request.ShippingAddress.PostalCode,
            "CountryCode" => request.ShippingAddress.CountryCode,
            "CountryName" => !string.IsNullOrWhiteSpace(request.ShippingAddress.CountryName)
                ? request.ShippingAddress.CountryName
                : request.ShippingAddress.CountryCode,
            "Phone" => request.ShippingAddress.Phone ?? "",

            // Look for custom fields in extended data
            _ => GetExtendedDataValue(fieldName, request, lineItem)
        };
    }

    private static string GetExtendedDataValue(
        string fieldName,
        FulfilmentOrderRequest request,
        FulfilmentLineItem lineItem)
    {
        // Never allow internal Supplier Direct transport metadata / credentials to be exported into CSV files
        if (string.IsNullOrWhiteSpace(fieldName) ||
            fieldName.StartsWith("SupplierDirect:", StringComparison.OrdinalIgnoreCase) ||
            fieldName.StartsWith("Fulfilment:SupplierDirect:", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        // Check line item extended data first
        if (lineItem.ExtendedData.TryGetValue(fieldName, out var lineItemValue))
        {
            return lineItemValue?.UnwrapJsonElement()?.ToString() ?? "";
        }

        // Then check order extended data
        if (request.ExtendedData.TryGetValue(fieldName, out var orderValue))
        {
            return orderValue?.UnwrapJsonElement()?.ToString() ?? "";
        }

        return "";
    }
}
