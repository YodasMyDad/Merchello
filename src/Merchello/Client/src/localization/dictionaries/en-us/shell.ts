import type { PartialDictionaryOf } from "@localization/dictionaries/types.js";
import type { ShellDictionary } from "@localization/dictionaries/en/shell.js";

/**
 * US English (`en-US`) delta overrides for Merchello Shell, Shared, Dashboard,
 * Setup Wizard, Stores, and Health Checks.
 * Inherits all unchanged UK English (`en`) entries automatically via Umbraco's fallback chain.
 */
export const shellEnUs: PartialDictionaryOf<ShellDictionary> = {
  merchelloShared: {
    unableToCheckFulfilment: "Unable to check fulfillment",
  },
  merchelloDashboard: {
    catalogProducts: "Catalog Products",
    productsInCatalog: "Products in Catalog",
  },
  merchelloSetup: {
    enterpriseStoreDescription:
      "Built for multi-region distribution, drop-shipping suppliers, and third-party fulfillment (3PL) integrations.",
    enterpriseFeature4: "3PL Fulfillment Providers (ShipBob, custom 3PLs)",
    addressPlaceholderDefault: "Street address\nCity, ZIP / Postal Code\nCountry",
    warehouseNameDescription: "Name of your primary fulfillment warehouse.",
    shippingDestinationsSimpleIntro:
      "Choose which countries customers can ship to. You can fine-tune state exclusions, weight tiers, and ZIP / postal code rules later under Shipping.",
  },
  merchelloStores: {
    failedToSaveCatalog: "Failed to save catalog scoping",
    catalogWarehousesUpdated: "Catalog & Warehouses updated",
    listIntro:
      "Define each storefront's routing, catalog & warehouse scope, staff access, and provider overrides here. Use Settings on any store (or Store Settings in the sidebar) to configure that store's branding, currency, policies, checkout customization, and emails.",
    createStoreIntro:
      "Create an isolated storefront with its own currency, checkout branding, domains, policies, emails, and optional catalog/warehouse scope.",
    customiseCheckoutFor: "Customize Checkout for %0%",
    customiseCheckout: "Customize Checkout",
    tabCatalogWarehouses: "Catalog & Warehouses",
    warehouseScopeDescription:
      "Limit which warehouses can fulfill orders for this store. Leave unchecked to allow all active warehouses.",
    catalogScopeLabel: "Catalog Scope",
    catalogScopeDescription:
      "Restrict which products appear and can be purchased in this storefront. Leave unchecked to serve the full shared catalog.",
    restrictCatalogToggle: "Restrict catalog to assigned products",
    catalogRestrictionOffHint:
      "Catalog restriction is off — this store serves the full shared catalog.",
    saveCatalogWarehousesLabel: "Save catalog and warehouse scoping",
    saveCatalogWarehouses: "Save Catalog & Warehouses",
  },
};
