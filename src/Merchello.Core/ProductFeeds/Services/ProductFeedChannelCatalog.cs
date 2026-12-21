using Merchello.Core.ProductFeeds.Dtos;

namespace Merchello.Core.ProductFeeds.Services;

/// <summary>
/// Canonical registry of supported product feed channels, output formats, content types,
/// endpoint paths, and allowed/recommended custom attributes.
/// </summary>
public static class ProductFeedChannelCatalog
{
    public static readonly IReadOnlyList<ProductFeedAttributeDescriptorDto> GoogleCustomAttributes =
    [
        // Apparel & Variant Attributes
        Attr("age_group", "Apparel & Variants", "Target age group: newborn, infant, toddler, kids, adult."),
        Attr("gender", "Apparel & Variants", "Target gender: male, female, unisex."),
        Attr("color", "Apparel & Variants", "Override auto-resolved product color."),
        Attr("material", "Apparel & Variants", "Override auto-resolved primary material."),
        Attr("pattern", "Apparel & Variants", "Pattern or graphic print (e.g. striped, polka dot)."),
        Attr("size", "Apparel & Variants", "Override auto-resolved product size."),
        Attr("size_type", "Apparel & Variants", "Cut of apparel: regular, petite, maternity, big, tall, plus."),
        Attr("size_system", "Apparel & Variants", "Sizing system country code (e.g. US, UK, EU, DE, FR, JP)."),

        // Categorization & Identifiers
        Attr("product_type", "Categorization & Identifiers", "Override your store's product category path (e.g. Apparel > Shoes > Running)."),
        Attr("google_product_category", "Categorization & Identifiers", "Override Google product taxonomy ID or full path."),
        Attr("brand", "Categorization & Identifiers", "Override auto-resolved brand name."),
        Attr("condition", "Categorization & Identifiers", "Override condition: new, refurbished, used."),
        Attr("gtin", "Categorization & Identifiers", "Override GTIN / EAN / UPC barcode."),
        Attr("mpn", "Categorization & Identifiers", "Override Manufacturer Part Number."),
        Attr("identifier_exists", "Categorization & Identifiers", "Override identifier_exists (yes/no)."),
        Attr("item_group_id", "Categorization & Identifiers", "Override parent variant grouping ID."),
        Attr("external_seller_id", "Categorization & Identifiers", "Marketplace seller identifier."),

        // Content, Media & AI Surfaces
        Attr("short_title", "Content & Media", "Brief product title (5-150 chars) for browsing surfaces like Demand Gen."),
        Attr("product_highlight", "Content & Media", "Bullet-point highlights (Google requires at least 2; separate multiple with newlines).", repeatable: true),
        Attr("product_detail", "Content & Media", "Technical specs in 'Section:Name:Value' or JSON format (one per line).", repeatable: true),
        Attr("additional_image_link", "Content & Media", "Additional product image URL(s).", repeatable: true),
        Attr("lifestyle_image_link", "Content & Media", "Lifestyle image URL showing product in real-world context.", repeatable: true),
        Attr("video_link", "Content & Media", "Product video URL (2026 Google Shopping video display).", repeatable: true),
        Attr("virtual_model_link", "Content & Media", "3D/AR model URL (.glb / .gltf)."),
        Attr("mobile_link", "Content & Media", "Mobile-optimized landing page URL."),
        Attr("canonical_link", "Content & Media", "Canonical product page URL for SEO attribution."),
        Attr("ads_redirect", "Content & Media", "Tracking URL override for Shopping ads clicks."),
        Attr("link_template", "Content & Media", "Parameterized URL template for local/regional landing pages."),
        Attr("mobile_link_template", "Content & Media", "Parameterized mobile URL template."),
        Attr("native_commerce", "Content & Media", "Set true (or use native-commerce resolver) to enable UCP Buy button on Google AI surfaces."),

        // Pricing, Availability & Bundling
        Attr("sale_price_effective_date", "Pricing & Availability", "ISO 8601 date range for sale_price (start/end)."),
        Attr("availability_date", "Pricing & Availability", "ISO 8601 date when a preorder or backorder ships."),
        Attr("expiration_date", "Pricing & Availability", "ISO 8601 date when the product stops showing."),
        Attr("disclosure_date", "Pricing & Availability", "ISO 8601 date when product details become public."),
        Attr("unit_pricing_measure", "Pricing & Availability", "Measure and dimension of product as sold (e.g. 750 ml)."),
        Attr("unit_pricing_base_measure", "Pricing & Availability", "Base measure for unit price display (e.g. 100 ml)."),
        Attr("multipack", "Pricing & Availability", "Number of identical products sold together as a merchant-defined multipack."),
        Attr("is_bundle", "Pricing & Availability", "Indicates a merchant-defined bundle of different products (yes/no)."),
        Attr("minimum_order_value", "Pricing & Availability", "Per-product minimum order value (2026 spec, e.g. 25.00 USD)."),
        Attr("cost_of_goods_sold", "Pricing & Availability", "Override cost_of_goods_sold (e.g. 12.50 USD)."),
        Attr("auto_pricing_min_price", "Pricing & Availability", "Override auto_pricing_min_price (e.g. 19.99 USD)."),
        Attr("tax_category", "Pricing & Availability", "Merchant Center tax rule category label."),

        // Dimensions & Shipping
        Attr("shipping_label", "Shipping & Dimensions", "Override Merchant Center shipping label."),
        Attr("shipping_weight", "Shipping & Dimensions", "Override packaged shipping weight (e.g. 1.5 kg)."),
        Attr("shipping_length", "Shipping & Dimensions", "Override packaged shipping length (e.g. 30 cm)."),
        Attr("shipping_width", "Shipping & Dimensions", "Override packaged shipping width (e.g. 20 cm)."),
        Attr("shipping_height", "Shipping & Dimensions", "Override packaged shipping height (e.g. 10 cm)."),
        Attr("product_weight", "Shipping & Dimensions", "Net unpacked product weight (e.g. 0.8 kg)."),
        Attr("product_length", "Shipping & Dimensions", "Net unpacked product length (e.g. 25 cm)."),
        Attr("product_width", "Shipping & Dimensions", "Net unpacked product width (e.g. 15 cm)."),
        Attr("product_height", "Shipping & Dimensions", "Net unpacked product height (e.g. 5 cm)."),
        Attr("min_handling_time", "Shipping & Dimensions", "Minimum business days to prepare order."),
        Attr("max_handling_time", "Shipping & Dimensions", "Maximum business days to prepare order."),
        Attr("handling_cutoff_time", "Shipping & Dimensions", "Daily order cutoff time for same-day handling (2026 spec, e.g. 14:00)."),
        Attr("ships_from_country", "Shipping & Dimensions", "ISO 3166-1 alpha-2 origin country where product ships from."),
        Attr("return_policy_label", "Shipping & Dimensions", "Links product to a named Merchant Center return policy."),
        Attr("pickup_method", "Shipping & Dimensions", "In-store pickup method: buy, reserve, ship to store, not supported."),
        Attr("pickup_sla", "Shipping & Dimensions", "Expected pickup timeframe (e.g. same day, next day, 2-day)."),

        // Compliance & Destinations
        Attr("adult", "Compliance & Destinations", "Indicates adult-oriented content (yes/no)."),
        Attr("energy_efficiency_class", "Compliance & Destinations", "EU energy label rating (A+++ to G)."),
        Attr("min_energy_efficiency_class", "Compliance & Destinations", "Minimum rating on the EU energy label scale."),
        Attr("max_energy_efficiency_class", "Compliance & Destinations", "Maximum rating on the EU energy label scale."),
        Attr("excluded_destination", "Compliance & Destinations", "Exclude item from a destination (e.g. Shopping_ads, Free_listings).", repeatable: true),
        Attr("included_destination", "Compliance & Destinations", "Explicitly include item in a destination.", repeatable: true),
        Attr("pause", "Compliance & Destinations", "Temporarily pause item from ads (ads, all).")
    ];

