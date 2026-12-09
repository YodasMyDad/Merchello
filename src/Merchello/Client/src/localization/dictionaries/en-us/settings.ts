import type { PartialDictionaryOf } from "@localization/dictionaries/types.js";
import type { SettingsDictionary } from "@localization/dictionaries/en/settings.js";

/**
 * US English (`en-US`) delta overrides for Merchello Settings, Email, Webhooks,
 * Notifications, MCP, Upgrade Assistant, Seed Data, Property Editors, Automate & Permissions.
 * Inherits all unchanged UK English (`en`) entries automatically via Umbraco's fallback chain.
 */
export const settingsEnUs: PartialDictionaryOf<SettingsDictionary> = {
  merchelloSettings: {
    logoPositionCentre: "Center",
    upgradeToEnterpriseContent:
      "This enables Warehouses, Suppliers, per-warehouse inventory, and 3PL Fulfillment Providers. Your existing store location, products, and shipping rates stay completely intact.",
    enterpriseModeEnabledMessage:
      "Warehouses, Suppliers, and Fulfillment Providers are now available in the sidebar.",
    enterpriseStoreDescription:
      "Full access to Warehouses, Suppliers, multi-warehouse stock routing, and 3PL Fulfillment Providers.",
    taxCalculationSourceDescription:
      "Choose whether centralized tax rates and shipping tax resolve from the customer's destination address or your origin warehouse address.",
    freezeBasketPricesDescription:
      "Locks product unit prices when added to a basket so mid-checkout catalog edits do not change totals during the freeze window.",
    priceFreezeDurationDescription:
      "How long frozen basket prices remain valid before automatically thawing to current catalog prices (default 1440 = 24 hours).",
    catalogPricesIncludeTaxLabel: "Catalog Prices Include Tax (Gross Pricing)",
    catalogPricesIncludeTaxDescription:
      "When enabled, catalog prices are stored inclusive of VAT/GST (e.g. UK/EU retail). Tax is extracted cleanly via penny-accurate back-out instead of added on top.",
    crossBorderDynamicVatDescription:
      "For gross catalogs selling across VAT jurisdictions, strip home VAT to derive the net base price and re-apply the destination country's VAT rate (OSS/IOSS).",
    homeTaxCountryDescription:
      "Country whose VAT rate is embedded in your gross catalog prices (used for B2B Tax-Exempt VAT stripping and Cross-Border Dynamic VAT).",
    sampleCatalogPriceAria: "Sample catalog price",
    perStoreCheckoutTitle: "Per-store checkout customization for %0%",
    perStoreCheckoutBodyPrefix:
      "Branding, colors, fonts, policies, scripts, and confirmation redirects saved here apply only to",
    headerBgColorLabel: "Header Background Color",
    headerBgColorDescription:
      "Background color for the checkout header. Used when no image is set.",
    primaryColorLabel: "Primary Color",
    checkoutPrimaryColorDescription:
      "Main brand color used for buttons and primary interactive elements.",
    accentColorLabel: "Accent Color",
    accentColorDescription:
      "Secondary color used for links, focus states, and highlighted elements.",
    backgroundColorLabel: "Background Color",
    checkoutBgColorDescription: "Page background color for the checkout.",
    textColorLabel: "Text Color",
    checkoutTextColorDescription: "Default text color used throughout the checkout.",
    errorColorLabel: "Error Color",
    errorColorDescription: "Color used for error messages and validation feedback.",
    emailPrimaryColorDescription:
      "Brand color used for buttons, links, and key highlights in emails.",
    emailTextColorDescription: "Default text color used throughout email templates.",
    emailBgColorDescription: "Outer background color surrounding the email content area.",
    secondaryTextColorLabel: "Secondary Text Color",
    secondaryTextColorDescription:
      "Color used for supporting text such as footers and captions.",
    contentBgColorLabel: "Content Background Color",
    contentBgColorDescription: "Background color of the main content area within emails.",
    ucpCapabilityCatalogSearchLabel: "Catalog Search",
    ucpCapabilityCatalogLookupLabel: "Catalog Lookup",
    ucpExtensionFulfilmentDesc:
      "Expose shipping and fulfillment options to agents during checkout.",
    ucpStepCreateSessionDesc:
      "Initialize a checkout session with the selected products and buyer info",
    ucpStepCompleteSessionDesc: "Process payment and finalize the order",
    orderStatusFulfilmentFailed: "Fulfillment Failed",
    customStatusesIntroSuffix:
      ") on top of Merchello's core order lifecycle without breaking fulfillment or reporting state machines.",
    badgeColorLabel: "Badge Color",
    badgeColorPickerAria: "Badge color picker",
    badgeColorHexAria: "Badge color hex",
    searchSystemWideNotice:
      "The active search provider and product index are shared across all stores. Storefront search queries automatically filter results to each store's assigned catalog.",
    discoveredSearchProvidersHintPrefix:
      "Select the active storefront catalog search backend. Third-party providers (Algolia, Elasticsearch, Meilisearch, Azure AI Search) register automatically via",
  },
  merchelloWebhooks: {
    guidePractice4:
      "4. **Handle retries idempotently** — Failed deliveries are retried automatically with backoff (default: 1m, 5m, 15m, 1h) and honor `Retry-After` on `429`/`503`. Deduplicate using `X-Merchello-Delivery-Id`.",
  },
  merchelloNotifications: {
    filterCancellableAria: "Cancelable notifications",
    filterCancellable: "Cancelable",
    priorityBusinessDesc: "Domain rules, fulfillment, digital delivery",
  },
  merchelloMcp: {
    guideCloudStep4Suffix: "or paste a product catalog to stage in DataSync.",
    guidePairingHintPart2: ") for CMS modeling with Merchello's built-in",
    allowWriteProposalsDesc:
      "Allow connected AI assistants to stage guarded setup, catalog, and provider handoff proposals. Every proposal still requires explicit human approval inside Umbraco Backoffice.",
    noConnectedApps:
      "No OAuth AI apps connected yet. Paste your MCP Server URL into Claude.ai or ChatGPT to authorize a connection.",
    colAuthorisedBy: "Authorized By",
    noProposalsYet:
      "No staged AI proposals yet. When an AI assistant proposes store setup, settings, catalog, or provider changes, they appear here for review.",
    authRequestIdMissing: "Authorization request ID is missing.",
    failedToLoadAuthRequest: "Failed to load authorization request.",
    failedToApproveAuthRequest: "Failed to approve authorization request.",
    failedToDenyAuthRequest: "Failed to deny authorization request.",
    authoriseAppHeadline: "Authorize AI Application",
  },
  merchelloUpgrade: {
    presetFullDesc:
      "Grants all 18 Merchello capability verbs matching unrestricted v1 behavior.",
    presetStoreManagerDesc:
      "Manage catalog, orders, fulfillment, discounts, customers, and view reports/settings.",
    presetCatalogEditorName: "Catalog & Merchandising Editor",
    presetOrderFulfilmentName: "Order Fulfillment",
    presetOrderFulfilmentDesc:
      "View and fulfill orders, manage shipments, and look up customer/catalog details.",
    presetReadOnlyDesc:
      "View catalog, orders, discounts, customers, reports, and store settings without write access.",
    safetyGuardMessage:
      "Automatic unpaid checkout invoice expiration is paused so pre-upgrade v1 invoices cannot be canceled before you review Step 2.",
  },
};
