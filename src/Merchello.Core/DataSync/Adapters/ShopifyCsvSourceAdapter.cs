using Merchello.Core.DataSync.Adapters.Interfaces;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Processors;

namespace Merchello.Core.DataSync.Adapters;

public class ShopifyCsvSourceAdapter : IImportSourceAdapter
{
    public const string AdapterAlias = "shopify-csv";

    private static readonly Dictionary<string, string> ProductHeaderMap = WithCurrentNames(new(StringComparer.OrdinalIgnoreCase)
    {
        ["Handle"] = "Handle",
        ["Title"] = "Title",
        ["Body (HTML)"] = "BodyHtml",
        ["Vendor"] = "Vendor",
        ["Product Category"] = "ProductCategory",
        ["Type"] = "Type",
        ["Collection"] = "Collection",
        ["Tags"] = "Tags",
        ["Published"] = "Published",
        ["Status"] = "Status",
        ["Option1 Name"] = "Option1Name",
        ["Option1 Value"] = "Option1Value",
        ["Option2 Name"] = "Option2Name",
        ["Option2 Value"] = "Option2Value",
        ["Option3 Name"] = "Option3Name",
        ["Option3 Value"] = "Option3Value",
        ["Variant SKU"] = "VariantSku",
        ["Variant Barcode"] = "VariantBarcode",
        ["Variant Barcodes"] = "VariantBarcode",
        ["Variant Price"] = "VariantPrice",
        ["Variant Compare At Price"] = "VariantCompareAtPrice",
        ["Cost per item"] = "CostPerItem",
        ["Variant Tax Code"] = "VariantTaxCode",
        ["Variant Taxable"] = "VariantTaxable",
        ["Variant Inventory Tracker"] = "VariantInventoryTracker",
        ["Variant Inventory Qty"] = "VariantInventoryQty",
        ["Variant Requires Shipping"] = "VariantRequiresShipping",
        ["Variant Grams"] = "VariantGrams",
        ["Variant Weight Unit"] = "VariantWeightUnit",
        ["Variant Packed Length"] = "VariantPackedLength",
        ["Variant Packed Width"] = "VariantPackedWidth",
        ["Variant Packed Height"] = "VariantPackedHeight",
        ["Variant Packed Dimension Unit"] = "VariantPackedDimensionUnit",
        ["HS Code"] = "HsCode",
        ["Image Src"] = "ImageSrc",
        ["Image Position"] = "ImagePosition",
        ["Image Alt Text"] = "ImageAltText",
        ["Variant Image"] = "VariantImage",
        ["SEO Title"] = "SeoTitle",
        ["SEO Description"] = "SeoDescription",
        ["Google Shopping / Google Product Category"] = "GoogleProductCategory",
        ["Google Shopping / Condition"] = "GoogleCondition",
        [ProductExportCells.SalePriceHeader] = "SalePrice",
        [ProductExportCells.SaleStartHeader] = "SaleStartUtc",
        [ProductExportCells.SaleEndHeader] = "SaleEndUtc",
        [ProductExportCells.ProductIdHeader] = "ProductId",
        [ProductExportCells.VariantIdHeader] = "VariantId",
        [ProductExportCells.OnHandHeader] = "ExportedOnHand"
    });