    public static readonly IReadOnlyList<ProductFeedAttributeDescriptorDto> OpenAiCustomAttributes =
    [
        // Eligibility & Control Flags
        Attr("is_eligible_search", "Eligibility & Control", "Override organic ChatGPT Shopping search eligibility (true/false)."),
        Attr("is_eligible_checkout", "Eligibility & Control", "Override ChatGPT Instant Checkout eligibility (true/false)."),
        Attr("is_ads_eligible", "Eligibility & Control", "Override ChatGPT Ads Manager eligibility (true/false)."),

        // Apparel, Variant & Semantic Attributes
        Attr("age_group", "Product Attributes", "Target age group (newborn, infant, toddler, kids, adult)."),
        Attr("gender", "Product Attributes", "Target gender (male, female, unisex)."),
        Attr("color", "Product Attributes", "Override auto-resolved color."),
        Attr("size", "Product Attributes", "Override auto-resolved size."),
        Attr("size_system", "Product Attributes", "Sizing system (US, UK, EU, etc.)."),
        Attr("material", "Product Attributes", "Override auto-resolved primary material."),
        Attr("pattern", "Product Attributes", "Product pattern or style."),
        Attr("condition", "Product Attributes", "Override condition: new, refurbished, used."),
        Attr("product_category", "Product Attributes", "Override category taxonomy path separated by '>'."),
        Attr("brand", "Product Attributes", "Override auto-resolved brand name."),
        Attr("gtin", "Product Attributes", "Override GTIN (8, 12, 13, or 14 digits)."),
        Attr("mpn", "Product Attributes", "Override Manufacturer Part Number."),
        Attr("product_highlights", "Product Attributes", "Key product highlights (newline-separated for JSON arrays).", repeatable: true),

        // Pricing, Availability & Inventory
        Attr("sale_price_effective_date", "Pricing & Inventory", "ISO 8601 interval during which sale_price applies."),
        Attr("availability_date", "Pricing & Inventory", "ISO 8601 availability/restock date for pre_order or backorder."),
        Attr("expiration_date", "Pricing & Inventory", "ISO 8601 listing expiration date."),
        Attr("inventory_quantity", "Pricing & Inventory", "Override non-negative sellable inventory count."),

        // Media & Reviews
        Attr("additional_image_urls", "Media & Reviews", "Extra gallery image URLs (newline-separated).", repeatable: true),
        Attr("video_url", "Media & Reviews", "Direct product video URL."),
        Attr("model_3d_url", "Media & Reviews", "Direct 3D/AR model URL."),
        Attr("review_count", "Media & Reviews", "Total verified product review count (integer)."),
        Attr("star_rating", "Media & Reviews", "Average product star rating on a 0-5 scale (e.g. 4.7)."),

        // Logistics, Shipping & Policies
        Attr("shipping", "Logistics & Policies", "Override colon-delimited shipping string (country:region:service_class:price)."),
        Attr("shipping_price", "Logistics & Policies", "Override flat shipping price (e.g. 5.99 USD)."),
        Attr("delivery_estimate", "Logistics & Policies", "Expected delivery timeframe or ISO date."),
        Attr("pickup_method", "Logistics & Policies", "In-store pickup method (in_store, reserve, not_supported)."),
        Attr("pickup_sla", "Logistics & Policies", "In-store pickup SLA (e.g. 1 day)."),
        Attr("accepts_returns", "Logistics & Policies", "Override return eligibility (true/false)."),
        Attr("return_deadline_in_days", "Logistics & Policies", "Override return window in days (integer)."),
        Attr("return_policy", "Logistics & Policies", "Override public return policy URL."),
        Attr("seller_privacy_policy", "Logistics & Policies", "Override public seller privacy policy URL."),
        Attr("seller_tos", "Logistics & Policies", "Override public seller Terms of Service URL."),
        Attr("warning", "Logistics & Policies", "Regulatory or safety warning text."),
        Attr("warning_url", "Logistics & Policies", "URL with regulatory or safety warning details."),
        Attr("age_restriction", "Logistics & Policies", "Minimum age requirement (integer, e.g. 18 or 21).")
    ];

