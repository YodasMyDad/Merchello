using Merchello.Core.DataSync.Dtos;

namespace Merchello.Core.DataSync.Models;

public static class DataSyncTargetSchema
{
    public static IReadOnlyList<DataSyncTargetFieldDto> GetFields(DataSyncEntityType entityType) =>
        entityType switch
        {
            DataSyncEntityType.Products => ProductFields,
            DataSyncEntityType.Inventory => InventoryFields,
            DataSyncEntityType.Customers => CustomerFields,
            DataSyncEntityType.Orders => OrderFields,
            DataSyncEntityType.Shipping => ShippingFields,
            DataSyncEntityType.Reviews => ReviewFields,
            _ => []
        };

    public static IReadOnlyList<DataSyncTargetFieldDto> ProductFields { get; } =
    [
        new() { Key = "Handle", Label = "Handle / URL Slug", Group = "Core", Required = true, MaxLength = 1000, Description = "Unique product root identifier and URL slug." },
        new() { Key = "Title", Label = "Product Title", Group = "Core", Required = false, MaxLength = 500, Description = "Product root display name (populated on first row of handle)." },
        new() { Key = "BodyHtml", Label = "Description (HTML)", Group = "Core", DataType = "html", Description = "Product rich HTML description (stored as TipTap JSON)." },
        new() { Key = "Vendor", Label = "Vendor / Brand", Group = "Catalog", MaxLength = 150 },
        new() { Key = "Type", Label = "Product Type", Group = "Catalog", MaxLength = 200 },
        new() { Key = "Collection", Label = "Collection(s)", Group = "Catalog", Description = "Comma-separated collection names." },
        new() { Key = "Tags", Label = "Tags", Group = "Catalog", Description = "Comma-separated product tags." },
        new() { Key = "ProductCategory", Label = "Product Category", Group = "Catalog", MaxLength = 1000 },
        new() { Key = "Published", Label = "Published", Group = "Status", DataType = "bool", Description = "TRUE/FALSE visibility; inherited across variant rows." },
        new() { Key = "Status", Label = "Status", Group = "Status", Description = "active, draft, or archived." },

        new() { Key = "Option1Name", Label = "Option 1 Name", Group = "Variants" },
        new() { Key = "Option1Value", Label = "Option 1 Value", Group = "Variants" },
        new() { Key = "Option2Name", Label = "Option 2 Name", Group = "Variants" },
        new() { Key = "Option2Value", Label = "Option 2 Value", Group = "Variants" },
        new() { Key = "Option3Name", Label = "Option 3 Name", Group = "Variants" },
        new() { Key = "Option3Value", Label = "Option 3 Value", Group = "Variants" },

        new() { Key = "VariantSku", Label = "Variant SKU", Group = "Pricing & SKU", MaxLength = 150 },
        new() { Key = "VariantBarcode", Label = "Variant Barcode / GTIN", Group = "Pricing & SKU", MaxLength = 150 },
        new() { Key = "VariantPrice", Label = "Variant Price", Group = "Pricing & SKU", DataType = "decimal" },
        new() { Key = "VariantCompareAtPrice", Label = "Compare At Price", Group = "Pricing & SKU", DataType = "decimal" },
        new() { Key = "SalePrice", Label = "Timed Sale Price", Group = "Pricing & SKU", DataType = "decimal", Description = "The price during a sale with a start or end date." },
        new() { Key = "SaleStartUtc", Label = "Sale Start (UTC)", Group = "Pricing & SKU", DataType = "datetime" },
        new() { Key = "SaleEndUtc", Label = "Sale End (UTC)", Group = "Pricing & SKU", DataType = "datetime" },
        new() { Key = "CostPerItem", Label = "Cost Per Item (COGS)", Group = "Pricing & SKU", DataType = "decimal" },
        new() { Key = "VariantTaxCode", Label = "Tax Group / Code", Group = "Tax" },
        new() { Key = "VariantTaxable", Label = "Taxable", Group = "Tax", DataType = "bool" },

        new() { Key = "VariantInventoryTracker", Label = "Inventory Tracker", Group = "Inventory & Shipping" },
        new() { Key = "VariantInventoryQty", Label = "Inventory Quantity", Group = "Inventory & Shipping", DataType = "int" },
        new() { Key = "VariantRequiresShipping", Label = "Requires Shipping", Group = "Inventory & Shipping", DataType = "bool" },
        new() { Key = "VariantGrams", Label = "Weight", Group = "Inventory & Shipping", DataType = "decimal" },
        new() { Key = "VariantWeightUnit", Label = "Weight Unit", Group = "Inventory & Shipping" },
        new() { Key = "VariantPackedLength", Label = "Packed Length", Group = "Inventory & Shipping", DataType = "decimal" },
        new() { Key = "VariantPackedWidth", Label = "Packed Width", Group = "Inventory & Shipping", DataType = "decimal" },
        new() { Key = "VariantPackedHeight", Label = "Packed Height", Group = "Inventory & Shipping", DataType = "decimal" },
        new() { Key = "VariantPackedDimensionUnit", Label = "Packed Dimension Unit", Group = "Inventory & Shipping" },
        new() { Key = "HsCode", Label = "HS Code", Group = "Inventory & Shipping", MaxLength = 10 },

        new() { Key = "ImageSrc", Label = "Product Image URL", Group = "Media", DataType = "url" },
        new() { Key = "ImagePosition", Label = "Image Position", Group = "Media", DataType = "int" },
        new() { Key = "ImageAltText", Label = "Image Alt Text", Group = "Media" },
        new() { Key = "VariantImage", Label = "Variant Image URL", Group = "Media", DataType = "url" },

        new() { Key = "SeoTitle", Label = "SEO Title", Group = "SEO & Feeds", MaxLength = 100 },
        new() { Key = "SeoDescription", Label = "SEO Description", Group = "SEO & Feeds", MaxLength = 200 },
        new() { Key = "GoogleProductCategory", Label = "Google Shopping Category", Group = "SEO & Feeds", MaxLength = 1000 },
        new() { Key = "GoogleCondition", Label = "Google Shopping Condition", Group = "SEO & Feeds", MaxLength = 20 },

        new() { Key = "ProductId", Label = "Merchello Product ID", Group = "Identity", Description = "Written by Merchello exports. Finds the product when the handle is not unique or has changed." },
        new() { Key = "VariantId", Label = "Merchello Variant ID", Group = "Identity", Description = "Written by Merchello exports. Finds the variant when it has no SKU or the SKU is edited." },
        new() { Key = "ExportedOnHand", Label = "On Hand At Export", Group = "Inventory & Shipping", DataType = "int", Description = "Written by Merchello exports. Used to notice stock that was sold after the export." },

        new() { Key = "ExtendedAddonOptionsJson", Label = "Merchello Add-on Options JSON", Group = "Merchello Extended", DataType = "json" },
        new() { Key = "ExtendedOptionTypeMapJson", Label = "Merchello Option Type Map JSON", Group = "Merchello Extended", DataType = "json" },
        new() { Key = "ExtendedRootExtendedDataJson", Label = "Merchello Extended Data JSON", Group = "Merchello Extended", DataType = "json" }
    ];