    private static readonly Dictionary<string, string> InventoryHeaderMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Handle"] = "Handle",
        ["SKU"] = "Sku",
        ["Variant SKU"] = "Sku",
        ["Title"] = "Title",
        ["Option1 Value"] = "Option1Value",
        ["Option2 Value"] = "Option2Value",
        ["Option3 Value"] = "Option3Value",
        ["Location"] = "Location",
        ["Available (not editable)"] = "Available",
        ["Available"] = "Available",
        ["On hand (current)"] = "OnHand",
        ["On hand (new)"] = "OnHand",
        ["On hand"] = "OnHand",
        ["Committed (not editable)"] = "Committed",
        ["Committed"] = "Committed",
        ["Tracked"] = "Tracked",
        [InventoryDataSyncProcessor.ExportedOnHandHeader] = "ExportedOnHand",
        [InventoryDataSyncProcessor.VariantIdHeader] = "VariantId",
        [InventoryDataSyncProcessor.WarehouseIdHeader] = "WarehouseId",
        ["HS Code"] = "HsCode",
        ["COO"] = "CountryOfOrigin",
        ["Packed Length"] = "PackedLength",
        ["Packed Width"] = "PackedWidth",
        ["Packed Height"] = "PackedHeight",
        ["Packed Dimension Unit"] = "PackedDimensionUnit",
        ["Variant Packed Length"] = "PackedLength",
        ["Variant Packed Width"] = "PackedWidth",
        ["Variant Packed Height"] = "PackedHeight",
        ["Variant Packed Dimension Unit"] = "PackedDimensionUnit"
    };

    private static readonly Dictionary<string, string> CustomerHeaderMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Customer ID"] = "ExternalId",
        ["Email"] = "Email",
        ["First Name"] = "FirstName",
        ["Last Name"] = "LastName",
        ["Phone"] = "Phone",
        ["Accepts Email Marketing"] = "AcceptsEmailMarketing",
        ["Accepts SMS Marketing"] = "AcceptsSmsMarketing",
        ["Accepts WhatsApp Marketing"] = "AcceptsWhatsAppMarketing",
        ["Tax Exempt"] = "TaxExempt",
        ["Tags"] = "Tags",
        ["Note"] = "Notes",
        ["Notes"] = "Notes",
        ["Default Address Company"] = "AddressCompany",
        ["Default Address Address1"] = "AddressOne",
        ["Default Address Address2"] = "AddressTwo",
        ["Default Address City"] = "AddressCity",
        ["Default Address Province Code"] = "AddressProvinceCode",
        ["Default Address Country Code"] = "AddressCountryCode",
        ["Default Address Zip"] = "AddressPostalCode",
        ["Default Address Phone"] = "AddressPhone",
        ["Merchello:AdditionalAddressesJson"] = "AdditionalAddressesJson"
    };

    private static readonly Dictionary<string, string> OrderHeaderMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Name"] = "OrderNumber",
        ["Id"] = "ExternalOrderId",
        ["Email"] = "Email",
        ["Phone"] = "Phone",
        ["Created at"] = "CreatedAt",
        ["Financial Status"] = "FinancialStatus",
        ["Paid at"] = "PaidAt",
        ["Fulfillment Status"] = "FulfillmentStatus",
        ["Fulfilled at"] = "FulfilledAt",
        ["Cancelled at"] = "CancelledAt",
        ["Accepts Marketing"] = "AcceptsMarketing",
        ["Source"] = "Source",
        ["Location"] = "Location",
        ["Risk Level"] = "RiskLevel",
        ["Tags"] = "Tags",
        ["Notes"] = "Notes",
        ["Note Attributes"] = "NoteAttributes",
        ["Currency"] = "Currency",
        ["Exchange Rate"] = "ExchangeRate",
        ["Pricing Exchange Rate"] = "ExchangeRate",
        ["Merchello:ExchangeRate"] = "ExchangeRate",
        ["Shop Currency"] = "StoreCurrency",
        ["Store Currency"] = "StoreCurrency",
        ["Merchello:StoreCurrency"] = "StoreCurrency",
        ["Shop Total"] = "StoreTotal",
        ["Store Total"] = "StoreTotal",
        ["Merchello:StoreTotal"] = "StoreTotal",
        ["Subtotal"] = "Subtotal",
        ["Shipping"] = "Shipping",
        ["Taxes"] = "Taxes",
        ["Taxes included"] = "TaxesIncluded",
        ["Shipping taxes included"] = "ShippingTaxesIncluded",
        ["Duties"] = "Duties",
        ["Total"] = "Total",
        ["Discount Code"] = "DiscountCode",
        ["Discount Amount"] = "DiscountAmount",
        ["Refunded Amount"] = "RefundedAmount",
        ["Outstanding Balance"] = "OutstandingBalance",
        ["Payment Method"] = "PaymentMethod",
        ["Payment Reference"] = "PaymentReference",
        ["Payment References"] = "PaymentReferences",
        ["Payment ID"] = "PaymentId",
        ["Shipping Method"] = "ShippingMethod",
        ["Tracking Number"] = "TrackingNumber",
        ["Tracking Company"] = "TrackingCompany",
        ["Tracking URL"] = "TrackingUrl",
        ["Merchello:FulfillmentsJson"] = "FulfillmentsJson",
        ["Fulfillments JSON"] = "FulfillmentsJson",
        ["Lineitem quantity"] = "LineitemQuantity",
        ["Lineitem name"] = "LineitemName",
        ["Lineitem price"] = "LineitemPrice",
        ["Lineitem compare at price"] = "LineitemCompareAtPrice",
        ["Lineitem sku"] = "LineitemSku",
        ["Lineitem discount"] = "LineitemDiscount",
        ["Lineitem taxable"] = "LineitemTaxable",
        ["Lineitem requires shipping"] = "LineitemRequiresShipping",
        ["Lineitem fulfillment status"] = "LineitemFulfillmentStatus",
        ["Billing Name"] = "BillingName",
        ["Billing Company"] = "BillingCompany",
        ["Billing Address1"] = "BillingAddress1",
        ["Billing Address2"] = "BillingAddress2",
        ["Billing City"] = "BillingCity",
        ["Billing Province"] = "BillingProvince",
        ["Billing Province Name"] = "BillingProvinceName",
        ["Billing Country"] = "BillingCountry",
        ["Billing Zip"] = "BillingZip",
        ["Billing Phone"] = "BillingPhone",
        ["Shipping Name"] = "ShippingName",
        ["Shipping Company"] = "ShippingCompany",
        ["Shipping Address1"] = "ShippingAddress1",
        ["Shipping Address2"] = "ShippingAddress2",
        ["Shipping City"] = "ShippingCity",
        ["Shipping Province"] = "ShippingProvince",
        ["Shipping Province Name"] = "ShippingProvinceName",
        ["Shipping Country"] = "ShippingCountry",
        ["Shipping Zip"] = "ShippingZip",
        ["Shipping Phone"] = "ShippingPhone"
    };

    private static readonly Dictionary<string, string> ShippingHeaderMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Option Key"] = "OptionKey",
        ["OptionKey"] = "OptionKey",
        ["Option ID"] = "OptionKey",
        ["OptionId"] = "OptionKey",
        ["Shipping Option ID"] = "OptionKey",
        ["Shipping Option"] = "OptionName",
        ["Option Name"] = "OptionName",
        ["OptionName"] = "OptionName",
        ["Shipping Method"] = "OptionName",
        ["Warehouse / Location"] = "Location",
        ["Warehouse"] = "Location",
        ["Location"] = "Location",
        ["Profile"] = "ProfileName",
        ["Profile Name"] = "ProfileName",
        ["Shipping Profile"] = "ProfileName",
        ["Zone"] = "ZoneName",
        ["Zone Name"] = "ZoneName",
        ["Shipping Zone"] = "ZoneName",
        ["Country Code"] = "CountryCode",
        ["CountryCode"] = "CountryCode",
        ["Country"] = "CountryCode",
        ["State / Province Code"] = "RegionCode",
        ["State/Province Code"] = "RegionCode",
        ["Region Code"] = "RegionCode",
        ["RegionCode"] = "RegionCode",
        ["Province Code"] = "RegionCode",
        ["State Code"] = "RegionCode",
        ["Rate Type"] = "RateType",
        ["RateType"] = "RateType",
        ["Rate"] = "Cost",
        ["Cost"] = "Cost",
        ["Price"] = "Cost",
        ["Fixed Cost"] = "FixedCost",
        ["Fixed Fallback Cost"] = "FixedCost",
        ["FixedCost"] = "FixedCost",
        ["Currency"] = "Currency",
        ["Rate Mode"] = "RateMode",
        ["RateMode"] = "RateMode",
        ["Min Order Value"] = "MinOrderTotal",
        ["MinOrderTotal"] = "MinOrderTotal",
        ["Max Order Value"] = "MaxOrderTotal",
        ["MaxOrderTotal"] = "MaxOrderTotal",
        ["Include Tax In Threshold"] = "IncludeTaxInThreshold",
        ["IncludeTaxInThreshold"] = "IncludeTaxInThreshold",
        ["Min Weight (kg)"] = "MinWeightKg",
        ["Min Weight"] = "MinWeightKg",
        ["MinWeightKg"] = "MinWeightKg",
        ["Max Weight (kg)"] = "MaxWeightKg",
        ["Max Weight"] = "MaxWeightKg",
        ["MaxWeightKg"] = "MaxWeightKg",
        ["Min Quantity"] = "MinQuantity",
        ["MinQuantity"] = "MinQuantity",
        ["Max Quantity"] = "MaxQuantity",
        ["MaxQuantity"] = "MaxQuantity",
        ["Min Delivery Days"] = "DaysFrom",
        ["Days From"] = "DaysFrom",
        ["DaysFrom"] = "DaysFrom",
        ["Max Delivery Days"] = "DaysTo",
        ["Days To"] = "DaysTo",
        ["DaysTo"] = "DaysTo",
        ["Next Day"] = "IsNextDay",
        ["Is Next Day"] = "IsNextDay",
        ["IsNextDay"] = "IsNextDay",
        ["Enabled"] = "IsEnabled",
        ["Is Enabled"] = "IsEnabled",
        ["IsEnabled"] = "IsEnabled",
        ["Provider"] = "ProviderKey",
        ["Provider Key"] = "ProviderKey",
        ["ProviderKey"] = "ProviderKey",
        ["Service Code"] = "ServiceType",
        ["Service Type"] = "ServiceType",
        ["ServiceType"] = "ServiceType",
        ["Description"] = "Description"
    };

    public virtual string Alias => AdapterAlias;
    public virtual string DisplayName => "Shopify CSV (2025/2026 Native)";
    public virtual string Description => "Native Shopify exports for Products, Inventory, Customers, Orders, and Shipping profiles/rates including modern metafields, markets, barcodes, and packed dimensions.";
    public virtual IReadOnlyList<DataSyncEntityType> SupportedEntities =>
    [
        DataSyncEntityType.Products,
        DataSyncEntityType.Inventory,
        DataSyncEntityType.Customers,
        DataSyncEntityType.Orders,
        DataSyncEntityType.Shipping
    ];
    public virtual bool SupportsApiPull => false;
    public virtual bool SupportsExport => true;

    public virtual bool CanDetect(
        IReadOnlyList<string> headers,
        out DataSyncEntityType? detectedEntityType,
        out double confidence)
    {
        detectedEntityType = null;
        confidence = 0;

        if (headers.Count == 0)
        {
            return false;
        }

        var headerSet = new HashSet<string>(headers, StringComparer.OrdinalIgnoreCase);

        // Orders signature: Name + Financial Status + Lineitem name / Lineitem quantity
        if (headerSet.Contains("Name") &&
            headerSet.Contains("Financial Status") &&
            (headerSet.Contains("Lineitem name") || headerSet.Contains("Lineitem quantity")))
        {
            detectedEntityType = DataSyncEntityType.Orders;
            confidence = 0.98;
            return true;
        }

        // Shipping signature: Shipping Option + Country Code
        if ((headerSet.Contains("Shipping Option") || headerSet.Contains("OptionName")) &&
            (headerSet.Contains("Country Code") || headerSet.Contains("CountryCode")))
        {
            detectedEntityType = DataSyncEntityType.Shipping;
            confidence = 0.97;
            return true;
        }

        // Customers signature: Customer ID or Default Address Address1 + Accepts Email Marketing
        if ((headerSet.Contains("Customer ID") || headerSet.Contains("Default Address Address1")) &&
            (headerSet.Contains("Email") || headerSet.Contains("Accepts Email Marketing")))
        {
            detectedEntityType = DataSyncEntityType.Customers;
            confidence = 0.98;
            return true;
        }

        // Inventory signature: Handle + Location + (Available / On hand)
        if (headerSet.Contains("Handle") &&
            headerSet.Contains("Location") &&
            (headerSet.Contains("Available (not editable)") || headerSet.Contains("Available") || headerSet.Contains("On hand (current)") || headerSet.Contains("On hand")))
        {
            detectedEntityType = DataSyncEntityType.Inventory;
            confidence = 0.98;
            return true;
        }

        // Products signature: Handle + (Variant Price / Variant SKU / Body (HTML))
        if (headerSet.Contains("Handle") &&
            (headerSet.Contains("Variant Price") || headerSet.Contains("Variant SKU") || headerSet.Contains("Body (HTML)")))
        {
            detectedEntityType = DataSyncEntityType.Products;
            confidence = 0.96;
            return true;
        }

        // Shopify's current product file names the same columns differently.
        if (headerSet.Contains(ShopifyProductHeaders.CurrentHandle) &&
            (headerSet.Contains("Title") || headerSet.Contains("SKU") || headerSet.Contains("Price")))
        {
            detectedEntityType = DataSyncEntityType.Products;
            confidence = 0.96;
            return true;
        }

        return false;
    }

    private static Dictionary<string, string> WithCurrentNames(Dictionary<string, string> map)
    {
        foreach (var (current, older) in ShopifyProductHeaders.OlderNames)
        {
            if (map.TryGetValue(older, out var target))
            {
                map.TryAdd(current, target);
            }
        }

        return map;
    }

    public virtual List<DataSyncColumnMappingDto> SuggestMappings(
        DataSyncEntityType entityType,
        IReadOnlyList<string> headers,
        IReadOnlyList<DataSyncTableRow> sampleRows)
    {
        var map = GetHeaderMap(entityType);
        var usedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<DataSyncColumnMappingDto>(headers.Count);

        // Prefer "On hand (new)" only if populated, otherwise prefer "On hand (current)"
        var preferOnHandNew = entityType == DataSyncEntityType.Inventory &&
            sampleRows.Any(r => !string.IsNullOrWhiteSpace(r["On hand (new)"]) &&
                                !string.Equals(r["On hand (new)"]?.Trim(), "not stocked", StringComparison.OrdinalIgnoreCase));

        foreach (var header in headers)
        {
            string? target = null;
            var confidence = "unmapped";

            if (map.TryGetValue(header, out var mappedTarget))
            {
                if (entityType == DataSyncEntityType.Inventory &&
                    string.Equals(mappedTarget, "OnHand", StringComparison.OrdinalIgnoreCase))
                {
                    var isCurrent = header.Equals("On hand (current)", StringComparison.OrdinalIgnoreCase);
                    var isNew = header.Equals("On hand (new)", StringComparison.OrdinalIgnoreCase);
                    if ((preferOnHandNew && isCurrent) || (!preferOnHandNew && isNew))
                    {
                        mappedTarget = null;
                    }
                }

                if (mappedTarget != null && usedTargets.Add(mappedTarget))
                {
                    target = mappedTarget;
                    confidence = "exact";
                }
            }

            result.Add(new DataSyncColumnMappingDto
            {
                SourceHeader = header,
                TargetField = target,
                Confidence = confidence,
                SampleValues = ExtractSamples(header, sampleRows)
            });
        }

        return result;
    }

    public virtual Task<DataSyncTableDocument?> PullFromApiAsync(
        ShopifyGraphQlPullRequestDto request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<DataSyncTableDocument?>(null);

    protected virtual Dictionary<string, string> GetHeaderMap(DataSyncEntityType entityType) =>
        entityType switch
        {
            DataSyncEntityType.Products => ProductHeaderMap,
            DataSyncEntityType.Inventory => InventoryHeaderMap,
            DataSyncEntityType.Customers => CustomerHeaderMap,
            DataSyncEntityType.Orders => OrderHeaderMap,
            DataSyncEntityType.Shipping => ShippingHeaderMap,
            _ => ProductHeaderMap
        };

    internal static List<string> ExtractSamples(string header, IReadOnlyList<DataSyncTableRow> sampleRows)
    {
        var samples = new List<string>(3);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in sampleRows)
        {
            var value = row[header]?.Trim();
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (value.Length > 80)
            {
                value = value[..77] + "...";
            }

            if (seen.Add(value))
            {
                samples.Add(value);
                if (samples.Count >= 3)
                {
                    break;
                }
            }
        }

        return samples;
    }
}