    public static readonly IReadOnlyList<ProductFeedAttributeDescriptorDto> MetaCustomAttributes =
    [
        // Apparel & Variants
        Attr("age_group", "Apparel & Variants", "Target age group: newborn, infant, toddler, kids, adult, all ages."),
        Attr("gender", "Apparel & Variants", "Target gender: male, female, unisex."),
        Attr("color", "Apparel & Variants", "Override auto-resolved product color."),
        Attr("size", "Apparel & Variants", "Override auto-resolved product size."),
        Attr("material", "Apparel & Variants", "Override auto-resolved primary material."),
        Attr("pattern", "Apparel & Variants", "Pattern or graphic print (e.g. striped, plaid)."),
        Attr("size_type", "Apparel & Variants", "Apparel cut: regular, petite, maternity, big, tall, plus."),
        Attr("size_system", "Apparel & Variants", "Sizing system country code (e.g. US, UK, EU)."),
        Attr("additional_variant_attribute", "Apparel & Variants", "Extra variant dimension in 'Label:Value' format."),

        // Categorization & Identifiers
        Attr("fb_product_category", "Categorization & Identifiers", "Meta/Facebook product taxonomy ID or category path."),
        Attr("google_product_category", "Categorization & Identifiers", "Google product taxonomy ID or full category path."),
        Attr("product_type", "Categorization & Identifiers", "Override your store's product category path."),
        Attr("brand", "Categorization & Identifiers", "Override auto-resolved brand name (max 100 chars)."),
        Attr("condition", "Categorization & Identifiers", "Override condition: new, refurbished, used."),
        Attr("gtin", "Categorization & Identifiers", "Override GTIN / EAN / UPC barcode."),
        Attr("mpn", "Categorization & Identifiers", "Override Manufacturer Part Number."),
        Attr("item_group_id", "Categorization & Identifiers", "Override parent variant grouping ID."),

        // Content & Media
        Attr("rich_text_description", "Content & Media", "Optional HTML-formatted product description for Meta Shops."),
        Attr("additional_image_link", "Content & Media", "Additional product image URL(s).", repeatable: true),
        Attr("video_link", "Content & Media", "Product video URL(s) for Advantage+ catalog ads.", repeatable: true),
        Attr("mobile_link", "Content & Media", "Mobile-optimized product landing page URL."),
        Attr("ios_url", "Content & Media", "Deep link URL for iOS app."),
        Attr("android_url", "Content & Media", "Deep link URL for Android app."),

        // Pricing, Inventory & Status
        Attr("sale_price_effective_date", "Pricing & Inventory", "ISO 8601 date range for sale_price (start/end)."),
        Attr("availability_date", "Pricing & Inventory", "ISO 8601 date when a preorder ships."),
        Attr("inventory", "Pricing & Inventory", "Override non-negative sellable inventory count."),
        Attr("quantity_to_sell_on_facebook", "Pricing & Inventory", "Inventory allocated for Meta Shops checkout."),
        Attr("status", "Pricing & Inventory", "Item visibility status: active or archived."),

        // Shipping & Compliance
        Attr("shipping_weight", "Shipping & Compliance", "Override packaged shipping weight (e.g. 1.2 kg)."),
        Attr("shipping_label", "Shipping & Compliance", "Override shipping label."),
        Attr("shipping", "Shipping & Compliance", "Override shipping string (country:region:service:price)."),
        Attr("origin_country", "Shipping & Compliance", "ISO 3166-1 alpha-2 country of origin."),
        Attr("importer_name", "Shipping & Compliance", "Name of importer for regional compliance."),
        Attr("importer_address", "Shipping & Compliance", "Address of importer for regional compliance.")
    ];