    public static IReadOnlyList<DataSyncTargetFieldDto> InventoryFields { get; } =
    [
        new() { Key = "Handle", Label = "Product Handle", Group = "Identity" },
        new() { Key = "Sku", Label = "Variant SKU", Group = "Identity", Required = true, MaxLength = 150 },
        new() { Key = "Title", Label = "Product Title", Group = "Identity" },
        new() { Key = "VariantId", Label = "Merchello Variant ID", Group = "Identity", Description = "Written by Merchello exports. Used when the SKU in the row is still the SKU of this variant." },
        new() { Key = "WarehouseId", Label = "Merchello Warehouse ID", Group = "Identity", Description = "Written by Merchello exports. Used when the location in the row is still the name of this warehouse." },
        new() { Key = "Option1Value", Label = "Option 1 Value", Group = "Identity" },
        new() { Key = "Option2Value", Label = "Option 2 Value", Group = "Identity" },
        new() { Key = "Option3Value", Label = "Option 3 Value", Group = "Identity" },
        new() { Key = "Location", Label = "Warehouse / Location", Group = "Stock" },
        new() { Key = "Available", Label = "Available Quantity", Group = "Stock", DataType = "int" },
        new() { Key = "OnHand", Label = "On Hand Quantity", Group = "Stock", DataType = "int" },
        new() { Key = "Committed", Label = "Committed Quantity", Group = "Stock", DataType = "int" },
        new() { Key = "Tracked", Label = "Track Stock", Group = "Stock", DataType = "bool", Description = "TRUE or FALSE. Leave blank to keep the current setting." },
        new() { Key = "ExportedOnHand", Label = "On Hand At Export", Group = "Stock", DataType = "int", Description = "Written by Merchello exports. Used to recognise figures you did not edit, so units sold since the export are not put back." },
        new() { Key = "HsCode", Label = "HS Code", Group = "Customs", MaxLength = 10 },
        new() { Key = "CountryOfOrigin", Label = "Country of Origin", Group = "Customs", MaxLength = 10 },
        new() { Key = "PackedLength", Label = "Packed Length", Group = "Dimensions", DataType = "decimal" },
        new() { Key = "PackedWidth", Label = "Packed Width", Group = "Dimensions", DataType = "decimal" },
        new() { Key = "PackedHeight", Label = "Packed Height", Group = "Dimensions", DataType = "decimal" },
        new() { Key = "PackedDimensionUnit", Label = "Packed Dimension Unit", Group = "Dimensions" }
    ];

