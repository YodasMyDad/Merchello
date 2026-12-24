using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="StageProductImportTool"/>.
/// </summary>
public sealed record StageProductImportArgs(
    [property: Description("Raw UTF-8 CSV content (Shopify or Merchello Extended CSV format, max 500 rows / 5 MB) OR JSON array string of structured product objects.")]
    string? CsvText = null,
    [property: Description("Optional JSON string containing an array of structured product objects (mutually exclusive with CsvText). For existing products, leave out every field that must stay as it is; null or an empty string asks to clear it.")]
    string? ProductsJson = null,
    [property: Description("Entity type to stage: 'Products' or 'Inventory'. Defaults to 'Products'.")]
    string EntityType = "Products",
    [property: Description("Optional filename label (e.g. 'catalog-import.csv').")]
    string? FileName = null,
    [property: Description("Optional source adapter alias ('shopify-csv' or 'merchello-extended-csv').")]
    string? SourceAdapterAlias = null,
    [property: Description("Optional default warehouse GUID for imported inventory.")]
    Guid? DefaultWarehouseId = null,
    [property: Description("Optional default tax group GUID for imported products.")]
    Guid? DefaultTaxGroupId = null,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