    public static readonly IReadOnlyList<ProductFeedAttributeDescriptorDto> TikTokCustomAttributes =
    [
        // Apparel & Variants
        Attr("age_group", "Apparel & Variants", "Target age group: newborn, infant, toddler, kids, adult."),
        Attr("gender", "Apparel & Variants", "Target gender: male, female, unisex."),
        Attr("color", "Apparel & Variants", "Override auto-resolved product color."),
        Attr("size", "Apparel & Variants", "Override auto-resolved product size."),
        Attr("material", "Apparel & Variants", "Override auto-resolved primary material."),
        Attr("pattern", "Apparel & Variants", "Pattern or graphic print."),
        Attr("size_type", "Apparel & Variants", "Apparel fit/cut (regular, petite, plus, tall, maternity)."),
        Attr("size_system", "Apparel & Variants", "Sizing system country code (US, UK, EU)."),

        // Categorization & Identifiers
        Attr("google_product_category", "Categorization & Identifiers", "Google product taxonomy ID or full path."),
        Attr("product_type", "Categorization & Identifiers", "Override your store's product category path."),
        Attr("brand", "Categorization & Identifiers", "Override required TikTok brand name."),
        Attr("condition", "Categorization & Identifiers", "Override condition: new, refurbished, used."),
        Attr("gtin", "Categorization & Identifiers", "Override GTIN / EAN / UPC barcode."),
        Attr("mpn", "Categorization & Identifiers", "Override Manufacturer Part Number."),
        Attr("item_group_id", "Categorization & Identifiers", "Override parent variant grouping ID."),

        // Content & Media
        Attr("additional_image_link", "Content & Media", "Additional product image URL(s).", repeatable: true),
        Attr("video_link", "Content & Media", "Product video URL for TikTok catalog video ads."),
        Attr("ios_url", "Content & Media", "Deep link URL for iOS app."),
        Attr("android_url", "Content & Media", "Deep link URL for Android app."),

        // Pricing & Inventory
        Attr("sale_price_effective_date", "Pricing & Inventory", "ISO 8601 date range for sale_price (start/end)."),
        Attr("availability_date", "Pricing & Inventory", "ISO 8601 date when a preorder ships."),
        Attr("inventory", "Pricing & Inventory", "Override non-negative sellable stock count."),

        // Shipping & Dimensions
        Attr("shipping_weight", "Shipping & Dimensions", "Override packaged shipping weight (e.g. 1.5 kg)."),
        Attr("shipping_length", "Shipping & Dimensions", "Override packaged length (e.g. 30 cm)."),
        Attr("shipping_width", "Shipping & Dimensions", "Override packaged width (e.g. 20 cm)."),
        Attr("shipping_height", "Shipping & Dimensions", "Override packaged height (e.g. 10 cm)."),
        Attr("shipping_label", "Shipping & Dimensions", "Override shipping label."),
        Attr("shipping", "Shipping & Dimensions", "Override colon-delimited shipping string (country:region:service:price).")
    ];