    public static IReadOnlyList<DataSyncTargetFieldDto> CustomerFields { get; } =
    [
        new() { Key = "ExternalId", Label = "External Customer ID", Group = "Identity", MaxLength = 100 },
        new() { Key = "Email", Label = "Email", Group = "Identity", Required = true, DataType = "email", MaxLength = 254 },
        new() { Key = "FirstName", Label = "First Name", Group = "Profile", MaxLength = 200 },
        new() { Key = "LastName", Label = "Last Name", Group = "Profile", MaxLength = 200 },
        new() { Key = "Phone", Label = "Phone", Group = "Profile", MaxLength = 50 },
        new() { Key = "AcceptsEmailMarketing", Label = "Accepts Email Marketing", Group = "Consent & Flags", DataType = "bool" },
        new() { Key = "AcceptsSmsMarketing", Label = "Accepts SMS Marketing", Group = "Consent & Flags", DataType = "bool" },
        new() { Key = "AcceptsWhatsAppMarketing", Label = "Accepts WhatsApp Marketing", Group = "Consent & Flags", DataType = "bool" },
        new() { Key = "TaxExempt", Label = "Tax Exempt", Group = "Consent & Flags", DataType = "bool" },
        new() { Key = "TaxExemptionNumber", Label = "Tax Exemption Number / VAT ID", Group = "Consent & Flags", MaxLength = 100 },
        new() { Key = "Tags", Label = "Tags", Group = "Profile" },
        new() { Key = "Notes", Label = "Notes", Group = "Profile", MaxLength = 2000 },
        new() { Key = "AddressCompany", Label = "Address Company", Group = "Default Address", MaxLength = 200 },
        new() { Key = "AddressOne", Label = "Address Line 1", Group = "Default Address", MaxLength = 500 },
        new() { Key = "AddressTwo", Label = "Address Line 2", Group = "Default Address", MaxLength = 500 },
        new() { Key = "AddressCity", Label = "City", Group = "Default Address", MaxLength = 200 },
        new() { Key = "AddressProvinceCode", Label = "State / Province Code", Group = "Default Address", MaxLength = 20 },
        new() { Key = "AddressCountryCode", Label = "Country Code", Group = "Default Address", MaxLength = 10 },
        new() { Key = "AddressPostalCode", Label = "Postal / ZIP Code", Group = "Default Address", MaxLength = 20 },
        new() { Key = "AddressPhone", Label = "Address Phone", Group = "Default Address", MaxLength = 50 },
        new() { Key = "AdditionalAddressesJson", Label = "Additional Addresses JSON", Group = "Extended", DataType = "json" }
    ];

