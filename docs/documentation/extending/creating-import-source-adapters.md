---
title: Creating Custom DataSync Source Adapters
description: Implement IImportSourceAdapter to add custom CSV format detection, column mapping suggestions, or live API pulls (WooCommerce, Magento, ERP) to Merchello's Universal DataSync engine.
---

# Creating Custom DataSync Source Adapters

<p class="merch-lead">
  Implement <code>IImportSourceAdapter</code> to teach Merchello's <strong>Store Migration Studio &amp; DataSync</strong> how to auto-detect custom CSV formats (WooCommerce, Magento, BigCommerce, supplier ERP feeds), suggest field mappings, or pull records directly from an external API.
</p>

## Built-In Adapters & Entity Processors

Merchello's Universal DataSync engine supports **6 entity types** (`DataSyncEntityType`: `Products`, `Inventory`, `Customers`, `Orders`, `Shipping`, `Reviews`), backed by **5 built-in `IImportSourceAdapter`s** and **6 built-in `IDataSyncEntityProcessor`s**:

- **Built-in source adapters (5):** `GenericCsvSourceAdapter` (fallback CSV), `ShopifyCsvSourceAdapter` (Shopify 2025/2026 native CSV), `MerchelloExtendedCsvSourceAdapter` (full Merchello schema), `ShopifyAdminApiSourceAdapter` (live Shopify Admin GraphQL pull), and `ReviewsCsvSourceAdapter` (`reviews-csv` — Judge.me, REVIEWS.io, Feefo, Trustpilot, Yotpo, and Merchello Reviews CSV, explicitly leaving raw IP headers unmapped).
- **Built-in entity processors (6):** `ProductDataSyncProcessor`, `InventoryDataSyncProcessor`, `CustomerDataSyncProcessor`, `OrderDataSyncProcessor`, `ShippingDataSyncProcessor`, and `ReviewDataSyncProcessor`.

## `IImportSourceAdapter` Contract

[`IImportSourceAdapter`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/DataSync/Adapters/Interfaces/IImportSourceAdapter.cs) is auto-discovered by [`ExtensionManager`](extension-manager.md)—no manual DI registration is required (pass `[typeof(MyAdapter).Assembly]` to `AddMerchello(...)` if it lives in a separate class library).

| Member | Purpose |
| --- | --- |
| `string Alias` | Unique kebab-case identifier (e.g., `"woocommerce-csv"`). |
| `string DisplayName` | Human-friendly name shown in **Import & Export**. |
| `string Description` | Short summary of the supported format/platform. |
| `IReadOnlyList<DataSyncEntityType> SupportedEntities` | Entities handled (`Products`, `Inventory`, `Customers`, `Orders`, `Shipping`, `Reviews`). |
| `bool SupportsApiPull` | Set `true` if `PullFromApiAsync` is implemented. |
| `bool SupportsExport` | Set `true` if this adapter's schema is available for exports. |
| `bool CanDetect(headers, out detectedEntityType, out confidence)` | Inspects uploaded CSV headers and returns `true` with confidence `0.0–1.0`. |
| `List<DataSyncColumnMappingDto> SuggestMappings(entityType, headers, sampleRows)` | Maps source column headers onto canonical Merchello target fields. |
| `Task<DataSyncTableDocument?> PullFromApiAsync(request, ct)` | Optional live API pull returning a normalized `DataSyncTableDocument`. |

## Example: Custom WooCommerce Product CSV Adapter

```csharp
using Merchello.Core.DataSync.Adapters.Interfaces;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;

namespace MyStore.DataSync;

public sealed class WooCommerceCsvSourceAdapter : IImportSourceAdapter
{
    public string Alias => "woocommerce-csv";
    public string DisplayName => "WooCommerce CSV";
    public string Description => "Detects and maps standard WooCommerce product CSV exports.";

    public IReadOnlyList<DataSyncEntityType> SupportedEntities =>
    [
        DataSyncEntityType.Products,
        DataSyncEntityType.Inventory
    ];

    public bool SupportsApiPull => false;
    public bool SupportsExport => false;

    public bool CanDetect(
        IReadOnlyList<string> headers,
        out DataSyncEntityType? detectedEntityType,
        out double confidence)
    {
        var set = new HashSet<string>(headers, StringComparer.OrdinalIgnoreCase);

        if (set.Contains("SKU") && set.Contains("Regular price") && set.Contains("In stock?"))
        {
            detectedEntityType = DataSyncEntityType.Products;
            confidence = 0.92;
            return true;
        }

        detectedEntityType = null;
        confidence = 0;
        return false;
    }

    public List<DataSyncColumnMappingDto> SuggestMappings(
        DataSyncEntityType entityType,
        IReadOnlyList<string> headers,
        IReadOnlyList<DataSyncTableRow> sampleRows)
    {
        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = "Title",
            ["SKU"] = "Variant SKU",
            ["Regular price"] = "Variant Price",
            ["Sale price"] = "Variant Compare At Price",
            ["Description"] = "Body (HTML)",
            ["Categories"] = "Product Category",
            ["Images"] = "Image Src",
            ["Stock"] = "Variant Inventory Qty"
        };

        List<DataSyncColumnMappingDto> suggestions = [];
        foreach (var header in headers)
        {
            if (map.TryGetValue(header, out var targetField))
            {
                suggestions.Add(new DataSyncColumnMappingDto
                {
                    SourceColumn = header,
                    TargetField = targetField
                });
            }
        }

        return suggestions;
    }

    public Task<DataSyncTableDocument?> PullFromApiAsync(
        ShopifyGraphQlPullRequestDto request,
        CancellationToken cancellationToken = default)
        => Task.FromResult<DataSyncTableDocument?>(null);
}
```

## Security Best Practices for API Pull Adapters

- **SSRF Validation:** Always validate user-supplied domains/URLs with `UrlSecurityValidator.TryValidatePublicHttpUrl` before issuing outbound HTTP requests, and configure named `HttpClient`s with `AllowAutoRedirect = false`.
- **Never Persist Secrets:** Treat API access tokens supplied in pull requests as transient in-memory credentials; never write them to `DataSyncSession`, `DataSyncRun`, or logs.
- **Keep `CanDetect` Deterministic:** Return a high confidence (`>= 0.85`) only when platform-distinctive headers match so `GenericCsvSourceAdapter` remains the clean fallback.

## Related Guides

- [DataSync: Import, Export & Shopify Migration](../products/product-import-export.md)
- [Extension Manager](extension-manager.md)