    public static readonly IReadOnlyList<ProductFeedAttributeDescriptorDto> PinterestCustomAttributes =
    [
        // Apparel & Variants
        Attr("age_group", "Apparel & Variants", "Target age group: newborn, infant, toddler, kids, adult."),
        Attr("gender", "Apparel & Variants", "Target gender: male, female, unisex."),
        Attr("color", "Apparel & Variants", "Override auto-resolved product color."),
        Attr("size", "Apparel & Variants", "Override auto-resolved product size."),
        Attr("material", "Apparel & Variants", "Override auto-resolved primary material."),
        Attr("pattern", "Apparel & Variants", "Pattern or print description."),
        Attr("size_type", "Apparel & Variants", "Apparel cut: regular, petite, maternity, big, tall, plus."),
        Attr("size_system", "Apparel & Variants", "Sizing system country code (US, UK, EU)."),
        Attr("variant_names", "Apparel & Variants", "Comma-separated custom variant attribute names."),
        Attr("variant_values", "Apparel & Variants", "Comma-separated custom variant attribute values."),

        // Categorization & Identifiers
        Attr("google_product_category", "Categorization & Identifiers", "Google product taxonomy ID or full path."),
        Attr("product_type", "Categorization & Identifiers", "Override your store's product category path."),
        Attr("brand", "Categorization & Identifiers", "Override auto-resolved brand name."),
        Attr("condition", "Categorization & Identifiers", "Override condition: new, refurbished, used."),
        Attr("gtin", "Categorization & Identifiers", "Override GTIN / EAN / UPC barcode."),
        Attr("mpn", "Categorization & Identifiers", "Override Manufacturer Part Number."),
        Attr("item_group_id", "Categorization & Identifiers", "Override parent variant grouping ID."),

        // Content, Media & Reviews
        Attr("additional_image_link", "Content & Media", "Additional product image URL(s).", repeatable: true),
        Attr("mobile_link", "Content & Media", "Mobile landing page URL."),
        Attr("ad_link", "Content & Media", "Dedicated landing page URL for Pinterest shopping ads."),
        Attr("alt_text", "Content & Media", "Accessible alt text for the product image."),
        Attr("average_review_rating", "Content & Media", "Average rating on a 0–5 scale (e.g. 4.8)."),
        Attr("number_of_ratings", "Content & Media", "Total number of product ratings."),
        Attr("number_of_reviews", "Content & Media", "Total number of written reviews."),

        // Pricing & Inventory
        Attr("sale_price_effective_date", "Pricing & Inventory", "ISO 8601 date range for sale_price (start/end)."),
        Attr("availability_date", "Pricing & Inventory", "ISO 8601 date when a preorder or back order ships."),
        Attr("inventory_quantity", "Pricing & Inventory", "Override non-negative sellable inventory count."),
        Attr("adult", "Pricing & Inventory", "Indicates adult-oriented content (true/false)."),

        // Shipping & Dimensions
        Attr("shipping_weight", "Shipping & Dimensions", "Override packaged shipping weight (e.g. 1.5 kg)."),
        Attr("shipping_length", "Shipping & Dimensions", "Override packaged length (e.g. 30 cm)."),
        Attr("shipping_width", "Shipping & Dimensions", "Override packaged width (e.g. 20 cm)."),
        Attr("shipping_height", "Shipping & Dimensions", "Override packaged height (e.g. 10 cm)."),
        Attr("shipping_label", "Shipping & Dimensions", "Override shipping label."),
        Attr("shipping", "Shipping & Dimensions", "Override shipping string (country:region:service:price)."),
        Attr("free_shipping_label", "Shipping & Dimensions", "Enable free shipping badge (true/false)."),
        Attr("free_shipping_limit", "Shipping & Dimensions", "Minimum order amount for free shipping (e.g. 50.00 USD).")
    ];

    private static readonly HashSet<string> GoogleAttributeNames =
        GoogleCustomAttributes.Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> GoogleRepeatableNames =
        GoogleCustomAttributes.Where(a => a.IsRepeatable).Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> OpenAiRepeatableNames =
        OpenAiCustomAttributes.Where(a => a.IsRepeatable).Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> MetaAttributeNames =
        MetaCustomAttributes.Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> MetaRepeatableNames =
        MetaCustomAttributes.Where(a => a.IsRepeatable).Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> TikTokAttributeNames =
        TikTokCustomAttributes.Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> TikTokRepeatableNames =
        TikTokCustomAttributes.Where(a => a.IsRepeatable).Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> PinterestAttributeNames =
        PinterestCustomAttributes.Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> PinterestRepeatableNames =
        PinterestCustomAttributes.Where(a => a.IsRepeatable).Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyList<ProductFeedFormatDescriptorDto> GoogleFormats =
    [
        new()
        {
            Alias = Constants.ProductFeedFormats.Xml,
            DisplayName = "XML (RSS 2.0)",
            Extension = "xml",
            ContentType = "application/xml; charset=utf-8",
            SupportsGzip = true,
            Description = "Google Merchant Center RSS 2.0 XML with g: namespace."
        }
    ];