    public static IReadOnlyList<DataSyncTargetFieldDto> OrderFields { get; } =
    [
        new() { Key = "OrderNumber", Label = "Order / Invoice Number", Group = "Order", Required = true, MaxLength = 50 },
        new() { Key = "ExternalOrderId", Label = "External Order ID", Group = "Order", MaxLength = 100 },
        new() { Key = "Email", Label = "Customer Email", Group = "Order", DataType = "email", MaxLength = 254 },
        new() { Key = "Phone", Label = "Order Phone", Group = "Order", MaxLength = 50 },
        new() { Key = "CreatedAt", Label = "Created At (Date/Time)", Group = "Order", DataType = "datetime" },
        new() { Key = "FinancialStatus", Label = "Financial Status", Group = "Status" },
        new() { Key = "PaidAt", Label = "Paid At", Group = "Status", DataType = "datetime" },
        new() { Key = "FulfillmentStatus", Label = "Fulfillment Status", Group = "Status" },
        new() { Key = "FulfilledAt", Label = "Fulfilled At", Group = "Status", DataType = "datetime" },
        new() { Key = "CancelledAt", Label = "Cancelled At", Group = "Status", DataType = "datetime" },
        new() { Key = "AcceptsMarketing", Label = "Accepts Marketing", Group = "Order", DataType = "bool" },
        new() { Key = "Source", Label = "Sales Channel / Source", Group = "Order", MaxLength = 100 },
        new() { Key = "Location", Label = "Fulfilment Location", Group = "Order" },
        new() { Key = "RiskLevel", Label = "Risk Level", Group = "Order" },
        new() { Key = "Tags", Label = "Order Tags", Group = "Order" },
        new() { Key = "Notes", Label = "Order Notes", Group = "Order" },
        new() { Key = "NoteAttributes", Label = "Note Attributes", Group = "Order" },

        new() { Key = "Currency", Label = "Currency (ISO 4217)", Group = "Financials", MaxLength = 3 },
        new() { Key = "ExchangeRate", Label = "Exchange Rate", Group = "Financials", DataType = "decimal", Description = "Historical presentment-to-store FX rate (1 order currency = X store currency)." },
        new() { Key = "StoreCurrency", Label = "Store / Shop Currency", Group = "Financials", MaxLength = 3, Description = "Shop accounting currency code associated with Exchange Rate or Store Total." },
        new() { Key = "StoreTotal", Label = "Total (Store Currency)", Group = "Financials", DataType = "decimal", Description = "Historical order total in the shop/store accounting currency." },
        new() { Key = "Subtotal", Label = "Subtotal", Group = "Financials", DataType = "decimal" },
        new() { Key = "Shipping", Label = "Shipping", Group = "Financials", DataType = "decimal" },
        new() { Key = "Taxes", Label = "Taxes", Group = "Financials", DataType = "decimal" },
        new() { Key = "TaxesIncluded", Label = "Taxes Included", Group = "Financials", DataType = "bool", Description = "Yes when the prices of the order include the taxes, no when these come on top. Without this column, the totals of each order decide." },
        new() { Key = "ShippingTaxesIncluded", Label = "Shipping Taxes Included", Group = "Financials", DataType = "bool", Description = "The same for the shipping cost. Without this column, it follows Taxes Included." },
        new() { Key = "Duties", Label = "Duties", Group = "Financials", DataType = "decimal" },
        new() { Key = "Total", Label = "Total", Group = "Financials", DataType = "decimal" },
        new() { Key = "DiscountCode", Label = "Discount Code", Group = "Financials" },
        new() { Key = "DiscountAmount", Label = "Discount Amount", Group = "Financials", DataType = "decimal" },
        new() { Key = "RefundedAmount", Label = "Refunded Amount", Group = "Financials", DataType = "decimal" },
        new() { Key = "OutstandingBalance", Label = "Outstanding Balance", Group = "Financials", DataType = "decimal" },
        new() { Key = "PaymentMethod", Label = "Payment Method", Group = "Payments", MaxLength = 350 },
        new() { Key = "PaymentReference", Label = "Payment Reference", Group = "Payments", MaxLength = 350 },
        new() { Key = "PaymentReferences", Label = "Payment References", Group = "Payments", MaxLength = 350 },
        new() { Key = "PaymentId", Label = "Payment ID", Group = "Payments", MaxLength = 350 },
        new() { Key = "ShippingMethod", Label = "Shipping Method", Group = "Shipping", MaxLength = 255 },
        new() { Key = "TrackingNumber", Label = "Tracking Number", Group = "Shipping", MaxLength = 200 },
        new() { Key = "TrackingCompany", Label = "Carrier / Courier", Group = "Shipping", MaxLength = 100 },
        new() { Key = "TrackingUrl", Label = "Tracking URL", Group = "Shipping", MaxLength = 1000 },
        new() { Key = "FulfillmentsJson", Label = "Fulfillments JSON", Group = "Shipping", DataType = "json", Description = "JSON array of fulfillments / tracking numbers for multi-shipment orders." },

        new() { Key = "LineitemQuantity", Label = "Line Item Quantity", Group = "Line Items", DataType = "int" },
        new() { Key = "LineitemName", Label = "Line Item Name", Group = "Line Items", MaxLength = 500 },
        new() { Key = "LineitemPrice", Label = "Line Item Price", Group = "Line Items", DataType = "decimal" },
        new() { Key = "LineitemCompareAtPrice", Label = "Line Item Compare-At Price", Group = "Line Items", DataType = "decimal" },
        new() { Key = "LineitemSku", Label = "Line Item SKU", Group = "Line Items", MaxLength = 100 },
        new() { Key = "LineitemDiscount", Label = "Line Item Discount", Group = "Line Items", DataType = "decimal" },
        new() { Key = "LineitemTaxable", Label = "Line Item Taxable", Group = "Line Items", DataType = "bool" },
        new() { Key = "LineitemRequiresShipping", Label = "Line Item Requires Shipping", Group = "Line Items", DataType = "bool" },
        new() { Key = "LineitemFulfillmentStatus", Label = "Line Item Fulfillment Status", Group = "Line Items" },

        new() { Key = "BillingName", Label = "Billing Name", Group = "Billing Address", MaxLength = 200 },
        new() { Key = "BillingCompany", Label = "Billing Company", Group = "Billing Address", MaxLength = 200 },
        new() { Key = "BillingAddress1", Label = "Billing Address 1", Group = "Billing Address", MaxLength = 500 },
        new() { Key = "BillingAddress2", Label = "Billing Address 2", Group = "Billing Address", MaxLength = 500 },
        new() { Key = "BillingCity", Label = "Billing City", Group = "Billing Address", MaxLength = 200 },
        new() { Key = "BillingProvince", Label = "Billing Province Code", Group = "Billing Address", MaxLength = 10 },
        new() { Key = "BillingProvinceName", Label = "Billing Province Name", Group = "Billing Address", MaxLength = 200 },
        new() { Key = "BillingCountry", Label = "Billing Country Code", Group = "Billing Address", MaxLength = 10 },
        new() { Key = "BillingZip", Label = "Billing Postal Code", Group = "Billing Address", MaxLength = 20 },
        new() { Key = "BillingPhone", Label = "Billing Phone", Group = "Billing Address", MaxLength = 50 },

        new() { Key = "ShippingName", Label = "Shipping Name", Group = "Shipping Address", MaxLength = 200 },
        new() { Key = "ShippingCompany", Label = "Shipping Company", Group = "Shipping Address", MaxLength = 200 },
        new() { Key = "ShippingAddress1", Label = "Shipping Address 1", Group = "Shipping Address", MaxLength = 500 },
        new() { Key = "ShippingAddress2", Label = "Shipping Address 2", Group = "Shipping Address", MaxLength = 500 },
        new() { Key = "ShippingCity", Label = "Shipping City", Group = "Shipping Address", MaxLength = 200 },
        new() { Key = "ShippingProvince", Label = "Shipping Province Code", Group = "Shipping Address", MaxLength = 10 },
        new() { Key = "ShippingProvinceName", Label = "Shipping Province Name", Group = "Shipping Address", MaxLength = 200 },
        new() { Key = "ShippingCountry", Label = "Shipping Country Code", Group = "Shipping Address", MaxLength = 10 },
        new() { Key = "ShippingZip", Label = "Shipping Postal Code", Group = "Shipping Address", MaxLength = 20 },
        new() { Key = "ShippingPhone", Label = "Shipping Phone", Group = "Shipping Address", MaxLength = 50 }
    ];

