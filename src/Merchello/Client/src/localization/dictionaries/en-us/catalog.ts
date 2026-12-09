import type { PartialDictionaryOf } from "@localization/dictionaries/types.js";
import type { CatalogDictionary } from "@localization/dictionaries/en/catalog.js";

/**
 * US English (`en-US`) delta overrides for Merchello Catalog domain dictionary.
 * Inherits all unchanged UK English (`en`) entries automatically via Umbraco's fallback chain.
 */
export const catalogEnUs: PartialDictionaryOf<CatalogDictionary> = {
  merchelloProducts: {
    aboutProductOptionsDescription:
      'Options with "Generates Variants" create all combinations (for example, 3 sizes x 4 colors = 12 variants). Options without this are add-ons that modify price.',
    batchFieldHsCodeDesc: "Harmonized customs code.",
    categorisation: "Categorization",
    collectionsDescription: "Assign this product to one or more collections for storefront organization",
    colour: "Color",
    colourDescription: "Product color for feed",
    customInputPersonalisation: "Custom Input & Personalization",
    descriptionEditorHint:
      "Product description for your storefront. Edit the DataType in Settings > Data Types to customize the editor toolbar.",
    emptyCatalogueMessage: "Products will appear here once you add them to your catalog.",
    generatesVariantsDescription:
      "Creates all combinations (e.g., 3 sizes x 4 colors = 12 variants). If disabled, this is an add-on that modifies price.",
    hsCodeDescription: "Harmonized System code for customs/tariff classification",
    inventoryFulfilmentMode: "Inventory & Fulfillment Mode",
    noBundleComponentsHint:
      'No component products added yet. Click "Select Component Products" above to pick variants from your catalog.',
    noOptionsHint: 'Use the "Add Option" button above to add options like Size, Color, or Material',
    optionTypeDescription: "Categorize this option (e.g., color, size, material)",
    packagesInheritedNotice: "These packages are inherited from the product. Enable override above to customize.",
    productTypeDescription: "Categorize this product for reporting and organization",
    productTypeDetailDescription: "Categorize your product for reporting and organization",
    requiredAddonDescription:
      "If enabled, customers must select at least one value from this add-on option before adding to cart.",
    seoHeadline: "Search Engine Optimization",
    statusArchivedOption: "Archived (Retired from catalog)",
    storeAvailabilityHint: "Select which stores include this product when catalog restriction is enabled on a store.",
    variantMediaIntro: "Add variant-specific images (such as color or material shots).",
    visibleOnWebsiteDescription: "Show on storefront and allow adding to cart",
  },
  merchelloCollections: {
    emptyMessage: "Create collections to organize and group your products.",
  },
  merchelloProductTypes: {
    introBanner:
      "Product types classify products for reporting, filtering, and merchandising rules. Keep names clear and consistent across your catalog.",
  },
  merchelloFilters: {
    clearColourAria: "Clear color",
    colourHint: "Optional color for storefront swatches.",
    colourOptionalLabel: "Color (Optional)",
    emptyMessage:
      "Create filter groups to organize product attributes like Color, Size, or Material. Then add filter values that can be assigned to products.",
    filterColourAria: "Filter color",
    groupNamePlaceholder: "e.g., Color, Size, Material",
    infoBanner:
      "Filter groups organize product attributes (like Color, Size, Material). Add filters to each group, then assign them to products. Drag to reorder groups or filters within a group.",
    searchFiltersPlaceholder: "Search by filter name, group, or color",
  },
  merchelloMarkets: {
    cataloguePricingModeAria: "Catalog pricing mode",
    cataloguePricingModeOverride: "Catalog pricing mode override",
  },
  merchelloFeeds: {
    descAdsMetadata:
      "Configure up to 5 key/value entries serialized into OpenAI's ads_metadata JSON object for ChatGPT Ads segmentation (e.g. best_seller, margin_tier, price_tier).",
    descAllowCustomAttributes:
      "Allow custom merchant-defined attribute names beyond OpenAI's standard catalog fields.",
    descDimensionUnit: "Unit converted from Merchello's stored centimeters.",
    descEmitAdsMetadata: "Serialize configured Custom Labels tab entries into OpenAI's ads_metadata JSON object.",
    descEmitVariantDict: "Emit structured variant option key/value pairs (e.g. color, size) on multi-variant items.",
    hintGoogleAutoDiscounts:
      "Enable Google Automatic Discounts to include cost_of_goods_sold and auto_pricing_min_price in your product feed. Google uses these to optimize product prices in Shopping ads.",
    hintSnapshotsCache:
      "Snapshots are cached feed outputs used for public feed responses and fallback behavior. They are created during rebuild, scheduled refresh, or when feed URLs are requested.",
    unitCm: "Centimeters (cm)",
    unitM: "Meters (m)",
    unitMm: "Millimeters (mm)",
  },
  merchelloImportExport: {
    analysingFileMessage: "Analyzing encoding, delimiters, mojibake, and headers...",
    backfillCogsAria: "Backfill line item cost of goods from matched catalog products",
    backfillCogsLabel: "Backfill COGS from linked catalog products",
    checklistProductsBody:
      "Shopify Admin -> Products -> Export -> All products (Plain CSV). Merchello automatically recognizes 2025/2026 Shopify headers (Variant Barcodes, packed dimensions, Markets columns, and metafields) and downloads embedded cdn.shopify.com images inside HTML descriptions.",
    chipHtmlImagesLocalised: "HTML Images Localized: %0%",
    emailPolicySynthesise: "Synthesize deterministic placeholder email (preserves orders)",
    guidedOrderIntro:
      "Import in this exact order so inventory links to variants, customers link to saved addresses, and historical orders link 100% to both customers and your catalog.",
    kpiCatalogue: "Catalog",
    localiseBodyImagesLabel: "Localize Body (HTML) Shopify CDN Images",
    normaliseOptionValuesAria: "Normalize slugified option values like a-1 and white without changing URLs",
    normaliseOptionValuesLabel: "Normalize Option Labels (e.g. a-1 -> A1, white -> White)",
    openUnfulfilledPaidOrdersMessage: "%0% — These will import as Ready to Fulfill so you can ship them after cutover.",
    stepProductsSubtitle: "Import product catalog, options, variants, SEO, URLs, and re-host Shopify CDN images.",
  },
};