    private static readonly IReadOnlyList<ProductFeedFormatDescriptorDto> OpenAiFormats =
    [
        new()
        {
            Alias = Constants.ProductFeedFormats.Jsonl,
            DisplayName = "JSONL (JSON Lines — Recommended)",
            Extension = "jsonl",
            ContentType = "application/x-ndjson; charset=utf-8",
            SupportsGzip = true,
            Description = "OpenAI's preferred streaming format: one UTF-8 JSON object per line with native types."
        },
        new()
        {
            Alias = Constants.ProductFeedFormats.Json,
            DisplayName = "JSON (Array)",
            Extension = "json",
            ContentType = "application/json; charset=utf-8",
            SupportsGzip = true,
            Description = "Standard UTF-8 JSON array of product objects for APIs, inspection, and smaller catalogs."
        },
        new()
        {
            Alias = Constants.ProductFeedFormats.Csv,
            DisplayName = "CSV (Comma-Separated)",
            Extension = "csv",
            ContentType = "text/csv; charset=utf-8",
            SupportsGzip = true,
            Description = "RFC 4180 UTF-8 CSV with OpenAI headers and JSON-serialized nested columns."
        },
        new()
        {
            Alias = Constants.ProductFeedFormats.Tsv,
            DisplayName = "TSV (Tab-Separated)",
            Extension = "tsv",
            ContentType = "text/tab-separated-values; charset=utf-8",
            SupportsGzip = true,
            Description = "UTF-8 tab-delimited spreadsheet ideal for rich descriptions containing commas."
        }
    ];

    private static readonly IReadOnlyList<ProductFeedFormatDescriptorDto> SocialFormats =
    [
        new()
        {
            Alias = Constants.ProductFeedFormats.Csv,
            DisplayName = "CSV (Comma-Separated — Recommended)",
            Extension = "csv",
            ContentType = "text/csv; charset=utf-8",
            SupportsGzip = true,
            Description = "RFC 4180 UTF-8 CSV ready for scheduled URL fetches or direct catalog upload."
        },
        new()
        {
            Alias = Constants.ProductFeedFormats.Tsv,
            DisplayName = "TSV (Tab-Separated)",
            Extension = "tsv",
            ContentType = "text/tab-separated-values; charset=utf-8",
            SupportsGzip = true,
            Description = "UTF-8 tab-delimited catalog feed ideal for descriptions containing commas."
        },
        new()
        {
            Alias = Constants.ProductFeedFormats.Xml,
            DisplayName = "XML (RSS 2.0)",
            Extension = "xml",
            ContentType = "application/xml; charset=utf-8",
            SupportsGzip = true,
            Description = "RSS 2.0 XML with g: namespace for scheduled catalog ingestion."
        }
    ];