    public static IReadOnlyList<DataSyncTargetFieldDto> ShippingFields { get; } =
    [
        new() { Key = "OptionKey", Label = "Option Key / ID", Group = "Shipping Method", MaxLength = 100, Description = "Optional unique key or Merchello shipping option ID to disambiguate multiple options sharing the same customer-facing name." },
        new() { Key = "OptionName", Label = "Shipping Option Name", Group = "Shipping Method", Required = true, MaxLength = 200, Description = "Customer-facing shipping option name (e.g. Standard Shipping, Free UK Delivery)." },
        new() { Key = "Location", Label = "Warehouse / Location", Group = "Shipping Method", MaxLength = 200, Description = "Source fulfilment location or Merchello warehouse name." },
        new() { Key = "ProfileName", Label = "Shipping Profile", Group = "Shipping Method", MaxLength = 200, Description = "Optional source shipping profile (e.g. Shopify General profile)." },
        new() { Key = "ZoneName", Label = "Shipping Zone", Group = "Destination", MaxLength = 200, Description = "Human-readable zone name (e.g. Domestic, Europe, Rest of World)." },
        new() { Key = "CountryCode", Label = "Country Code", Group = "Destination", Required = true, MaxLength = 10, Description = "ISO 3166-1 alpha-2 country code (e.g. GB, US) or * for Rest of World." },
        new() { Key = "RegionCode", Label = "State / Province Code", Group = "Destination", MaxLength = 20, Description = "Optional state/province code (e.g. CA, NY); leave blank for whole country." },
        new() { Key = "RateType", Label = "Rate Type", Group = "Pricing & Conditions", MaxLength = 30, Description = "flat (default), price_tier, weight_tier, quantity_tier, exclude, or carrier_calculated." },
        new() { Key = "Cost", Label = "Rate / Cost", Group = "Pricing & Conditions", DataType = "decimal", Description = "Rate amount in store currency (0.00 = free shipping), or percentage when Rate Mode is percent." },
        new() { Key = "FixedCost", Label = "Fixed Fallback Cost", Group = "Pricing & Conditions", DataType = "decimal", Description = "Optional fallback cost when no destination rate or tier matches. Leave blank so unlisted countries are ineligible." },
        new() { Key = "Currency", Label = "Currency", Group = "Pricing & Conditions", MaxLength = 3, Description = "ISO 4217 currency code of the rate amount." },
        new() { Key = "RateMode", Label = "Rate Mode", Group = "Pricing & Conditions", MaxLength = 30, Description = "fixed (default), percent (price_tier), or per_item (quantity_tier)." },
        new() { Key = "MinOrderTotal", Label = "Min Order Value", Group = "Pricing & Conditions", DataType = "decimal", Description = "Inclusive minimum order subtotal for price_tier rows." },
        new() { Key = "MaxOrderTotal", Label = "Max Order Value", Group = "Pricing & Conditions", DataType = "decimal", Description = "Exclusive maximum order subtotal for price_tier rows (blank = unlimited)." },
        new() { Key = "IncludeTaxInThreshold", Label = "Include Tax In Threshold", Group = "Pricing & Conditions", DataType = "bool", Description = "Whether price_tier thresholds include order tax." },
        new() { Key = "MinWeightKg", Label = "Min Weight (kg)", Group = "Pricing & Conditions", DataType = "decimal", Description = "Inclusive minimum parcel weight in kg for weight_tier rows." },
        new() { Key = "MaxWeightKg", Label = "Max Weight (kg)", Group = "Pricing & Conditions", DataType = "decimal", Description = "Exclusive maximum parcel weight in kg for weight_tier rows (blank = unlimited)." },
        new() { Key = "MinQuantity", Label = "Min Quantity", Group = "Pricing & Conditions", DataType = "int", Description = "Inclusive minimum item quantity for quantity_tier rows." },
        new() { Key = "MaxQuantity", Label = "Max Quantity", Group = "Pricing & Conditions", DataType = "int", Description = "Exclusive maximum item quantity for quantity_tier rows (blank = unlimited)." },
        new() { Key = "DaysFrom", Label = "Min Delivery Days", Group = "Delivery Estimate", DataType = "int" },
        new() { Key = "DaysTo", Label = "Max Delivery Days", Group = "Delivery Estimate", DataType = "int" },
        new() { Key = "IsNextDay", Label = "Next Day Delivery", Group = "Delivery Estimate", DataType = "bool" },
        new() { Key = "IsEnabled", Label = "Enabled", Group = "Shipping Method", DataType = "bool" },
        new() { Key = "ProviderKey", Label = "Shipping Provider", Group = "Shipping Method", MaxLength = 50, Description = "Defaults to flat-rate." },
        new() { Key = "ServiceType", Label = "Carrier Service Code", Group = "Shipping Method", MaxLength = 50 },
        new() { Key = "Description", Label = "Description / Notes", Group = "Shipping Method", MaxLength = 500 }
    ];