    private static readonly IReadOnlyList<ProductFeedChannelDescriptorDto> ChannelDescriptors =
    [
        new()
        {
            Alias = Constants.ProductFeedChannels.GoogleShopping,
            DisplayName = "Google Shopping",
            Description = "Google Merchant Center RSS 2.0 XML product feed, Merchant Promotions feed, and Automatic Discounts (PV2).",
            DefaultFormat = Constants.ProductFeedFormats.Xml,
            SupportedFormats = [.. GoogleFormats],
            SupportsPromotions = true,
            SupportsAutoDiscount = true,
            SupportsCustomLabels = true,
            CustomLabelsTitle = "Custom Labels (0–4)",
            CustomLabelsDescription = "Map up to 5 Google Shopping custom_label_0..4 slots using static values or dynamic resolvers for Performance Max and Shopping campaign segmentation.",
            CustomLabelsSupportCustomKeys = false,
            AllowsArbitraryCustomAttributes = false,
            AllowedCustomAttributes = [.. GoogleCustomAttributes]
        },
        new()
        {
            Alias = Constants.ProductFeedChannels.OpenAi,
            DisplayName = "OpenAI (ChatGPT Shopping)",
            Description = "OpenAI Agentic Commerce & ChatGPT Shopping product feed supporting JSONL, JSON, CSV, and TSV (plus .gz downloads).",
            DefaultFormat = Constants.ProductFeedFormats.Jsonl,
            SupportedFormats = [.. OpenAiFormats],
            SupportsPromotions = false,
            SupportsAutoDiscount = false,
            SupportsCustomLabels = true,
            CustomLabelsTitle = "Ads Metadata Labels (ads_metadata)",
            CustomLabelsDescription = "Map up to 5 named key/value pairs into OpenAI's ads_metadata JSON object using static values or dynamic resolvers (e.g. best_seller, margin_tier, price_tier).",
            CustomLabelsSupportCustomKeys = true,
            AllowsArbitraryCustomAttributes = true,
            AllowedCustomAttributes = [.. OpenAiCustomAttributes]
        },
        new()
        {
            Alias = Constants.ProductFeedChannels.Meta,
            DisplayName = "Meta (Facebook / Instagram)",
            Description = "Meta Commerce Manager product catalog feed for Facebook & Instagram Shops and Advantage+ catalog ads (CSV, TSV, XML + .gz).",
            DefaultFormat = Constants.ProductFeedFormats.Csv,
            SupportedFormats = [.. SocialFormats],
            SupportsPromotions = false,
            SupportsAutoDiscount = false,
            SupportsCustomLabels = true,
            CustomLabelsTitle = "Custom Labels (0–4)",
            CustomLabelsDescription = "Map up to 5 custom_label_0..4 slots for Meta Commerce Manager product sets and Advantage+ ad campaign segmentation.",
            CustomLabelsSupportCustomKeys = false,
            AllowsArbitraryCustomAttributes = false,
            AllowedCustomAttributes = [.. MetaCustomAttributes]
        },
        new()
        {
            Alias = Constants.ProductFeedChannels.TikTok,
            DisplayName = "TikTok Catalog",
            Description = "TikTok Ads Manager & Shopping catalog feed emitting TikTok's sku_id identifier and space-separated availability (CSV, TSV, XML + .gz).",
            DefaultFormat = Constants.ProductFeedFormats.Csv,
            SupportedFormats = [.. SocialFormats],
            SupportsPromotions = false,
            SupportsAutoDiscount = false,
            SupportsCustomLabels = true,
            CustomLabelsTitle = "Custom Labels (0–4)",
            CustomLabelsDescription = "Map up to 5 custom_label_0..4 slots for TikTok Catalog product sets and Video Shopping Ads segmentation.",
            CustomLabelsSupportCustomKeys = false,
            AllowsArbitraryCustomAttributes = false,
            AllowedCustomAttributes = [.. TikTokCustomAttributes]
        },
        new()
        {
            Alias = Constants.ProductFeedChannels.Pinterest,
            DisplayName = "Pinterest Catalog",
            Description = "Pinterest Catalog data source feed with plain-text descriptions and Pinterest availability formatting (CSV, TSV, XML + .gz).",
            DefaultFormat = Constants.ProductFeedFormats.Csv,
            SupportedFormats = [.. SocialFormats],
            SupportsPromotions = false,
            SupportsAutoDiscount = false,
            SupportsCustomLabels = true,
            CustomLabelsTitle = "Custom Labels (0–4)",
            CustomLabelsDescription = "Map up to 5 custom_label_0..4 slots for Pinterest Catalog product groups and Shopping campaigns.",
            CustomLabelsSupportCustomKeys = false,
            AllowsArbitraryCustomAttributes = false,
            AllowedCustomAttributes = [.. PinterestCustomAttributes]
        }
    ];

    public static IReadOnlyList<ProductFeedChannelDescriptorDto> GetChannels() => ChannelDescriptors;

    public static ProductFeedChannelDescriptorDto? GetChannel(string? channel)
    {
        var normalized = NormalizeChannel(channel);
        return ChannelDescriptors.FirstOrDefault(c => string.Equals(c.Alias, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public static string NormalizeChannel(string? channel)
    {
        if (string.IsNullOrWhiteSpace(channel))
        {
            return Constants.ProductFeedChannels.GoogleShopping;
        }

        var normalized = channel.Trim().ToLowerInvariant();
        return normalized switch
        {
            "google" or "google-shopping" or "google_shopping" => Constants.ProductFeedChannels.GoogleShopping,
            "openai" or "chatgpt" or "openai-commerce" => Constants.ProductFeedChannels.OpenAi,
            "meta" or "facebook" or "instagram" or "facebook-commerce" or "meta-catalog" or "facebook-instagram" => Constants.ProductFeedChannels.Meta,
            "tiktok" or "tiktok-shop" or "tiktok-catalog" or "tiktok-ads" => Constants.ProductFeedChannels.TikTok,
            "pinterest" or "pinterest-catalog" => Constants.ProductFeedChannels.Pinterest,
            _ => normalized
        };
    }

    public static bool IsSocialChannel(string? channel) =>
        NormalizeChannel(channel) is
            Constants.ProductFeedChannels.Meta or
            Constants.ProductFeedChannels.TikTok or
            Constants.ProductFeedChannels.Pinterest;

    public static bool IsValidChannel(string? channel) => GetChannel(channel) != null;

    public static string NormalizeFormat(string? channel, string? format)
    {
        var descriptor = GetChannel(channel);
        if (string.IsNullOrWhiteSpace(format))
        {
            return descriptor?.DefaultFormat ?? Constants.ProductFeedFormats.Xml;
        }

        return format.Trim().ToLowerInvariant().TrimStart('.');
    }

    public static bool IsFormatSupportedForChannel(string? channel, string? format)
    {
        var descriptor = GetChannel(channel);
        if (descriptor == null)
        {
            return false;
        }

        var normalizedFormat = NormalizeFormat(channel, format);
        return descriptor.SupportedFormats.Any(f => string.Equals(f.Alias, normalizedFormat, StringComparison.OrdinalIgnoreCase));
    }

    public static ProductFeedFormatDescriptorDto GetFormatDescriptor(string? channel, string? format)
    {
        var descriptor = GetChannel(channel) ?? ChannelDescriptors[0];
        var normalizedFormat = NormalizeFormat(descriptor.Alias, format);
        return descriptor.SupportedFormats.FirstOrDefault(f =>
                   string.Equals(f.Alias, normalizedFormat, StringComparison.OrdinalIgnoreCase))
               ?? descriptor.SupportedFormats[0];
    }

    public static string NormalizeAttributeName(string? attribute)
    {
        if (string.IsNullOrWhiteSpace(attribute))
        {
            return string.Empty;
        }

        return attribute.Trim().ToLowerInvariant().Replace(" ", "_").Replace("-", "_");
    }

    public static bool IsAllowedCustomAttribute(string? channel, string? attribute, bool allowArbitraryForOpenAi = true)
    {
        var normalizedAttr = NormalizeAttributeName(attribute);
        if (string.IsNullOrWhiteSpace(normalizedAttr))
        {
            return false;
        }

        var normalizedChannel = NormalizeChannel(channel);
        if (normalizedChannel == Constants.ProductFeedChannels.GoogleShopping)
        {
            return GoogleAttributeNames.Contains(normalizedAttr);
        }

        if (normalizedChannel == Constants.ProductFeedChannels.OpenAi)
        {
            if (allowArbitraryForOpenAi)
            {
                return IsSafeCustomAttributeKey(normalizedAttr);
            }

            return OpenAiCustomAttributes.Any(a => string.Equals(a.Name, normalizedAttr, StringComparison.OrdinalIgnoreCase));
        }

        if (normalizedChannel == Constants.ProductFeedChannels.Meta)
        {
            return MetaAttributeNames.Contains(normalizedAttr);
        }

        if (normalizedChannel == Constants.ProductFeedChannels.TikTok)
        {
            return TikTokAttributeNames.Contains(normalizedAttr);
        }

        if (normalizedChannel == Constants.ProductFeedChannels.Pinterest)
        {
            return PinterestAttributeNames.Contains(normalizedAttr);
        }

        return false;
    }

    public static bool IsSafeCustomAttributeKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 100)
        {
            return false;
        }

        if (!char.IsAsciiLetter(key[0]))
        {
            return false;
        }

        foreach (var ch in key)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '_')
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsRepeatableAttribute(string? channel, string normalizedAttribute)
    {
        var normalizedChannel = NormalizeChannel(channel);
        return normalizedChannel switch
        {
            Constants.ProductFeedChannels.GoogleShopping => GoogleRepeatableNames.Contains(normalizedAttribute),
            Constants.ProductFeedChannels.OpenAi => OpenAiRepeatableNames.Contains(normalizedAttribute),
            Constants.ProductFeedChannels.Meta => MetaRepeatableNames.Contains(normalizedAttribute),
            Constants.ProductFeedChannels.TikTok => TikTokRepeatableNames.Contains(normalizedAttribute),
            Constants.ProductFeedChannels.Pinterest => PinterestRepeatableNames.Contains(normalizedAttribute),
            _ => false
        };
    }

    public static string BuildEndpointPath(string slug, string? channel, string? format)
    {
        var fmt = GetFormatDescriptor(channel, format);
        return $"/api/merchello/feeds/{slug}.{fmt.Extension}";
    }

    public static string BuildGzipEndpointPath(string slug, string? channel, string? format)
    {
        var fmt = GetFormatDescriptor(channel, format);
        return $"/api/merchello/feeds/{slug}.{fmt.Extension}.gz";
    }

    public static string? BuildPromotionsEndpointPath(string slug, string? channel)
    {
        var descriptor = GetChannel(channel);
        return descriptor?.SupportsPromotions == true
            ? $"/api/merchello/feeds/{slug}/promotions.xml"
            : null;
    }

    private static ProductFeedAttributeDescriptorDto Attr(
        string name,
        string category,
        string description,
        bool repeatable = false) => new()
    {
        Name = name,
        Category = category,
        Description = description,
        IsRepeatable = repeatable
    };
}