    public static IReadOnlyList<DataSyncTargetFieldDto> ReviewFields { get; } =
    [
        new() { Key = "ProductHandle", Label = "Product Handle / Slug", Group = "Product Link", MaxLength = 1000, Description = "Product URL handle (e.g. Judge.me product_handle) matched against RootUrl or Shopify:Handle." },
        new() { Key = "ProductSku", Label = "Product SKU", Group = "Product Link", MaxLength = 200, Description = "Variant SKU matched against Merchello products (used by REVIEWS.io / Feefo)." },
        new() { Key = "ExternalProductId", Label = "External Product ID", Group = "Product Link", MaxLength = 200, Description = "External platform product ID (e.g. Shopify product_id)." },
        new() { Key = "Rating", Label = "Rating (1–5)", Group = "Review Content", Required = true, DataType = "int", Description = "Star rating from 1 to 5." },
        new() { Key = "Title", Label = "Review Title", Group = "Review Content", MaxLength = 200 },
        new() { Key = "Body", Label = "Review Body", Group = "Review Content", Required = true, MaxLength = 5000 },
        new() { Key = "AuthorName", Label = "Reviewer Name", Group = "Reviewer", Required = true, MaxLength = 200 },
        new() { Key = "AuthorEmail", Label = "Reviewer Email", Group = "Reviewer", MaxLength = 320, Description = "Used to cross-match Merchello customers and orders for Verified Buyer status." },
        new() { Key = "ReviewerLocation", Label = "Reviewer Location", Group = "Reviewer", MaxLength = 150 },
        new() { Key = "VariantSummary", Label = "Variant / Options", Group = "Product Link", MaxLength = 300 },
        new() { Key = "DateReviewedUtc", Label = "Review Date (UTC)", Group = "Moderation & Dates", DataType = "datetime", Description = "Historical review date (supports Judge.me 'YYYY-MM-DD HH:mm:ss UTC' and ISO-8601)." },
        new() { Key = "Source", Label = "Source", Group = "Moderation & Dates", MaxLength = 100, Description = "Origin channel (e.g. email, shop-app, web)." },
        new() { Key = "Curated", Label = "Curated Flag", Group = "Moderation & Dates", MaxLength = 50, Description = "Judge.me moderation flag ('ok' or 'spam'). Spam rows are quarantined and never published." },
        new() { Key = "Status", Label = "Status", Group = "Moderation & Dates", MaxLength = 50, Description = "Published / Approved / Pending / Hidden / Archived / Spam." },
        new() { Key = "IsVerifiedBuyer", Label = "Verified Buyer", Group = "Moderation & Dates", DataType = "bool" },
        new() { Key = "MerchantReply", Label = "Merchant Reply", Group = "Reply & Media", MaxLength = 4000 },
        new() { Key = "MerchantReplyDateUtc", Label = "Reply Date (UTC)", Group = "Reply & Media", DataType = "datetime" },
        new() { Key = "PictureUrls", Label = "Photo URLs", Group = "Reply & Media", Description = "Comma or whitespace-separated photo URLs (downloaded & localized into Umbraco Media)." },
        new() { Key = "ExternalReviewId", Label = "External Review ID", Group = "Moderation & Dates", MaxLength = 200, Description = "Unique external review key (e.g. metaobject_handle) for clean deduplication." }
    ];
}
